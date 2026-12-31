using System.Text.Json;
using System.Text.Json.Serialization;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

internal sealed class ConversationIndexSnapshot
{
    public int Version { get; set; } = 1;
    public List<ConversationIndexEntryDto> Conversations { get; set; } = [];
    public Dictionary<string, List<AgentHarnessModelOptionDto>> ProviderModels { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

[JsonSerializable(typeof(ConversationIndexSnapshot))]
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
internal sealed partial class ConversationIndexJsonContext : JsonSerializerContext;

public sealed class ConversationIndexService : IDisposable
{
    private const int MaxStoredConversations = 500;
    private const int MaxAgentTopicChars = 120;
    private const int MaxPreviewChars = 220;
    private const int SaveDebounceMs = 250;

    private readonly string _filePath;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ConversationIndexEntryDto> _conversations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sessionToConversation = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AgentHarnessModelOptionDto>> _providerModels = new(StringComparer.OrdinalIgnoreCase);
    private Timer? _saveTimer;
    private bool _dirty;
    private bool _disposed;

    public ConversationIndexService(SettingsService settingsService)
        : this(Path.Combine(settingsService.SettingsDirectory, "conversation-index.json"))
    {
    }

    internal ConversationIndexService(string filePath)
    {
        _filePath = filePath;
        LoadFromDisk();
    }

    public string EnsureConversationForSession(
        string sessionId,
        string provider,
        string? nativeThreadId,
        string workingDirectory,
        string? tlbxTopic = null,
        string? agentTopic = null,
        string? previewText = null,
        string? model = null,
        string? effort = null,
        string? permissionMode = null,
        bool? fastMode = null,
        string? existingConversationId = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(provider))
        {
            return string.Empty;
        }

        var normalizedProvider = provider.Trim().ToLowerInvariant();
        var rawThreadId = string.IsNullOrWhiteSpace(nativeThreadId) ? string.Empty : nativeThreadId.Trim();
        // Never record the tlbx sessionId itself as a provider nativeThreadId (e.g., Codex's
        // transient placeholder before thread/start or thread/resume confirms the real UUID).
        var normalizedThreadId = string.Equals(rawThreadId, sessionId.Trim(), StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : rawThreadId;
        var now = DateTimeOffset.UtcNow;

        lock (_lock)
        {
            ConversationIndexEntryDto? entry = null;

            if (!string.IsNullOrWhiteSpace(existingConversationId) &&
                _conversations.TryGetValue(existingConversationId.Trim(), out var byExplicitId))
            {
                entry = byExplicitId;
            }
            else if (_sessionToConversation.TryGetValue(sessionId, out var mappedId) &&
                     _conversations.TryGetValue(mappedId, out var bySession))
            {
                entry = bySession;
            }
            else if (!string.IsNullOrEmpty(normalizedThreadId))
            {
                entry = FindBySegmentLocked(normalizedProvider, normalizedThreadId);
            }

            if (entry is null)
            {
                var convId = !string.IsNullOrWhiteSpace(existingConversationId)
                    ? existingConversationId.Trim()
                    : $"conv_{Guid.NewGuid():N}"[..17];
                entry = new ConversationIndexEntryDto
                {
                    ConversationId = convId,
                    WorkingDirectory = workingDirectory ?? string.Empty,
                    TlbxTopic = NormalizeTopic(tlbxTopic),
                    AgentTopic = NormalizeTopic(agentTopic),
                    PreviewText = NormalizePreview(previewText),
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    ActiveSessionId = sessionId,
                    Segments = []
                };
                _conversations[convId] = entry;
            }
            else
            {
                entry.ActiveSessionId = sessionId;
                if (!string.IsNullOrWhiteSpace(workingDirectory))
                {
                    entry.WorkingDirectory = workingDirectory;
                }

                var normTlbx = NormalizeTopic(tlbxTopic);
                if (normTlbx is not null)
                {
                    entry.TlbxTopic = normTlbx;
                }

                var normAgent = NormalizeTopic(agentTopic);
                if (normAgent is not null)
                {
                    entry.AgentTopic = normAgent;
                }

                var normPreview = NormalizePreview(previewText);
                if (normPreview is not null)
                {
                    entry.PreviewText = normPreview;
                }

                entry.UpdatedAtUtc = now;
            }

            _sessionToConversation[sessionId] = entry.ConversationId;
            UpsertActiveSegmentLocked(entry, normalizedProvider, normalizedThreadId, model, effort, permissionMode, fastMode, now);
            TrimIfNeededLocked();
            ScheduleSaveLocked();
            return entry.ConversationId;
        }
    }

    public void RecordSessionWindowSnapshot(
        string sessionId,
        string provider,
        string workingDirectory,
        string? tlbxTopic,
        AppServerControlHistoryWindowResponse window)
    {
        ArgumentNullException.ThrowIfNull(window);

        RecordObservedModels(provider, window.QuickSettings);

        var threadId = window.Thread?.ThreadId?.Trim();
        if (string.IsNullOrWhiteSpace(threadId) ||
            string.Equals(threadId, sessionId.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? agentTopic = null;
        string? previewText = null;
        foreach (var item in window.History)
        {
            if (string.Equals(item.Kind, "user", StringComparison.OrdinalIgnoreCase))
            {
                var cleaned = HarnessHandoffBuilder.StripExistingHandoffEnvelope(item.Body);
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    agentTopic ??= ExtractSingleLineSummary(cleaned, MaxAgentTopicChars);
                    previewText = ExtractSingleLineSummary(cleaned, MaxPreviewChars);
                }
            }
            else if (string.Equals(item.Kind, "assistant", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(item.Body))
            {
                previewText = ExtractSingleLineSummary(item.Body, MaxPreviewChars);
            }
        }

        // On brand-new sessions, cached live patches keep window.History empty until a full
        // history.window.get read; fall back to window.Items and Streams so Turn 1 immediately
        // populates agentTopic and previewText in the resume catalog.
        if ((agentTopic is null || previewText is null) && window.Items.Count > 0)
        {
            foreach (var summary in window.Items)
            {
                var detail = summary.Detail;
                if (string.IsNullOrWhiteSpace(detail))
                {
                    continue;
                }

                if (string.Equals(summary.ItemType, "user_message", StringComparison.OrdinalIgnoreCase))
                {
                    var cleaned = HarnessHandoffBuilder.StripExistingHandoffEnvelope(detail);
                    if (!string.IsNullOrWhiteSpace(cleaned))
                    {
                        agentTopic ??= ExtractSingleLineSummary(cleaned, MaxAgentTopicChars);
                        previewText ??= ExtractSingleLineSummary(cleaned, MaxPreviewChars);
                    }
                }
                else if (string.Equals(summary.ItemType, "assistant_message", StringComparison.OrdinalIgnoreCase))
                {
                    previewText = ExtractSingleLineSummary(detail, MaxPreviewChars);
                }
            }
        }

        if (previewText is null && !string.IsNullOrWhiteSpace(window.Streams?.AssistantText))
        {
            previewText = ExtractSingleLineSummary(window.Streams.AssistantText, MaxPreviewChars);
        }

        var qs = window.QuickSettings;
        var fastMode = string.Equals(qs?.FastMode, AppServerControlQuickSettings.FastModeOn, StringComparison.OrdinalIgnoreCase)
            ? true
            : string.Equals(qs?.FastMode, AppServerControlQuickSettings.FastModeOff, StringComparison.OrdinalIgnoreCase)
                ? (bool?)false
                : null;
        EnsureConversationForSession(
            sessionId: sessionId,
            provider: provider,
            nativeThreadId: threadId,
            workingDirectory: workingDirectory,
            tlbxTopic: tlbxTopic,
            agentTopic: agentTopic,
            previewText: previewText,
            model: qs?.Model,
            effort: qs?.Effort,
            permissionMode: qs?.PermissionMode,
            fastMode: fastMode);
    }

    public void UpdateSessionTopic(string sessionId, string? tlbxTopic)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (_lock)
        {
            if (!_sessionToConversation.TryGetValue(sessionId, out var convId) ||
                !_conversations.TryGetValue(convId, out var entry))
            {
                return;
            }

            entry.TlbxTopic = NormalizeTopic(tlbxTopic);
            entry.UpdatedAtUtc = DateTimeOffset.UtcNow;
            ScheduleSaveLocked();
        }
    }

    public void ClearActiveSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        lock (_lock)
        {
            if (_sessionToConversation.Remove(sessionId, out var convId) &&
                _conversations.TryGetValue(convId, out var entry) &&
                string.Equals(entry.ActiveSessionId, sessionId, StringComparison.Ordinal))
            {
                entry.ActiveSessionId = null;
                ScheduleSaveLocked();
            }
        }
    }

    public string? GetConversationIdForSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        lock (_lock)
        {
            return _sessionToConversation.TryGetValue(sessionId, out var convId) ? convId : null;
        }
    }

    public ConversationSegmentDto? TryFindPreviousSegmentForProvider(string sessionId, string targetProvider)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(targetProvider))
        {
            return null;
        }

        var normalized = targetProvider.Trim().ToLowerInvariant();
        lock (_lock)
        {
            if (!_sessionToConversation.TryGetValue(sessionId, out var convId) ||
                !_conversations.TryGetValue(convId, out var entry))
            {
                return null;
            }

            for (var i = entry.Segments.Count - 1; i >= 0; i--)
            {
                var segment = entry.Segments[i];
                if (string.Equals(segment.Provider, normalized, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(segment.NativeThreadId))
                {
                    return CloneSegment(segment);
                }
            }

            return null;
        }
    }

    public string RecordHarnessSwitch(
        string sessionId,
        string fromProvider,
        string? fromNativeThreadId,
        long? fromLastHandedOffOrder,
        string toProvider,
        string? toNativeThreadId,
        string? toModel,
        string? toEffort,
        string? toPermissionMode,
        bool? toFastMode,
        string workingDirectory,
        string? tlbxTopic,
        string? agentTopic,
        string? handoffSnapshot)
    {
        var normalizedFrom = fromProvider.Trim().ToLowerInvariant();
        var normalizedTo = toProvider.Trim().ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;

        lock (_lock)
        {
            var normalizedFromThreadId = string.IsNullOrWhiteSpace(fromNativeThreadId) ||
                                         string.Equals(fromNativeThreadId.Trim(), sessionId.Trim(), StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : fromNativeThreadId.Trim();
            var normalizedToThreadId = string.IsNullOrWhiteSpace(toNativeThreadId) ||
                                       string.Equals(toNativeThreadId.Trim(), sessionId.Trim(), StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : toNativeThreadId.Trim();

            var convId = EnsureConversationForSessionLocked(
                sessionId,
                normalizedFrom,
                normalizedFromThreadId,
                workingDirectory,
                tlbxTopic,
                agentTopic,
                now);
            var entry = _conversations[convId];

            // Locate the outgoing segment for normalizedFrom scanning backwards, because
            // attaching the target harness can already fire HistoryWindowCached and append
            // the target segment before RecordHarnessSwitch runs.
            ConversationSegmentDto? outgoing = null;
            for (var i = entry.Segments.Count - 1; i >= 0; i--)
            {
                var candidate = entry.Segments[i];
                if (!string.Equals(candidate.Provider, normalizedFrom, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(normalizedFromThreadId) &&
                    !string.IsNullOrEmpty(candidate.NativeThreadId) &&
                    !string.Equals(candidate.NativeThreadId, normalizedFromThreadId, StringComparison.Ordinal))
                {
                    continue;
                }

                outgoing = candidate;
                break;
            }

            if (outgoing is not null)
            {
                if (!string.IsNullOrEmpty(normalizedFromThreadId) && string.IsNullOrWhiteSpace(outgoing.NativeThreadId))
                {
                    outgoing.NativeThreadId = normalizedFromThreadId;
                }

                outgoing.EndedAtUtc = now;
                if (fromLastHandedOffOrder is long order)
                {
                    outgoing.LastHandedOffOrder = order;
                }
            }

            if (!string.IsNullOrWhiteSpace(handoffSnapshot))
            {
                entry.HandoffSnapshot = handoffSnapshot;
            }

            UpsertActiveSegmentLocked(
                entry,
                normalizedTo,
                normalizedToThreadId,
                toModel,
                toEffort,
                toPermissionMode,
                toFastMode,
                now);
            entry.UpdatedAtUtc = now;
            entry.ActiveSessionId = sessionId;
            _sessionToConversation[sessionId] = convId;
            ScheduleSaveLocked();
            return convId;
        }
    }

    public void RecordObservedModels(string provider, AppServerControlQuickSettingsSummary? quickSettings)
    {
        if (string.IsNullOrWhiteSpace(provider) || quickSettings?.ModelOptions is not { Count: > 0 } options)
        {
            return;
        }

        var normalizedProvider = provider.Trim().ToLowerInvariant();
        var mapped = new List<AgentHarnessModelOptionDto>(options.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var opt in options)
        {
            if (opt.Hidden)
            {
                continue;
            }

            var id = (opt.Value ?? string.Empty).Trim();
            if (id.Length == 0 || !seen.Add(id))
            {
                continue;
            }

            mapped.Add(new AgentHarnessModelOptionDto
            {
                Id = id,
                Label = string.IsNullOrWhiteSpace(opt.Label) ? id : opt.Label.Trim(),
                Description = string.IsNullOrWhiteSpace(opt.Description) ? null : opt.Description.Trim()
            });
        }

        if (mapped.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            if (_providerModels.TryGetValue(normalizedProvider, out var existing) &&
                AreModelListsEqual(existing, mapped))
            {
                return;
            }

            _providerModels[normalizedProvider] = mapped;
            ScheduleSaveLocked();
        }
    }

    public List<AgentHarnessCatalogEntryDto> GetHarnessCatalog(
        AgentControllerInstallationService installations,
        SettingsService settingsService)
    {
        var installed = installations.GetInstalled();
        var result = new List<AgentHarnessCatalogEntryDto>(installed.Count);

        var settings = settingsService.Load();
        var configuredCodexHome = ProviderResumeCatalogService.ResolveConfiguredCodexHome(settings);

        lock (_lock)
        {
            foreach (var inst in installed)
            {
                var prefs = settingsService.ReadAppServerControlProviderPreferences(inst.Profile);
                var preferredModel = prefs.TryGetValue("model", out var m) && !string.IsNullOrWhiteSpace(m)
                    ? m.Trim()
                    : null;

                var hasCached = _providerModels.TryGetValue(inst.Profile, out var cached) && cached.Count > 0;
                var profileHome = ProviderResumeCatalogService.ResolveProviderProfileDirectory(settings, inst.Profile);
                var localModels = ReadLocalProviderModels(inst.Profile, profileHome, configuredCodexHome);
                var models = hasCached
                    ? cached!.Select(static x => new AgentHarnessModelOptionDto
                    {
                        Id = x.Id,
                        Label = x.Label,
                        Description = x.Description
                    }).ToList()
                    : localModels;

                if (hasCached && localModels.Count > 0)
                {
                    var cachedIds = new HashSet<string>(models.Select(static x => x.Id), StringComparer.OrdinalIgnoreCase);
                    // Prepend newly discovered local-cache models (e.g. after `grok update` adds grok-5) without requiring a server restart.
                    var newlyDiscovered = localModels.Where(m => cachedIds.Add(m.Id)).ToList();
                    if (newlyDiscovered.Count > 0)
                    {
                        models.InsertRange(0, newlyDiscovered);
                    }
                }

                if (models.Count > 0 && !hasCached)
                {
                    hasCached = true;
                }

                // Merge any models observed in stored conversation segments for this provider.
                var seenIds = new HashSet<string>(models.Select(static x => x.Id), StringComparer.OrdinalIgnoreCase);
                foreach (var conv in _conversations.Values)
                {
                    foreach (var seg in conv.Segments)
                    {
                        if (string.Equals(seg.Provider, inst.Profile, StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace(seg.Model) &&
                            seenIds.Add(seg.Model.Trim()))
                        {
                            var segModel = seg.Model.Trim();
                            models.Add(new AgentHarnessModelOptionDto
                            {
                                Id = segModel,
                                Label = segModel
                            });
                        }
                    }
                }

                if (preferredModel is not null && seenIds.Add(preferredModel))
                {
                    models.Insert(0, new AgentHarnessModelOptionDto
                    {
                        Id = preferredModel,
                        Label = preferredModel
                    });
                }

                result.Add(new AgentHarnessCatalogEntryDto
                {
                    Profile = inst.Profile,
                    Name = inst.Name,
                    Protocol = inst.Protocol,
                    SupportsResume = inst.SupportsResume,
                    PreferredModel = preferredModel,
                    ModelsCached = hasCached || models.Count > 0,
                    Models = models
                });
            }
        }

        return result;
    }

    internal static List<AgentHarnessModelOptionDto> ReadLocalProviderModels(
        string provider,
        string? userHomeOverride = null,
        string? configuredCodexHome = null)
    {
        var normalized = (provider ?? string.Empty).Trim().ToLowerInvariant();
        var home = !string.IsNullOrWhiteSpace(userHomeOverride)
            ? userHomeOverride
            : null;
        if (string.IsNullOrWhiteSpace(home) && string.IsNullOrWhiteSpace(configuredCodexHome))
        {
            return [];
        }

        try
        {
            return normalized switch
            {
                "codex" => ReadCodexLocalModels(home ?? string.Empty, configuredCodexHome),
                "claude" => string.IsNullOrWhiteSpace(home) ? [] : ReadClaudeLocalModels(home),
                "gemini" => string.IsNullOrWhiteSpace(home) ? [] : ReadGeminiLocalModels(home),
                "copilot" => string.IsNullOrWhiteSpace(home) ? [] : ReadCopilotLocalModels(home),
                "opencode" => string.IsNullOrWhiteSpace(home) ? [] : ReadOpenCodeLocalModels(home),
                "grok" => string.IsNullOrWhiteSpace(home) ? [] : ReadGrokLocalModels(home),
                _ => []
            };
        }
        catch
        {
            return [];
        }
    }

    private static List<AgentHarnessModelOptionDto> ReadGrokLocalModels(string home)
    {
        var path = Path.Combine(home, ".grok", "models_cache.json");
        if (!File.Exists(path))
        {
            return [];
        }

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("models", out var modelsEl) ||
            modelsEl.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return [];
        }

        var result = new List<AgentHarnessModelOptionDto>();
        using var props = modelsEl.EnumerateObject();
        foreach (var prop in props)
        {
            var entry = prop.Value;
            var info = entry.ValueKind == System.Text.Json.JsonValueKind.Object &&
                entry.TryGetProperty("info", out var infoEl) &&
                infoEl.ValueKind == System.Text.Json.JsonValueKind.Object
                ? infoEl
                : entry;

            if (info.TryGetProperty("hidden", out var hiddenEl) &&
                hiddenEl.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                continue;
            }

            if (info.TryGetProperty("supported_in_api", out var supportedEl) &&
                supportedEl.ValueKind == System.Text.Json.JsonValueKind.False)
            {
                continue;
            }

            var value = info.TryGetProperty("id", out var idEl) && idEl.ValueKind == System.Text.Json.JsonValueKind.String
                ? idEl.GetString()
                : prop.Name;
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var label = info.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == System.Text.Json.JsonValueKind.String
                ? nameEl.GetString()
                : null;
            var description = info.TryGetProperty("description", out var descEl) && descEl.ValueKind == System.Text.Json.JsonValueKind.String
                ? descEl.GetString()
                : null;

            result.Add(new AgentHarnessModelOptionDto
            {
                Id = value.Trim(),
                Label = string.IsNullOrWhiteSpace(label) ? value.Trim() : label.Trim(),
                Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim()
            });
        }

        return result;
    }

    private static List<AgentHarnessModelOptionDto> ReadCodexLocalModels(string home, string? configuredCodexHome)
    {
        var codexRoot = !string.IsNullOrWhiteSpace(configuredCodexHome)
            ? configuredCodexHome
            : Path.Combine(home, ".codex");
        var path = Path.Combine(codexRoot, "models_cache.json");
        if (!File.Exists(path))
        {
            return [];
        }

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty("models", out var modelsEl) ||
            modelsEl.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return [];
        }

        var entries = new List<(int Priority, AgentHarnessModelOptionDto Option)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var modelsEnum = modelsEl.EnumerateArray();
        foreach (var item in modelsEnum)
        {
            if (item.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                continue;
            }

            if (item.TryGetProperty("visibility", out var visEl) &&
                visEl.ValueKind == System.Text.Json.JsonValueKind.String &&
                string.Equals(visEl.GetString(), "hide", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!item.TryGetProperty("slug", out var slugEl) ||
                slugEl.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                continue;
            }

            var slug = (slugEl.GetString() ?? string.Empty).Trim();
            if (slug.Length == 0 || !seen.Add(slug))
            {
                continue;
            }

            var displayName = item.TryGetProperty("display_name", out var dnEl) &&
                              dnEl.ValueKind == System.Text.Json.JsonValueKind.String &&
                              !string.IsNullOrWhiteSpace(dnEl.GetString())
                ? dnEl.GetString()!.Trim()
                : slug;
            var description = item.TryGetProperty("description", out var descEl) &&
                              descEl.ValueKind == System.Text.Json.JsonValueKind.String &&
                              !string.IsNullOrWhiteSpace(descEl.GetString())
                ? descEl.GetString()!.Trim()
                : null;
            var priority = item.TryGetProperty("priority", out var prioEl) &&
                           prioEl.ValueKind == System.Text.Json.JsonValueKind.Number &&
                           prioEl.TryGetInt32(out var p)
                ? p
                : int.MaxValue;

            entries.Add((priority, new AgentHarnessModelOptionDto
            {
                Id = slug,
                Label = displayName,
                Description = description
            }));
        }

        return entries
            .OrderBy(static x => x.Priority)
            .Select(static x => x.Option)
            .ToList();
    }

    private static List<AgentHarnessModelOptionDto> ReadClaudeLocalModels(string home)
    {
        var result = new List<AgentHarnessModelOptionDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddModel(string? id, string? label = null)
        {
            var trimmed = (id ?? string.Empty).Trim();
            if (trimmed.Length == 0 || !seen.Add(trimmed))
            {
                return;
            }

            result.Add(new AgentHarnessModelOptionDto
            {
                Id = trimmed,
                Label = string.IsNullOrWhiteSpace(label) ? trimmed : label.Trim()
            });
        }

        var settingsPath = Path.Combine(home, ".claude", "settings.json");
        if (File.Exists(settingsPath))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(settingsPath));
            if (doc.RootElement.TryGetProperty("model", out var modelEl) &&
                modelEl.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                AddModel(modelEl.GetString());
            }

            if (doc.RootElement.TryGetProperty("availableModels", out var availEl) &&
                availEl.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                using var availEnum = availEl.EnumerateArray();
                foreach (var item in availEnum)
                {
                    if (item.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        AddModel(item.GetString());
                    }
                }
            }
        }

        var statsPath = Path.Combine(home, ".claude", "stats-cache.json");
        if (File.Exists(statsPath))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statsPath));
            if (doc.RootElement.TryGetProperty("modelUsage", out var usageEl) &&
                usageEl.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                using var usageEnum = usageEl.EnumerateObject();
                foreach (var prop in usageEnum)
                {
                    AddModel(prop.Name);
                }
            }
        }

        return result;
    }

    private static List<AgentHarnessModelOptionDto> ReadGeminiLocalModels(string home)
    {
        var path = Path.Combine(home, ".gemini", "settings.json");
        if (!File.Exists(path))
        {
            return [];
        }

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        if (doc.RootElement.TryGetProperty("model", out var modelEl))
        {
            var id = modelEl.ValueKind == System.Text.Json.JsonValueKind.String
                ? modelEl.GetString()
                : modelEl.ValueKind == System.Text.Json.JsonValueKind.Object &&
                  modelEl.TryGetProperty("name", out var nameEl) &&
                  nameEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? nameEl.GetString()
                    : null;
            if (!string.IsNullOrWhiteSpace(id))
            {
                var trimmed = id.Trim();
                return [new AgentHarnessModelOptionDto { Id = trimmed, Label = trimmed }];
            }
        }

        return [];
    }

    private static List<AgentHarnessModelOptionDto> ReadCopilotLocalModels(string home)
    {
        var result = new List<AgentHarnessModelOptionDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var path = Path.Combine(home, ".copilot", "config.json");
        if (File.Exists(path))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("model", out var modelEl) &&
                modelEl.ValueKind == System.Text.Json.JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(modelEl.GetString()))
            {
                var trimmed = modelEl.GetString()!.Trim();
                if (seen.Add(trimmed))
                {
                    result.Add(new AgentHarnessModelOptionDto { Id = trimmed, Label = trimmed });
                }
            }
        }

        if (seen.Add("auto"))
        {
            result.Add(new AgentHarnessModelOptionDto { Id = "auto", Label = "Auto (Copilot default)" });
        }

        return result;
    }

    private static List<AgentHarnessModelOptionDto> ReadOpenCodeLocalModels(string home)
    {
        var path = Path.Combine(home, ".local", "state", "opencode", "model.json");
        if (!File.Exists(path))
        {
            return [];
        }

        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var result = new List<AgentHarnessModelOptionDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ReadList(string propertyName)
        {
            if (!doc.RootElement.TryGetProperty(propertyName, out var arr) ||
                arr.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return;
            }

            using var enumerator = arr.EnumerateArray();
            foreach (var item in enumerator)
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.Object)
                {
                    continue;
                }

                var modelId = item.TryGetProperty("modelID", out var mEl) && mEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? (mEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                var providerId = item.TryGetProperty("providerID", out var pEl) && pEl.ValueKind == System.Text.Json.JsonValueKind.String
                    ? (pEl.GetString() ?? string.Empty).Trim()
                    : string.Empty;
                if (modelId.Length == 0)
                {
                    continue;
                }

                var fullId = providerId.Length > 0 ? $"{providerId}/{modelId}" : modelId;
                if (!seen.Add(fullId))
                {
                    continue;
                }

                result.Add(new AgentHarnessModelOptionDto
                {
                    Id = fullId,
                    Label = modelId,
                    Description = providerId.Length > 0 ? providerId : null
                });
            }
        }

        ReadList("favorite");
        ReadList("recent");
        return result;
    }

    public async Task<GlobalHistoryResponseDto> GetGlobalHistoryAsync(
        ProviderResumeCatalogService resumeCatalog,
        AgentControllerInstallationService installations,
        SettingsService settingsService,
        TtyHostSessionManager sessionManager,
        string? query = null,
        string? providerFilter = null,
        bool includeExternal = true,
        int limit = 100,
        CancellationToken ct = default)
    {
        var clampedLimit = Math.Clamp(limit, 1, 300);
        var harnesses = GetHarnessCatalog(installations, settingsService);
        var providerNames = harnesses.ToDictionary(
            static h => h.Profile,
            static h => h.Name,
            StringComparer.OrdinalIgnoreCase);

        var liveSessions = sessionManager.GetSessionList(includeHidden: false).Sessions
            .ToDictionary(static s => s.Id, StringComparer.Ordinal);

        List<ConversationIndexEntryDto> indexedCopy;
        var indexedSegmentKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_lock)
        {
            indexedCopy = _conversations.Values.Select(CloneEntry).ToList();
            foreach (var conv in indexedCopy)
            {
                foreach (var seg in conv.Segments)
                {
                    if (!string.IsNullOrWhiteSpace(seg.NativeThreadId))
                    {
                        indexedSegmentKeys.Add(SegmentKey(seg.Provider, seg.NativeThreadId));
                    }
                }
            }
        }

        var entries = new List<GlobalHistoryEntryDto>(indexedCopy.Count + 32);
        foreach (var conv in indexedCopy)
        {
            var lastSegment = conv.Segments.LastOrDefault(static s => !string.IsNullOrWhiteSpace(s.NativeThreadId))
                              ?? conv.Segments.LastOrDefault();
            if (lastSegment is null || string.IsNullOrWhiteSpace(lastSegment.NativeThreadId))
            {
                continue;
            }

            string? activeId = null;
            string? liveTopic = conv.TlbxTopic;
            if (!string.IsNullOrWhiteSpace(conv.ActiveSessionId) &&
                liveSessions.TryGetValue(conv.ActiveSessionId, out var liveSession))
            {
                activeId = liveSession.Id;
                if (!string.IsNullOrWhiteSpace(liveSession.Topic))
                {
                    liveTopic = liveSession.Topic;
                }
            }

            foreach (var seg in conv.Segments)
            {
                seg.ProviderName ??= ResolveProviderName(seg.Provider, providerNames);
            }

            entries.Add(new GlobalHistoryEntryDto
            {
                ConversationId = conv.ConversationId,
                Source = "tlbx",
                WorkingDirectory = conv.WorkingDirectory,
                TlbxTopic = liveTopic,
                AgentTopic = conv.AgentTopic,
                PreviewText = conv.PreviewText,
                UpdatedAtUtc = conv.UpdatedAtUtc,
                ResumeProvider = lastSegment.Provider,
                ResumeProviderName = ResolveProviderName(lastSegment.Provider, providerNames),
                ResumeModel = lastSegment.Model,
                ResumeEffort = lastSegment.Effort,
                ResumePermissionMode = lastSegment.PermissionMode,
                ResumeFastMode = lastSegment.FastMode,
                ResumeThreadId = lastSegment.NativeThreadId,
                ActiveSessionId = activeId,
                Segments = conv.Segments
            });
        }

        if (includeExternal)
        {
            var externalProviders = new[]
            {
                AiCliProfileService.CodexProfile,
                AiCliProfileService.ClaudeProfile,
                "antigravity",
                "copilot"
            };
            foreach (var extProvider in externalProviders)
            {
                if (!string.IsNullOrWhiteSpace(providerFilter) &&
                    !string.Equals(providerFilter.Trim(), extProvider, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                IReadOnlyList<ProviderResumeCatalogEntryDto> candidates;
                try
                {
                    candidates = await resumeCatalog.GetCandidatesAsync(
                        extProvider,
                        workingDirectory: null,
                        includeAllDirectories: true,
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warn(() => $"Global history external scan failed for '{extProvider}': {ex.Message}");
                    continue;
                }

                foreach (var candidate in candidates)
                {
                    if (string.IsNullOrWhiteSpace(candidate.SessionId))
                    {
                        continue;
                    }

                    if (!indexedSegmentKeys.Add(SegmentKey(candidate.Provider, candidate.SessionId)))
                    {
                        continue;
                    }

                    var providerDisplay = ResolveProviderName(candidate.Provider, providerNames);
                    entries.Add(new GlobalHistoryEntryDto
                    {
                        ConversationId = $"external:{candidate.Provider}:{candidate.SessionId}",
                        Source = "external",
                        WorkingDirectory = candidate.WorkingDirectory,
                        TlbxTopic = null,
                        AgentTopic = NormalizeTopic(candidate.Title),
                        PreviewText = NormalizePreview(candidate.PreviewText),
                        UpdatedAtUtc = candidate.UpdatedAtUtc,
                        ResumeProvider = candidate.Provider,
                        ResumeProviderName = providerDisplay,
                        ResumeThreadId = candidate.SessionId,
                        Segments =
                        [
                            new ConversationSegmentDto
                            {
                                Provider = candidate.Provider,
                                ProviderName = providerDisplay,
                                NativeThreadId = candidate.SessionId,
                                StartedAtUtc = candidate.UpdatedAtUtc
                            }
                        ]
                    });
                }
            }
        }

        IEnumerable<GlobalHistoryEntryDto> filtered = entries;
        if (!string.IsNullOrWhiteSpace(providerFilter))
        {
            var pFilter = providerFilter.Trim();
            filtered = filtered.Where(e =>
                string.Equals(e.ResumeProvider, pFilter, StringComparison.OrdinalIgnoreCase) ||
                e.Segments.Any(s => string.Equals(s.Provider, pFilter, StringComparison.OrdinalIgnoreCase)));
        }

        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim();
            filtered = filtered.Where(e => MatchesQuery(e, q));
        }

        var sorted = filtered
            .OrderByDescending(static e => e.UpdatedAtUtc)
            .Take(clampedLimit)
            .ToList();

        return new GlobalHistoryResponseDto
        {
            Entries = sorted,
            Harnesses = harnesses
        };
    }

    public void Flush()
    {
        ConversationIndexSnapshot? snapshot = null;
        lock (_lock)
        {
            if (!_dirty)
            {
                return;
            }

            _dirty = false;
            snapshot = CreateSnapshotLocked();
        }

        if (snapshot is not null)
        {
            WriteSnapshotToDisk(snapshot);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _saveTimer?.Dispose();
            _saveTimer = null;
        }

        Flush();
    }

    private string EnsureConversationForSessionLocked(
        string sessionId,
        string provider,
        string? nativeThreadId,
        string workingDirectory,
        string? tlbxTopic,
        string? agentTopic,
        DateTimeOffset now)
    {
        if (_sessionToConversation.TryGetValue(sessionId, out var existingId) &&
            _conversations.TryGetValue(existingId, out var existing))
        {
            if (!string.IsNullOrWhiteSpace(workingDirectory))
            {
                existing.WorkingDirectory = workingDirectory;
            }

            var normTlbx = NormalizeTopic(tlbxTopic);
            if (normTlbx is not null)
            {
                existing.TlbxTopic = normTlbx;
            }

            var normAgent = NormalizeTopic(agentTopic);
            if (normAgent is not null && string.IsNullOrWhiteSpace(existing.AgentTopic))
            {
                existing.AgentTopic = normAgent;
            }

            return existingId;
        }

        var convId = $"conv_{Guid.NewGuid():N}"[..17];
        var entry = new ConversationIndexEntryDto
        {
            ConversationId = convId,
            WorkingDirectory = workingDirectory ?? string.Empty,
            TlbxTopic = NormalizeTopic(tlbxTopic),
            AgentTopic = NormalizeTopic(agentTopic),
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            ActiveSessionId = sessionId,
            Segments =
            [
                new ConversationSegmentDto
                {
                    Provider = provider,
                    NativeThreadId = string.IsNullOrWhiteSpace(nativeThreadId) ? string.Empty : nativeThreadId.Trim(),
                    StartedAtUtc = now
                }
            ]
        };
        _conversations[convId] = entry;
        _sessionToConversation[sessionId] = convId;
        return convId;
    }

    private static void UpsertActiveSegmentLocked(
        ConversationIndexEntryDto entry,
        string provider,
        string nativeThreadId,
        string? model,
        string? effort,
        string? permissionMode,
        bool? fastMode,
        DateTimeOffset now)
    {
        var last = entry.Segments.Count > 0 ? entry.Segments[^1] : null;
        if (last is not null &&
            string.Equals(last.Provider, provider, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(last.NativeThreadId) ||
             string.IsNullOrEmpty(nativeThreadId) ||
             string.Equals(last.NativeThreadId, nativeThreadId, StringComparison.Ordinal)))
        {
            if (!string.IsNullOrEmpty(nativeThreadId))
            {
                last.NativeThreadId = nativeThreadId;
            }

            if (!string.IsNullOrWhiteSpace(model))
            {
                last.Model = model.Trim();
            }

            if (!string.IsNullOrWhiteSpace(effort))
            {
                last.Effort = effort.Trim();
            }

            if (!string.IsNullOrWhiteSpace(permissionMode))
            {
                last.PermissionMode = permissionMode.Trim();
            }

            if (fastMode.HasValue)
            {
                last.FastMode = fastMode.Value;
            }

            return;
        }

        entry.Segments.Add(new ConversationSegmentDto
        {
            Provider = provider,
            NativeThreadId = nativeThreadId,
            Model = string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            Effort = string.IsNullOrWhiteSpace(effort) ? null : effort.Trim(),
            PermissionMode = string.IsNullOrWhiteSpace(permissionMode) ? null : permissionMode.Trim(),
            FastMode = fastMode,
            StartedAtUtc = now
        });
    }

    private ConversationIndexEntryDto? FindBySegmentLocked(string provider, string nativeThreadId)
    {
        foreach (var entry in _conversations.Values)
        {
            for (var i = entry.Segments.Count - 1; i >= 0; i--)
            {
                var seg = entry.Segments[i];
                if (string.Equals(seg.Provider, provider, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(seg.NativeThreadId, nativeThreadId, StringComparison.Ordinal))
                {
                    return entry;
                }
            }
        }

        return null;
    }

    private void TrimIfNeededLocked()
    {
        if (_conversations.Count <= MaxStoredConversations)
        {
            return;
        }

        var toRemove = _conversations.Values
            .Where(static c => string.IsNullOrWhiteSpace(c.ActiveSessionId))
            .OrderBy(static c => c.UpdatedAtUtc)
            .Take(_conversations.Count - MaxStoredConversations)
            .Select(static c => c.ConversationId)
            .ToList();

        foreach (var id in toRemove)
        {
            _conversations.Remove(id);
        }
    }

    private void ScheduleSaveLocked()
    {
        _dirty = true;
        if (_disposed)
        {
            return;
        }

        _saveTimer ??= new Timer(static state => ((ConversationIndexService)state!).Flush(), this, Timeout.Infinite, Timeout.Infinite);
        _saveTimer.Change(SaveDebounceMs, Timeout.Infinite);
    }

    private ConversationIndexSnapshot CreateSnapshotLocked()
    {
        return new ConversationIndexSnapshot
        {
            Version = 1,
            Conversations = _conversations.Values
                .OrderByDescending(static c => c.UpdatedAtUtc)
                .Select(CloneEntry)
                .ToList(),
            ProviderModels = _providerModels.ToDictionary(
                static kvp => kvp.Key,
                static kvp => kvp.Value.Select(static m => new AgentHarnessModelOptionDto
                {
                    Id = m.Id,
                    Label = m.Label,
                    Description = m.Description
                }).ToList(),
                StringComparer.OrdinalIgnoreCase)
        };
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(_filePath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_filePath);
            var snapshot = JsonSerializer.Deserialize(json, ConversationIndexJsonContext.Default.ConversationIndexSnapshot);
            if (snapshot is null)
            {
                return;
            }

            lock (_lock)
            {
                if (snapshot.Conversations is not null)
                {
                    foreach (var conv in snapshot.Conversations)
                    {
                        if (string.IsNullOrWhiteSpace(conv.ConversationId))
                        {
                            continue;
                        }

                        conv.ActiveSessionId = null;
                        _conversations[conv.ConversationId] = conv;
                    }
                }

                if (snapshot.ProviderModels is not null)
                {
                    foreach (var (provider, models) in snapshot.ProviderModels)
                    {
                        if (!string.IsNullOrWhiteSpace(provider) && models is { Count: > 0 })
                        {
                            _providerModels[provider.Trim().ToLowerInvariant()] = models;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"ConversationIndexService: Failed to load '{_filePath}': {ex.Message}");
        }
    }

    private void WriteSnapshotToDisk(ConversationIndexSnapshot snapshot)
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmpPath = _filePath + ".tmp";
            var json = JsonSerializer.Serialize(snapshot, ConversationIndexJsonContext.Default.ConversationIndexSnapshot);
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"ConversationIndexService: Failed to save '{_filePath}': {ex.Message}");
        }
    }

    private static string SegmentKey(string provider, string nativeThreadId) =>
        $"{provider.Trim().ToLowerInvariant()}:{nativeThreadId.Trim()}";

    private static string ResolveProviderName(string provider, Dictionary<string, string> names)
    {
        if (names.TryGetValue(provider, out var display))
        {
            return display;
        }

        return provider.Trim().ToLowerInvariant() switch
        {
            "codex" => "Codex",
            "claude" => "Claude Code",
            "antigravity" => "Antigravity",
            "grok" => "Grok Build",
            "opencode" => "OpenCode",
            "gemini" => "Gemini CLI",
            "copilot" => "Copilot CLI",
            _ => provider
        };
    }

    private static bool MatchesQuery(GlobalHistoryEntryDto entry, string query)
    {
        return ContainsIgnoreCase(entry.TlbxTopic, query)
               || ContainsIgnoreCase(entry.AgentTopic, query)
               || ContainsIgnoreCase(entry.PreviewText, query)
               || ContainsIgnoreCase(entry.WorkingDirectory, query)
               || ContainsIgnoreCase(entry.ResumeProvider, query)
               || ContainsIgnoreCase(entry.ResumeProviderName, query)
               || ContainsIgnoreCase(entry.ResumeModel, query)
               || entry.Segments.Any(s =>
                   ContainsIgnoreCase(s.Provider, query) ||
                   ContainsIgnoreCase(s.Model, query));
    }

    private static bool ContainsIgnoreCase(string? value, string query) =>
        !string.IsNullOrWhiteSpace(value) && value.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeTopic(string? topic)
    {
        if (string.IsNullOrWhiteSpace(topic))
        {
            return null;
        }

        return ExtractSingleLineSummary(topic, MaxAgentTopicChars);
    }

    private static string? NormalizePreview(string? preview)
    {
        if (string.IsNullOrWhiteSpace(preview))
        {
            return null;
        }

        return ExtractSingleLineSummary(preview, MaxPreviewChars);
    }

    private static string ExtractSingleLineSummary(string text, int maxLength)
    {
        var singleLine = text.Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Trim();
        while (singleLine.Contains("  ", StringComparison.Ordinal))
        {
            singleLine = singleLine.Replace("  ", " ", StringComparison.Ordinal);
        }

        return singleLine.Length <= maxLength
            ? singleLine
            : string.Concat(singleLine.AsSpan(0, maxLength - 1).TrimEnd(), "…");
    }

    private static bool AreModelListsEqual(
        List<AgentHarnessModelOptionDto> a,
        List<AgentHarnessModelOptionDto> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Id, b[i].Id, StringComparison.Ordinal) ||
                !string.Equals(a[i].Label, b[i].Label, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static ConversationIndexEntryDto CloneEntry(ConversationIndexEntryDto src) => new()
    {
        ConversationId = src.ConversationId,
        WorkingDirectory = src.WorkingDirectory,
        TlbxTopic = src.TlbxTopic,
        AgentTopic = src.AgentTopic,
        PreviewText = src.PreviewText,
        CreatedAtUtc = src.CreatedAtUtc,
        UpdatedAtUtc = src.UpdatedAtUtc,
        ActiveSessionId = src.ActiveSessionId,
        HandoffSnapshot = src.HandoffSnapshot,
        Segments = src.Segments.Select(CloneSegment).ToList()
    };

    private static ConversationSegmentDto CloneSegment(ConversationSegmentDto src) => new()
    {
        Provider = src.Provider,
        ProviderName = src.ProviderName,
        NativeThreadId = src.NativeThreadId,
        Model = src.Model,
        Effort = src.Effort,
        PermissionMode = src.PermissionMode,
        FastMode = src.FastMode,
        StartedAtUtc = src.StartedAtUtc,
        EndedAtUtc = src.EndedAtUtc,
        LastHandedOffOrder = src.LastHandedOffOrder
    };
}
