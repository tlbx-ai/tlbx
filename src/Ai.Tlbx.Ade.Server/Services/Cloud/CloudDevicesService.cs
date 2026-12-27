using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Shells;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.Data.Sqlite;

namespace Ai.Tlbx.Ade.Server.Services.Cloud;

public sealed partial class CloudDevicesService : IDisposable
{
    public const string OpenAiProviderId = "openai";
    public const string AnthropicProviderId = "anthropic";
    public const string GitHubProviderId = "github";
    public const string GoogleProviderId = "google";

    private const int MaxTrackedSessions = 100;
    private const int MaxLiveSessionsPerProvider = 25;
    private static readonly TimeSpan LiveDiscoveryCacheDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(6);

    [GeneratedRegex(@"^https://claude\.ai/code/([A-Za-z0-9_\-]+)", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ClaudeCloudUrlRegex();

    [GeneratedRegex(@"^https://github\.com/([A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+)/pull/(\d+)", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex GitHubPullUrlRegex();

    [GeneratedRegex(@"^#?(\d+)$", RegexOptions.None, 1000)]
    private static partial Regex PullNumberRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+$", RegexOptions.None, 1000)]
    private static partial Regex GitHubRepoSlugRegex();

    internal delegate Task<CliCommandOutput> CliCommandRunner(
        string executablePath,
        IReadOnlyList<string> args,
        string workingDirectory,
        CancellationToken ct);

    internal delegate Task<HttpJsonOutput> HttpJsonGetter(
        string url,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct);

    internal readonly record struct CliCommandOutput(int ExitCode, string StdOut, string StdErr);
    internal readonly record struct HttpJsonOutput(int StatusCode, string Body);

    private sealed record ProviderDefinition(
        string Id,
        string Name,
        string ProviderLabel,
        string CliName,
        string ProfileLookupKey,
        bool SupportsCreate,
        bool SupportsAttach,
        bool SupportsTeleport,
        bool SupportsBrowse,
        bool SupportsLiveList,
        string? AgentChatProfile = null);

    private sealed record OpenAiAuthCredentials(string AccessToken, string? AccountId);
    private sealed record AnthropicAuthCredentials(
        string AccessToken,
        string? OrganizationUuid,
        string? RefreshToken = null,
        long? ExpiresAtMs = null);
    private sealed record CachedProviderDiscovery(
        List<CloudSessionDto> Sessions,
        List<CloudEnvironmentDto> Environments,
        DateTimeOffset FetchedAtUtc);

    private static readonly ProviderDefinition[] Providers =
    [
        new(
            Id: OpenAiProviderId,
            Name: "OpenAI Cloud",
            ProviderLabel: "OpenAI",
            CliName: "codex",
            ProfileLookupKey: AiCliProfileService.CodexProfile,
            SupportsCreate: true,
            SupportsAttach: true,
            SupportsTeleport: false,
            SupportsBrowse: true,
            SupportsLiveList: true),
        new(
            Id: AnthropicProviderId,
            Name: "Anthropic Cloud",
            ProviderLabel: "Anthropic",
            CliName: "claude",
            ProfileLookupKey: AiCliProfileService.ClaudeProfile,
            SupportsCreate: true,
            SupportsAttach: true,
            SupportsTeleport: true,
            SupportsBrowse: false,
            SupportsLiveList: true,
            AgentChatProfile: AiCliProfileService.ClaudeCloudProfile),
        new(
            Id: GitHubProviderId,
            Name: "GitHub Copilot",
            ProviderLabel: "GitHub",
            CliName: "gh",
            ProfileLookupKey: "gh",
            SupportsCreate: true,
            SupportsAttach: true,
            SupportsTeleport: false,
            SupportsBrowse: false,
            SupportsLiveList: true),
        new(
            Id: GoogleProviderId,
            Name: "Google Cloud",
            ProviderLabel: "Google",
            CliName: "agy",
            ProfileLookupKey: "antigravity",
            SupportsCreate: true,
            SupportsAttach: true,
            SupportsTeleport: false,
            SupportsBrowse: true,
            SupportsLiveList: true),
    ];

    private static readonly HttpClient SharedHttpClient = new() { Timeout = CommandTimeout };
    private readonly Func<MidTermSettings> _loadSettings;
    private readonly Func<bool> _isAirGapped;
    private readonly Func<MidTermSettings, string, string?> _resolveProfileDirectory;
    private readonly Func<MidTermSettings, string?> _resolveConfiguredCodexHome;
    private readonly Func<string, string?, string?> _findExecutable;
    private readonly CliCommandRunner _runCommand;
    private readonly HttpJsonGetter _httpGetJson;
    private readonly bool _allowOAuthRefresh;
    private readonly string _storeFilePath;
    private readonly object _storeLock = new();
    private readonly SemaphoreSlim _liveDiscoveryLock = new(1, 1);
    private readonly Dictionary<string, CachedProviderDiscovery> _liveCache = new(StringComparer.OrdinalIgnoreCase);

    public CloudDevicesService(
        SettingsService settingsService,
        EffectivePolicyService policyService)
        : this(
            loadSettings: settingsService.Load,
            isAirGapped: () => policyService.IsAirGapped,
            resolveProfileDirectory: ProviderResumeCatalogService.ResolveProviderProfileDirectory,
            resolveConfiguredCodexHome: ProviderResumeCatalogService.ResolveConfiguredCodexHome,
            findExecutable: AiCliCommandLocator.FindExecutableInPath,
            runCommand: (exe, args, workingDir, ct) => RunRedirectedCliCommandAsync(settingsService.Load(), exe, args, workingDir, ct),
            storeFilePath: Path.Combine(settingsService.SettingsDirectory, "cloud-devices.json"),
            httpGetJson: (url, headers, ct) => DefaultHttpGetJsonAsync(SharedHttpClient, url, headers, ct),
            allowOAuthRefresh: true)
    {
    }

    internal CloudDevicesService(
        Func<MidTermSettings> loadSettings,
        Func<bool> isAirGapped,
        Func<MidTermSettings, string, string?> resolveProfileDirectory,
        Func<MidTermSettings, string?> resolveConfiguredCodexHome,
        Func<string, string?, string?> findExecutable,
        CliCommandRunner runCommand,
        string storeFilePath,
        HttpJsonGetter? httpGetJson = null,
        bool allowOAuthRefresh = false)
    {
        _loadSettings = loadSettings;
        _isAirGapped = isAirGapped;
        _resolveProfileDirectory = resolveProfileDirectory;
        _resolveConfiguredCodexHome = resolveConfiguredCodexHome;
        _findExecutable = findExecutable;
        _runCommand = runCommand;
        _httpGetJson = httpGetJson ?? (static (_, _, _) => Task.FromResult(new HttpJsonOutput(0, string.Empty)));
        _allowOAuthRefresh = allowOAuthRefresh;
        _storeFilePath = storeFilePath;
    }

    public async Task<CloudDevicesResponse> GetDevicesAsync(bool forceRefresh = false, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var settings = _loadSettings();
        if (!settings.ShowCloudDevices || _isAirGapped())
        {
            return new CloudDevicesResponse
            {
                Enabled = false,
                Devices = [],
                RefreshedAtUtc = now
            };
        }

        var tracked = LoadTrackedSessions();
        var devices = new List<CloudDeviceDto>(Providers.Length);

        foreach (var provider in Providers)
        {
            ct.ThrowIfCancellationRequested();
            var profileDir = _resolveProfileDirectory(settings, provider.ProfileLookupKey);
            var executablePath = _findExecutable(provider.CliName, profileDir);
            var authMode = DetectAuthMode(provider.Id, settings, profileDir, executablePath);
            var online = string.Equals(authMode, "subscription", StringComparison.Ordinal);

            var providerTracked = tracked
                .Where(s => string.Equals(s.ProviderId, provider.Id, StringComparison.OrdinalIgnoreCase))
                .Select(ToDto)
                .ToList();

            if (!online && providerTracked.Count == 0)
            {
                continue;
            }

            List<CloudSessionDto> sessions;
            List<CloudEnvironmentDto> environments = [];
            if (online)
            {
                var discovery = await GetLiveDiscoveryAsync(
                    provider.Id,
                    settings,
                    profileDir,
                    executablePath,
                    forceRefresh,
                    ct).ConfigureAwait(false);
                environments = discovery.Environments;
                sessions = MergeLiveAndTrackedSessions(discovery.Sessions, providerTracked);
            }
            else
            {
                sessions = providerTracked
                    .OrderByDescending(static s => s.UpdatedAtUtc)
                    .ToList();
            }

            devices.Add(new CloudDeviceDto
            {
                Id = provider.Id,
                Name = provider.Name,
                ProviderLabel = provider.ProviderLabel,
                Badge = "CLOUD",
                CliName = provider.CliName,
                Online = online,
                AuthMode = authMode,
                SupportsCreate = provider.SupportsCreate && online,
                SupportsAttach = provider.SupportsAttach && online,
                SupportsTeleport = provider.SupportsTeleport && online,
                SupportsBrowse = provider.SupportsBrowse && online,
                SupportsLiveList = provider.SupportsLiveList,
                AgentChatProfile = provider.AgentChatProfile,
                DiscoveryNote = null,
                Environments = environments,
                Sessions = sessions
            });
        }

        return new CloudDevicesResponse
        {
            Enabled = true,
            Devices = devices,
            RefreshedAtUtc = now
        };
    }

    public CloudSessionLaunchResponse PrepareLaunch(string providerId, CloudSessionLaunchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_isAirGapped())
        {
            throw new InvalidOperationException("Cloud devices are disabled by air-gapped organization policy.");
        }

        var provider = FindProvider(providerId)
            ?? throw new ArgumentException($"Unknown cloud provider '{providerId}'.", nameof(providerId));

        var settings = _loadSettings();
        var profileDir = _resolveProfileDirectory(settings, provider.ProfileLookupKey);
        var executablePath = _findExecutable(provider.CliName, profileDir);
        var authMode = DetectAuthMode(provider.Id, settings, profileDir, executablePath);
        if (!string.Equals(authMode, "subscription", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(authMode switch
            {
                "cli_missing" => $"{provider.Name} CLI ('{provider.CliName}') is not installed.",
                "api_key_only" => $"{provider.Name} is configured with a pay-per-token API key only. Sign in with your subscription to use Cloud Devices.",
                _ => $"{provider.Name} is not signed in with a subscription."
            });
        }

        var action = (request.Action ?? "create").Trim().ToLowerInvariant();
        if (action is not ("create" or "attach" or "teleport" or "browse"))
        {
            throw new ArgumentException($"Unsupported cloud action '{request.Action}'.", nameof(request));
        }

        if (action == "teleport" && !provider.SupportsTeleport)
        {
            throw new ArgumentException($"{provider.Name} does not support teleport.", nameof(request));
        }

        if (action == "browse" && !provider.SupportsBrowse)
        {
            throw new ArgumentException($"{provider.Name} does not support interactive cloud browsing.", nameof(request));
        }

        var prompt = SanitizeOptionalSingleLine(request.Prompt, "prompt", 500);
        var externalId = SanitizeOptionalSingleLine(request.ExternalId, "externalId", 300);
        var environmentId = SanitizeOptionalSingleLine(request.EnvironmentId, "environmentId", 200);
        var requestedTitle = SanitizeOptionalSingleLine(request.Title, "title", 120);
        var workingDirectory = SanitizeOptionalSingleLine(request.WorkingDirectory, "workingDirectory", 400);
        if (string.IsNullOrWhiteSpace(workingDirectory))
        {
            workingDirectory = !string.IsNullOrWhiteSpace(settings.DefaultWorkingDirectory)
                ? settings.DefaultWorkingDirectory
                : profileDir;
        }

        if (action is "attach" or "teleport" && string.IsNullOrWhiteSpace(externalId))
        {
            throw new ArgumentException($"Action '{action}' requires a session ID or URL.", nameof(request));
        }

        var shell = ResolveShellType(request.Shell, settings.DefaultShell);
        var launchCommand = BuildLaunchCommand(provider.Id, action, shell, prompt, externalId, environmentId);
        var webUrl = ResolveWebUrl(provider.Id, externalId, environmentId);
        var title = ResolveSessionTitle(provider, action, requestedTitle, prompt, externalId);
        var subtitle = !string.IsNullOrWhiteSpace(environmentId)
            ? environmentId
            : ExtractShortExternalHint(provider.Id, externalId);

        var sessionDto = UpsertTrackedSession(
            providerId: provider.Id,
            externalId: externalId,
            title: title,
            subtitle: subtitle,
            status: action == "browse" ? "tracked" : "running",
            webUrl: webUrl,
            environmentId: environmentId);

        var topic = $"{provider.ProviderLabel} Cloud · {title}";
        var name = $"{provider.ProviderLabel}: {Truncate(title, 36)}";

        return new CloudSessionLaunchResponse
        {
            ProviderId = provider.Id,
            Action = action,
            LaunchCommand = launchCommand,
            Topic = Truncate(topic, 120),
            Name = name,
            WorkingDirectory = workingDirectory,
            Session = sessionDto
        };
    }

    public bool LinkLocalSession(string cloudSessionId, string? localSessionId)
    {
        if (string.IsNullOrWhiteSpace(cloudSessionId))
        {
            return false;
        }

        var normalizedLocal = string.IsNullOrWhiteSpace(localSessionId) ? null : localSessionId.Trim();
        lock (_storeLock)
        {
            var doc = LoadStoreDocumentUnsafe();
            var match = doc.Sessions.FirstOrDefault(s =>
                string.Equals(s.Id, cloudSessionId, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return false;
            }

            match.LocalSessionId = normalizedLocal;
            match.UpdatedAtUtc = DateTimeOffset.UtcNow;
            SaveStoreDocumentUnsafe(doc);
            return true;
        }
    }

    public bool RemoveTrackedSession(string cloudSessionId)
    {
        if (string.IsNullOrWhiteSpace(cloudSessionId))
        {
            return false;
        }

        lock (_storeLock)
        {
            var doc = LoadStoreDocumentUnsafe();
            var removed = doc.Sessions.RemoveAll(s =>
                string.Equals(s.Id, cloudSessionId, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return false;
            }

            SaveStoreDocumentUnsafe(doc);
            return true;
        }
    }

    internal static string BuildLaunchCommand(
        string providerId,
        string action,
        ShellType shell,
        string? prompt,
        string? externalId,
        string? environmentId)
    {
        var args = new List<string>();
        string command;

        switch (providerId)
        {
            case OpenAiProviderId:
                command = "codex";
                if (action == "browse")
                {
                    args.Add("agents");
                    args.Add("--cloud");
                    if (!string.IsNullOrWhiteSpace(environmentId))
                    {
                        args.Add("--env");
                        args.Add(environmentId);
                    }
                }
                else if (action == "attach" && !string.IsNullOrWhiteSpace(externalId))
                {
                    if (externalId.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        externalId.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                        externalId.StartsWith("task_", StringComparison.OrdinalIgnoreCase))
                    {
                        args.Add("agents");
                        args.Add("--cloud");
                        if (!string.IsNullOrWhiteSpace(environmentId))
                        {
                            args.Add("--env");
                            args.Add(environmentId);
                        }
                    }
                    else
                    {
                        args.Add("resume");
                        args.Add(externalId);
                    }
                }
                else
                {
                    args.Add("--cloud");
                    if (!string.IsNullOrWhiteSpace(environmentId))
                    {
                        args.Add("--env");
                        args.Add(environmentId);
                    }
                    if (!string.IsNullOrWhiteSpace(prompt))
                    {
                        args.Add(prompt);
                    }
                }
                break;

            case AnthropicProviderId:
                command = "claude";
                if (action == "teleport" && !string.IsNullOrWhiteSpace(externalId))
                {
                    args.Add("--teleport");
                    args.Add(externalId);
                }
                else if (action == "attach" && !string.IsNullOrWhiteSpace(externalId))
                {
                    args.Add("--cloud");
                    args.Add(externalId);
                }
                else
                {
                    args.Add("--cloud");
                    if (!string.IsNullOrWhiteSpace(prompt))
                    {
                        args.Add(prompt);
                    }
                    if (!string.IsNullOrWhiteSpace(environmentId))
                    {
                        args.Add("--environment");
                        args.Add(environmentId);
                    }
                }
                break;

            case GitHubProviderId:
                command = "gh";
                args.Add("agent-task");
                if (action == "attach" && !string.IsNullOrWhiteSpace(externalId))
                {
                    args.Add("view");
                    args.Add(externalId);
                    if (!string.IsNullOrWhiteSpace(environmentId))
                    {
                        args.Add("--repo");
                        args.Add(environmentId);
                    }
                    args.Add("--log");
                    args.Add("--follow");
                }
                else
                {
                    args.Add("create");
                    if (!string.IsNullOrWhiteSpace(prompt))
                    {
                        args.Add(prompt);
                    }
                    if (!string.IsNullOrWhiteSpace(environmentId))
                    {
                        args.Add("--repo");
                        args.Add(environmentId);
                    }
                    args.Add("--follow");
                }
                break;

            case GoogleProviderId:
                command = "agy";
                args.Add("--remote-agent");
                if (!string.IsNullOrWhiteSpace(environmentId))
                {
                    args.Add("--project");
                    args.Add(environmentId);
                }
                if (action == "attach" && !string.IsNullOrWhiteSpace(externalId))
                {
                    args.Add("--conversation");
                    args.Add(externalId);
                }
                else if (action == "create" && !string.IsNullOrWhiteSpace(prompt))
                {
                    args.Add("--prompt-interactive");
                    args.Add(prompt);
                }
                break;

            default:
                throw new ArgumentException($"Unsupported cloud provider '{providerId}'.", nameof(providerId));
        }

        var builder = new StringBuilder(command);
        foreach (var arg in args)
        {
            builder.Append(' ');
            builder.Append(QuoteShellArgument(arg, shell));
        }

        return builder.ToString();
    }

    internal static string QuoteShellArgument(string value, ShellType shell)
    {
        if (string.IsNullOrEmpty(value))
        {
            return shell == ShellType.Cmd ? "\"\"" : "''";
        }

        var safeBare = true;
        foreach (var ch in value)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '/' or ':'))
            {
                safeBare = false;
                break;
            }
        }

        if (safeBare)
        {
            return value;
        }

        return shell switch
        {
            ShellType.Pwsh or ShellType.PowerShell => $"'{value.Replace("'", "''", StringComparison.Ordinal)}'",
            ShellType.Cmd => $"\"{value.Replace("\"", "\\\"", StringComparison.Ordinal).Replace("%", "%%", StringComparison.Ordinal)}\"",
            _ => $"'{value.Replace("'", "'\\''", StringComparison.Ordinal)}'"
        };
    }

    internal static IReadOnlyList<CloudSessionDto> ParseOpenAiCloudTasks(string json, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var results = new List<CloudSessionDto>();
            using var enumerator = items.EnumerateArray();
            while (enumerator.MoveNext())
            {
                var item = enumerator.Current;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var taskId = TryGetStringProperty(item, "id");
                if (string.IsNullOrWhiteSpace(taskId)) continue;

                var title = TryGetStringProperty(item, "title")
                    ?? TryGetStringProperty(item, "prompt")
                    ?? taskId;
                var statusRaw = TryGetNestedStringProperty(item, "task_status_display", "state")
                    ?? TryGetStringProperty(item, "status")
                    ?? TryGetStringProperty(item, "state");
                var status = NormalizeGenericStatus(statusRaw);
                var envId = TryGetStringProperty(item, "environment_id");
                var repo = TryGetStringProperty(item, "repo_full_name")
                    ?? TryGetNestedStringProperty(item, "environment", "repo_full_name")
                    ?? envId;
                var webUrl = TryExtractFirstPullUrl(item)
                    ?? $"https://chatgpt.com/codex/tasks/{taskId}";
                var updatedAt = TryGetTimestampProperty(item, "updated_at")
                    ?? TryGetTimestampProperty(item, "created_at")
                    ?? nowUtc;

                results.Add(new CloudSessionDto
                {
                    Id = $"openai:{taskId}",
                    ProviderId = OpenAiProviderId,
                    ExternalId = taskId,
                    Title = Truncate(title, 120),
                    Subtitle = repo,
                    Status = status,
                    Source = "live",
                    WebUrl = webUrl,
                    EnvironmentId = envId,
                    UpdatedAtUtc = updatedAt
                });
            }

            return results;
        }
        catch
        {
            return [];
        }
    }

    internal static IReadOnlyList<CloudEnvironmentDto> ParseOpenAiCloudEnvironments(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            JsonElement arrayEl;
            if (root.ValueKind == JsonValueKind.Array)
            {
                arrayEl = root;
            }
            else if (root.ValueKind == JsonValueKind.Object &&
                     ((root.TryGetProperty("items", out arrayEl) && arrayEl.ValueKind == JsonValueKind.Array) ||
                      (root.TryGetProperty("environments", out arrayEl) && arrayEl.ValueKind == JsonValueKind.Array)))
            {
                // Found array container.
            }
            else
            {
                return [];
            }

            var results = new List<CloudEnvironmentDto>();
            using var enumerator = arrayEl.EnumerateArray();
            while (enumerator.MoveNext())
            {
                var item = enumerator.Current;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = TryGetStringProperty(item, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var label = TryGetStringProperty(item, "label")
                    ?? TryGetStringProperty(item, "name")
                    ?? TryGetStringProperty(item, "repo_full_name")
                    ?? id;
                var repo = TryGetStringProperty(item, "repo_full_name")
                    ?? TryGetStringProperty(item, "repository");
                results.Add(new CloudEnvironmentDto
                {
                    Id = id,
                    Label = label,
                    RepoFullName = repo
                });
            }

            return results;
        }
        catch
        {
            return [];
        }
    }

    internal static IReadOnlyList<CloudEnvironmentDto> ParseAnthropicCloudEnvironments(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("environments", out var environments) ||
                environments.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var results = new List<CloudEnvironmentDto>();
            using var enumerator = environments.EnumerateArray();
            while (enumerator.MoveNext())
            {
                var item = enumerator.Current;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var kind = TryGetStringProperty(item, "kind");
                if (!string.IsNullOrWhiteSpace(kind) &&
                    !string.Equals(kind, "anthropic_cloud", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var state = TryGetStringProperty(item, "state");
                if (!string.IsNullOrWhiteSpace(state) &&
                    !string.Equals(state, "active", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var id = TryGetStringProperty(item, "environment_id")
                    ?? TryGetStringProperty(item, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var label = TryGetStringProperty(item, "name") ?? id;
                results.Add(new CloudEnvironmentDto
                {
                    Id = id,
                    Label = label
                });
            }

            return results;
        }
        catch
        {
            return [];
        }
    }

    internal static IReadOnlyList<CloudSessionDto> ParseAnthropicCloudSessions(string json, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var results = new List<CloudSessionDto>();
            using var enumerator = data.EnumerateArray();
            while (enumerator.MoveNext())
            {
                var item = enumerator.Current;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var sessionId = TryGetStringProperty(item, "id");
                if (string.IsNullOrWhiteSpace(sessionId)) continue;

                var statusRaw = TryGetStringProperty(item, "session_status")
                    ?? TryGetStringProperty(item, "status");
                if (string.Equals(statusRaw, "archived", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var title = TryGetStringProperty(item, "title")
                    ?? TryGetStringProperty(item, "summary")
                    ?? sessionId;
                var envId = TryGetStringProperty(item, "environment_id");
                var repo = TryExtractAnthropicSessionRepo(item) ?? envId;
                var updatedAt = TryGetTimestampProperty(item, "updated_at")
                    ?? TryGetTimestampProperty(item, "created_at")
                    ?? nowUtc;

                results.Add(new CloudSessionDto
                {
                    Id = $"anthropic:{sessionId}",
                    ProviderId = AnthropicProviderId,
                    ExternalId = sessionId,
                    Title = Truncate(title, 120),
                    Subtitle = repo,
                    Status = NormalizeGenericStatus(statusRaw),
                    Source = "live",
                    WebUrl = $"https://claude.ai/code/{sessionId}",
                    EnvironmentId = envId,
                    UpdatedAtUtc = updatedAt
                });
            }

            return results;
        }
        catch
        {
            return [];
        }
    }

    internal static IReadOnlyList<CloudSessionDto> ParseGitHubAgentTasks(string stdout, DateTimeOffset nowUtc)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return [];
        }

        var results = new List<CloudSessionDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) ||
                line.StartsWith("No agent tasks", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Showing ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] columns;
            if (line.Contains('\t', StringComparison.Ordinal))
            {
                columns = line.Split('\t', StringSplitOptions.TrimEntries);
            }
            else
            {
                columns = Regex.Split(line, @"\s{2,}", RegexOptions.None, TimeSpan.FromMilliseconds(200))
                    .Select(static s => s.Trim())
                    .Where(static s => s.Length > 0)
                    .ToArray();
            }

            if (columns.Length == 0)
            {
                continue;
            }

            if (string.Equals(columns[0], "SESSION", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(columns[0], "TITLE", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(columns[0], "DESCRIPTION", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? repo = null;
            string? externalId = null;
            string? statusRaw = null;
            string? title = null;
            string? webUrl = null;
            DateTimeOffset updatedAt = nowUtc;

            foreach (var col in columns)
            {
                if (string.IsNullOrWhiteSpace(col))
                {
                    continue;
                }

                if (webUrl is null && col.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase))
                {
                    webUrl = col;
                    var prMatch = GitHubPullUrlRegex().Match(col);
                    if (prMatch.Success)
                    {
                        repo ??= prMatch.Groups[1].Value;
                        externalId ??= prMatch.Groups[2].Value;
                    }
                    continue;
                }

                if (externalId is null && Guid.TryParse(col, out _))
                {
                    externalId = col;
                    continue;
                }

                if (repo is null && GitHubRepoSlugRegex().IsMatch(col))
                {
                    repo = col;
                    continue;
                }

                if (externalId is null && PullNumberRegex().IsMatch(col))
                {
                    externalId = col.TrimStart('#');
                    continue;
                }

                if (statusRaw is null && TryNormalizeStatus(col, out var normalized))
                {
                    statusRaw = normalized;
                    continue;
                }

                if (DateTimeOffset.TryParse(col, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate))
                {
                    updatedAt = parsedDate.ToUniversalTime();
                    continue;
                }

                title ??= col;
            }

            title ??= externalId is not null ? $"Task #{externalId}" : columns[0];
            externalId ??= title;

            if (webUrl is null && repo is not null && externalId is not null && PullNumberRegex().IsMatch(externalId))
            {
                webUrl = $"https://github.com/{repo}/pull/{externalId.TrimStart('#')}";
            }

            var id = $"gh:{(repo ?? "default").ToLowerInvariant()}:{externalId}";
            if (!seen.Add(id))
            {
                continue;
            }

            results.Add(new CloudSessionDto
            {
                Id = id,
                ProviderId = GitHubProviderId,
                ExternalId = externalId,
                Title = Truncate(title, 120),
                Subtitle = repo,
                Status = statusRaw ?? "running",
                Source = "live",
                WebUrl = webUrl,
                EnvironmentId = repo,
                UpdatedAtUtc = updatedAt
            });
        }

        return results;
    }

    private async Task<CachedProviderDiscovery> GetLiveDiscoveryAsync(
        string providerId,
        MidTermSettings settings,
        string? profileDir,
        string? executablePath,
        bool forceRefresh,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_liveCache)
        {
            if (!forceRefresh &&
                _liveCache.TryGetValue(providerId, out var existing) &&
                now - existing.FetchedAtUtc < LiveDiscoveryCacheDuration)
            {
                return existing;
            }
        }

        await _liveDiscoveryLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            now = DateTimeOffset.UtcNow;
            lock (_liveCache)
            {
                if (!forceRefresh &&
                    _liveCache.TryGetValue(providerId, out var existing) &&
                    now - existing.FetchedAtUtc < LiveDiscoveryCacheDuration)
                {
                    return existing;
                }
            }

            CachedProviderDiscovery fresh = providerId switch
            {
                OpenAiProviderId => await DiscoverOpenAiAsync(settings, profileDir, ct).ConfigureAwait(false),
                AnthropicProviderId => await DiscoverAnthropicAsync(profileDir, ct).ConfigureAwait(false),
                GitHubProviderId => await DiscoverGitHubAsync(executablePath, profileDir, ct).ConfigureAwait(false),
                GoogleProviderId => DiscoverGoogleRemoteConversations(profileDir),
                _ => new CachedProviderDiscovery([], [], DateTimeOffset.UtcNow)
            };

            lock (_liveCache)
            {
                _liveCache[providerId] = fresh;
            }

            return fresh;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Info(() => $"CloudDevices: live discovery failed for {providerId}: {ex.Message}");
            lock (_liveCache)
            {
                if (_liveCache.TryGetValue(providerId, out var stale))
                {
                    return stale with { FetchedAtUtc = DateTimeOffset.UtcNow };
                }
            }
            return new CachedProviderDiscovery([], [], DateTimeOffset.UtcNow);
        }
        finally
        {
            _liveDiscoveryLock.Release();
        }
    }

    private async Task<CachedProviderDiscovery> DiscoverOpenAiAsync(
        MidTermSettings settings,
        string? profileDir,
        CancellationToken ct)
    {
        var creds = string.IsNullOrWhiteSpace(profileDir)
            ? null
            : ReadOpenAiCredentials(settings, profileDir);
        if (creds is null)
        {
            return new CachedProviderDiscovery([], [], DateTimeOffset.UtcNow);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"Bearer {creds.AccessToken}",
            ["User-Agent"] = "codex-cli",
            ["Accept"] = "application/json"
        };
        if (!string.IsNullOrWhiteSpace(creds.AccountId))
        {
            headers["ChatGPT-Account-Id"] = creds.AccountId;
        }

        var tasksUrl = string.Create(
            CultureInfo.InvariantCulture,
            $"https://chatgpt.com/backend-api/wham/tasks/list?limit={MaxLiveSessionsPerProvider}&task_filter=current");
        var tasksTask = _httpGetJson(tasksUrl, headers, ct);
        var envsTask = _httpGetJson("https://chatgpt.com/backend-api/wham/environments", headers, ct);
        await Task.WhenAll(tasksTask, envsTask).ConfigureAwait(false);

        var tasksResp = await tasksTask.ConfigureAwait(false);
        var envsResp = await envsTask.ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        var sessions = tasksResp.StatusCode == 200
            ? ParseOpenAiCloudTasks(tasksResp.Body, now).ToList()
            : [];
        var environments = envsResp.StatusCode == 200
            ? ParseOpenAiCloudEnvironments(envsResp.Body).ToList()
            : [];

        return new CachedProviderDiscovery(sessions, environments, now);
    }

    private async Task<CachedProviderDiscovery> DiscoverAnthropicAsync(
        string? profileDir,
        CancellationToken ct)
    {
        var creds = string.IsNullOrWhiteSpace(profileDir)
            ? null
            : ReadAnthropicCredentials(profileDir);
        if (creds is null)
        {
            return new CachedProviderDiscovery([], [], DateTimeOffset.UtcNow);
        }

        if (_allowOAuthRefresh &&
            !string.IsNullOrWhiteSpace(creds.RefreshToken) &&
            creds.ExpiresAtMs is > 0 &&
            creds.ExpiresAtMs.Value <= DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeMilliseconds())
        {
            creds = await TryRefreshAnthropicOAuthAsync(creds, ct).ConfigureAwait(false) ?? creds;
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"] = $"Bearer {creds.AccessToken}",
            ["anthropic-version"] = "2023-06-01",
            ["anthropic-beta"] = "ccr-byoc-2025-07-29",
            ["Accept"] = "application/json"
        };
        if (!string.IsNullOrWhiteSpace(creds.OrganizationUuid))
        {
            headers["x-organization-uuid"] = creds.OrganizationUuid;
        }

        var url = string.Create(
            CultureInfo.InvariantCulture,
            $"https://api.anthropic.com/v1/sessions?limit={MaxLiveSessionsPerProvider}");
        var sessionsTask = _httpGetJson(url, headers, ct);
        var envsTask = _httpGetJson("https://api.anthropic.com/v1/environment_providers", headers, ct);
        await Task.WhenAll(sessionsTask, envsTask).ConfigureAwait(false);

        var resp = await sessionsTask.ConfigureAwait(false);
        var envsResp = await envsTask.ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var sessions = resp.StatusCode == 200
            ? ParseAnthropicCloudSessions(resp.Body, now).ToList()
            : [];
        var environments = envsResp.StatusCode == 200
            ? ParseAnthropicCloudEnvironments(envsResp.Body).ToList()
            : [];
        return new CachedProviderDiscovery(sessions, environments, now);
    }

    private static async Task<AnthropicAuthCredentials?> TryRefreshAnthropicOAuthAsync(
        AnthropicAuthCredentials current,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(current.RefreshToken))
        {
            return null;
        }

        try
        {
            using var buffer = new MemoryStream();
            await using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("grant_type", "refresh_token");
                writer.WriteString("refresh_token", current.RefreshToken);
                writer.WriteString("client_id", "9d1c250a-e61b-44d9-88ed-5944d1962f5e");
                writer.WriteEndObject();
            }

            var payload = Encoding.UTF8.GetString(buffer.ToArray());
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://platform.claude.com/v1/oauth/token")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using var resp = await SharedHttpClient.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var newAccess = TryGetStringProperty(doc.RootElement, "access_token");
            if (string.IsNullOrWhiteSpace(newAccess))
            {
                return null;
            }

            var newRefresh = TryGetStringProperty(doc.RootElement, "refresh_token") ?? current.RefreshToken;
            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var expEl) && expEl.TryGetInt64(out var sec)
                ? sec
                : 28800;
            var newExpiresAtMs = DateTimeOffset.UtcNow.AddSeconds(expiresIn).ToUnixTimeMilliseconds();
            return new AnthropicAuthCredentials(newAccess, current.OrganizationUuid, newRefresh, newExpiresAtMs);
        }
        catch
        {
            return null;
        }
    }

    private async Task<CachedProviderDiscovery> DiscoverGitHubAsync(
        string? executablePath,
        string? workingDirectory,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return new CachedProviderDiscovery([], [], DateTimeOffset.UtcNow);
        }

        var cwd = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : AppContext.BaseDirectory;

        var output = await _runCommand(
            executablePath,
            ["agent-task", "list", "-L", MaxLiveSessionsPerProvider.ToString(CultureInfo.InvariantCulture)],
            cwd,
            ct).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        if (output.ExitCode == 0)
        {
            var tasks = ParseGitHubAgentTasks(output.StdOut, now).ToList();
            return new CachedProviderDiscovery(tasks, [], now);
        }

        if (!string.IsNullOrWhiteSpace(output.StdErr))
        {
            Log.Info(() => string.Create(
                CultureInfo.InvariantCulture,
                $"CloudDevices: gh agent-task list exited {output.ExitCode}: {output.StdErr.Trim()}"));
        }

        return new CachedProviderDiscovery([], [], now);
    }

    private static CachedProviderDiscovery DiscoverGoogleRemoteConversations(string? profileDir)
    {
        var now = DateTimeOffset.UtcNow;
        if (string.IsNullOrWhiteSpace(profileDir))
        {
            return new CachedProviderDiscovery([], [], now);
        }

        var dbPath = Path.Combine(profileDir, ".gemini", "antigravity-cli", "conversation_summaries.db");
        if (!File.Exists(dbPath))
        {
            return new CachedProviderDiscovery([], [], now);
        }

        try
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Shared
            };

            using var connection = new SqliteConnection(builder.ConnectionString);
            connection.Open();

            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT conversation_id, title, project_id, status, last_modified_time
                FROM conversation_summaries
                WHERE killed = 0
                  AND (
                    (project_id <> '' AND lower(project_id) <> 'default-cli-project')
                    OR lower(source) LIKE '%remote%'
                  )
                ORDER BY last_modified_time DESC
                LIMIT 25
                """;

            var sessions = new List<CloudSessionDto>();
            var envIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var environments = new List<CloudEnvironmentDto>();

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var convId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0).Trim();
                if (string.IsNullOrWhiteSpace(convId)) continue;
                var title = reader.IsDBNull(1) ? string.Empty : reader.GetString(1).Trim();
                var projectId = reader.IsDBNull(2) ? string.Empty : reader.GetString(2).Trim();
                var statusRaw = reader.IsDBNull(3) ? string.Empty : reader.GetString(3).Trim();
                var modifiedRaw = reader.IsDBNull(4) ? string.Empty : reader.GetString(4).Trim();

                var updatedAt = DateTimeOffset.TryParse(
                    modifiedRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var parsed)
                    ? parsed.ToUniversalTime()
                    : now;

                var envId = string.IsNullOrWhiteSpace(projectId) ||
                            string.Equals(projectId, "default-cli-project", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : projectId;

                if (envId is not null && envIds.Add(envId))
                {
                    environments.Add(new CloudEnvironmentDto { Id = envId, Label = envId });
                }

                sessions.Add(new CloudSessionDto
                {
                    Id = $"google:{convId}",
                    ProviderId = GoogleProviderId,
                    ExternalId = convId,
                    Title = Truncate(string.IsNullOrWhiteSpace(title) ? convId : title, 120),
                    Subtitle = envId,
                    Status = NormalizeGenericStatus(statusRaw),
                    Source = "live",
                    EnvironmentId = envId,
                    UpdatedAtUtc = updatedAt
                });
            }

            return new CachedProviderDiscovery(sessions, environments, now);
        }
        catch
        {
            return new CachedProviderDiscovery([], [], now);
        }
    }

    private string DetectAuthMode(
        string providerId,
        MidTermSettings settings,
        string? profileDir,
        string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return "cli_missing";
        }

        if (string.IsNullOrWhiteSpace(profileDir))
        {
            return "signed_out";
        }

        return providerId switch
        {
            OpenAiProviderId => DetectCodexSubscriptionAuth(settings, profileDir),
            AnthropicProviderId => DetectClaudeSubscriptionAuth(profileDir),
            GitHubProviderId => DetectGitHubCliAuth(profileDir),
            GoogleProviderId => DetectAntigravityCliAuth(profileDir),
            _ => "signed_out"
        };
    }

    internal string DetectCodexSubscriptionAuth(MidTermSettings settings, string profileDir)
    {
        var codexHome = _resolveConfiguredCodexHome(settings) ?? Path.Combine(profileDir, ".codex");
        var authPath = Path.Combine(codexHome, "auth.json");
        if (!File.Exists(authPath))
        {
            return "signed_out";
        }

        try
        {
            using var stream = File.OpenRead(authPath);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return "signed_out";
            }

            var authMode = TryGetStringProperty(root, "auth_mode");
            if (string.Equals(authMode, "api", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(authMode, "apikey", StringComparison.OrdinalIgnoreCase))
            {
                return "api_key_only";
            }

            var hasOAuthTokens = root.TryGetProperty("tokens", out var tokensProp) &&
                tokensProp.ValueKind == JsonValueKind.Object &&
                (HasNonEmptyStringProperty(tokensProp, "access_token") ||
                 HasNonEmptyStringProperty(tokensProp, "refresh_token") ||
                 HasNonEmptyStringProperty(tokensProp, "id_token"));

            if (string.Equals(authMode, "chatgpt", StringComparison.OrdinalIgnoreCase) || hasOAuthTokens)
            {
                return "subscription";
            }

            if (HasNonEmptyStringProperty(root, "OPENAI_API_KEY"))
            {
                return "api_key_only";
            }

            return "signed_out";
        }
        catch
        {
            return "signed_out";
        }
    }

    private OpenAiAuthCredentials? ReadOpenAiCredentials(MidTermSettings settings, string profileDir)
    {
        var codexHome = _resolveConfiguredCodexHome(settings) ?? Path.Combine(profileDir, ".codex");
        var authPath = Path.Combine(codexHome, "auth.json");
        if (!File.Exists(authPath))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(authPath);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var authMode = TryGetStringProperty(root, "auth_mode");
            if (string.Equals(authMode, "api", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(authMode, "apikey", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!root.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var accessToken = TryGetStringProperty(tokens, "access_token");
            if (string.IsNullOrWhiteSpace(accessToken)) return null;
            var accountId = TryGetStringProperty(tokens, "account_id");
            return new OpenAiAuthCredentials(accessToken, accountId);
        }
        catch
        {
            return null;
        }
    }

    private static AnthropicAuthCredentials? ReadAnthropicCredentials(string profileDir)
    {
        var credentialsPath = Path.Combine(profileDir, ".claude", ".credentials.json");
        if (!File.Exists(credentialsPath))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(credentialsPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) ||
                oauth.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var accessToken = TryGetStringProperty(oauth, "accessToken");
            if (string.IsNullOrWhiteSpace(accessToken)) return null;

            var refreshToken = TryGetStringProperty(oauth, "refreshToken");
            long? expiresAtMs = oauth.TryGetProperty("expiresAt", out var expEl) && expEl.TryGetInt64(out var expVal)
                ? expVal
                : null;
            var orgUuid = TryGetStringProperty(oauth, "organizationUuid");
            if (string.IsNullOrWhiteSpace(orgUuid))
            {
                orgUuid = TryReadClaudeOrgUuidFromConfig(profileDir);
            }

            return new AnthropicAuthCredentials(accessToken, orgUuid, refreshToken, expiresAtMs);
        }
        catch
        {
            return null;
        }
    }

    private static string? TryReadClaudeOrgUuidFromConfig(string profileDir)
    {
        var configPath = Path.Combine(profileDir, ".claude.json");
        if (!File.Exists(configPath)) return null;
        try
        {
            using var stream = File.OpenRead(configPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("oauthAccount", out var account) &&
                account.ValueKind == JsonValueKind.Object)
            {
                return TryGetStringProperty(account, "organizationUuid");
            }
        }
        catch
        {
            // Ignore malformed config.
        }
        return null;
    }

    internal static string DetectClaudeSubscriptionAuth(string profileDir)
    {
        var credentialsPath = Path.Combine(profileDir, ".claude", ".credentials.json");
        if (File.Exists(credentialsPath))
        {
            try
            {
                using var stream = File.OpenRead(credentialsPath);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("claudeAiOauth", out var oauth) &&
                    oauth.ValueKind == JsonValueKind.Object &&
                    (HasNonEmptyStringProperty(oauth, "accessToken") ||
                     HasNonEmptyStringProperty(oauth, "refreshToken")))
                {
                    return "subscription";
                }
            }
            catch
            {
                // Fall through to ~/.claude.json check.
            }
        }

        var claudeConfigPath = Path.Combine(profileDir, ".claude.json");
        if (File.Exists(claudeConfigPath))
        {
            try
            {
                using var stream = File.OpenRead(claudeConfigPath);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("oauthAccount", out var account) &&
                    account.ValueKind == JsonValueKind.Object)
                {
                    return "subscription";
                }
            }
            catch
            {
                // Ignore malformed config.
            }
        }

        return "signed_out";
    }

    internal static string DetectGitHubCliAuth(string profileDir)
    {
        string[] candidatePaths =
        [
            Path.Combine(profileDir, "AppData", "Roaming", "GitHub CLI", "hosts.yml"),
            Path.Combine(profileDir, ".config", "gh", "hosts.yml")
        ];

        foreach (var path in candidatePaths)
        {
            if (!File.Exists(path))
            {
                continue;
            }

            try
            {
                var content = File.ReadAllText(path);
                if (content.Contains("github.com:", StringComparison.OrdinalIgnoreCase) &&
                    (content.Contains("user:", StringComparison.OrdinalIgnoreCase) ||
                     content.Contains("oauth_token:", StringComparison.OrdinalIgnoreCase)))
                {
                    return "subscription";
                }
            }
            catch
            {
                // Try next path.
            }
        }

        return "signed_out";
    }

    internal static string DetectAntigravityCliAuth(string profileDir)
    {
        var agyRoot = Path.Combine(profileDir, ".gemini", "antigravity-cli");
        if (!Directory.Exists(agyRoot))
        {
            return "signed_out";
        }

        if (File.Exists(Path.Combine(agyRoot, "installation_id")) ||
            File.Exists(Path.Combine(agyRoot, "jetski_state.pbtxt")) ||
            File.Exists(Path.Combine(agyRoot, "settings.json")))
        {
            return "subscription";
        }

        return "signed_out";
    }

    private static async Task<HttpJsonOutput> DefaultHttpGetJsonAsync(
        HttpClient client,
        string url,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        foreach (var (key, value) in headers)
        {
            request.Headers.TryAddWithoutValidation(key, value);
        }

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return new HttpJsonOutput((int)response.StatusCode, body);
    }

    private static async Task<CliCommandOutput> RunRedirectedCliCommandAsync(
        MidTermSettings settings,
        string executablePath,
        IReadOnlyList<string> args,
        string workingDirectory,
        CancellationToken ct)
    {
        var exeDir = Path.GetDirectoryName(executablePath);
        IReadOnlyList<string>? pathPrepend = string.IsNullOrWhiteSpace(exeDir) ? null : [exeDir];

        TtyHostSpawner.RedirectedProcessHandle? handle = null;
        try
        {
            if (!TtyHostSpawner.TryStartHeadlessRedirectedProcess(
                executablePath,
                args,
                workingDirectory,
                environmentOverrides: null,
                pathPrependEntries: pathPrepend,
                runAsUser: settings.RunAsUser,
                runAsUserSid: settings.RunAsUserSid,
                out handle,
                out var failure) || handle is null)
            {
                return new CliCommandOutput(-1, string.Empty, failure ?? "Failed to spawn CLI process");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(CommandTimeout);
            try
            {
                try { handle.Input.Close(); } catch { }
                var stdoutTask = handle.Output.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = handle.Error.ReadToEndAsync(timeoutCts.Token);
                await handle.Process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var stdout = await stdoutTask.ConfigureAwait(false);
                var stderr = await stderrTask.ConfigureAwait(false);
                return new CliCommandOutput(handle.Process.ExitCode, stdout, stderr);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { handle.Process.Kill(entireProcessTree: true); } catch { }
                return new CliCommandOutput(-1, string.Empty, "Timed out");
            }
        }
        finally
        {
            handle?.Dispose();
        }
    }

    public void Dispose()
    {
        _liveDiscoveryLock.Dispose();
    }

    private static List<CloudSessionDto> MergeLiveAndTrackedSessions(
        IReadOnlyList<CloudSessionDto> liveTasks,
        IReadOnlyList<CloudSessionDto> trackedSessions)
    {
        var merged = new List<CloudSessionDto>(liveTasks.Count + trackedSessions.Count);
        var matchedTrackedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var live in liveTasks)
        {
            var matchingTracked = trackedSessions.FirstOrDefault(t =>
                !string.IsNullOrWhiteSpace(t.ExternalId) &&
                string.Equals(t.ExternalId, live.ExternalId, StringComparison.OrdinalIgnoreCase));

            if (matchingTracked is not null)
            {
                matchedTrackedIds.Add(matchingTracked.Id);
                merged.Add(live with { LocalSessionId = matchingTracked.LocalSessionId });
            }
            else
            {
                merged.Add(live);
            }
        }

        foreach (var tracked in trackedSessions)
        {
            if (!matchedTrackedIds.Contains(tracked.Id))
            {
                merged.Add(tracked);
            }
        }

        return merged.OrderByDescending(static s => s.UpdatedAtUtc).ToList();
    }

    private CloudSessionDto UpsertTrackedSession(
        string providerId,
        string? externalId,
        string title,
        string? subtitle,
        string status,
        string? webUrl,
        string? environmentId)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_storeLock)
        {
            var doc = LoadStoreDocumentUnsafe();
            TrackedCloudSessionRecord? existing = null;
            if (!string.IsNullOrWhiteSpace(externalId))
            {
                existing = doc.Sessions.FirstOrDefault(s =>
                    string.Equals(s.ProviderId, providerId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(s.ExternalId, externalId, StringComparison.OrdinalIgnoreCase));
            }

            if (existing is null)
            {
                existing = new TrackedCloudSessionRecord
                {
                    Id = $"cloud-{providerId}-{Guid.NewGuid():N}",
                    ProviderId = providerId,
                    ExternalId = externalId,
                    Title = title,
                    Subtitle = subtitle,
                    Status = status,
                    WebUrl = webUrl,
                    EnvironmentId = environmentId,
                    UpdatedAtUtc = now
                };
                doc.Sessions.Insert(0, existing);
            }
            else
            {
                existing.Title = title;
                existing.Subtitle = subtitle ?? existing.Subtitle;
                existing.Status = status;
                existing.WebUrl = webUrl ?? existing.WebUrl;
                existing.EnvironmentId = environmentId ?? existing.EnvironmentId;
                existing.UpdatedAtUtc = now;
            }

            if (doc.Sessions.Count > MaxTrackedSessions)
            {
                doc.Sessions = doc.Sessions
                    .OrderByDescending(static s => s.UpdatedAtUtc)
                    .Take(MaxTrackedSessions)
                    .ToList();
            }

            SaveStoreDocumentUnsafe(doc);
            return ToDto(existing);
        }
    }

    private List<TrackedCloudSessionRecord> LoadTrackedSessions()
    {
        lock (_storeLock)
        {
            return LoadStoreDocumentUnsafe().Sessions;
        }
    }

    private CloudDevicesStoreDocument LoadStoreDocumentUnsafe()
    {
        if (!File.Exists(_storeFilePath))
        {
            return new CloudDevicesStoreDocument();
        }

        try
        {
            using var stream = File.OpenRead(_storeFilePath);
            return JsonSerializer.Deserialize(stream, CloudJsonContext.Default.CloudDevicesStoreDocument)
                ?? new CloudDevicesStoreDocument();
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"Failed to read cloud devices store '{_storeFilePath}': {ex.Message}");
            return new CloudDevicesStoreDocument();
        }
    }

    private void SaveStoreDocumentUnsafe(CloudDevicesStoreDocument doc)
    {
        var directory = Path.GetDirectoryName(_storeFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = $"{_storeFilePath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(doc, CloudJsonContext.Default.CloudDevicesStoreDocument);
        File.WriteAllText(tempPath, json, Encoding.UTF8);
        File.Move(tempPath, _storeFilePath, overwrite: true);
    }

    private static CloudSessionDto ToDto(TrackedCloudSessionRecord record) => new()
    {
        Id = record.Id,
        ProviderId = record.ProviderId,
        ExternalId = record.ExternalId,
        Title = record.Title,
        Subtitle = record.Subtitle,
        Status = record.Status,
        Source = "tracked",
        WebUrl = record.WebUrl,
        EnvironmentId = record.EnvironmentId,
        LocalSessionId = record.LocalSessionId,
        UpdatedAtUtc = record.UpdatedAtUtc
    };

    private static ProviderDefinition? FindProvider(string? providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            return null;
        }

        return Providers.FirstOrDefault(p =>
            string.Equals(p.Id, providerId.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static ShellType ResolveShellType(string? requested, ShellType fallback)
    {
        if (!string.IsNullOrWhiteSpace(requested) &&
            Enum.TryParse<ShellType>(requested.Trim(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return fallback;
    }

    private static string? SanitizeOptionalSingleLine(string? value, string fieldName, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        foreach (var ch in value)
        {
            if (ch is '\r' or '\n' or '\0')
            {
                throw new ArgumentException($"Field '{fieldName}' must not contain line breaks or control characters.", fieldName);
            }
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength];
    }

    private static string? ResolveWebUrl(string providerId, string? externalId, string? environmentId)
    {
        if (string.IsNullOrWhiteSpace(externalId))
        {
            return null;
        }

        if (externalId.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return externalId;
        }

        if (providerId == AnthropicProviderId && externalId.StartsWith("session_", StringComparison.OrdinalIgnoreCase))
        {
            return $"https://claude.ai/code/{externalId}";
        }

        if (providerId == OpenAiProviderId && externalId.StartsWith("task_", StringComparison.OrdinalIgnoreCase))
        {
            return $"https://chatgpt.com/codex/tasks/{externalId}";
        }

        if (providerId == GitHubProviderId &&
            !string.IsNullOrWhiteSpace(environmentId) &&
            GitHubRepoSlugRegex().IsMatch(environmentId) &&
            PullNumberRegex().IsMatch(externalId))
        {
            return $"https://github.com/{environmentId}/pull/{externalId.TrimStart('#')}";
        }

        return null;
    }

    private static string ResolveSessionTitle(
        ProviderDefinition provider,
        string action,
        string? requestedTitle,
        string? prompt,
        string? externalId)
    {
        if (!string.IsNullOrWhiteSpace(requestedTitle))
        {
            return requestedTitle;
        }

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            return Truncate(prompt, 80);
        }

        if (!string.IsNullOrWhiteSpace(externalId))
        {
            var claudeMatch = ClaudeCloudUrlRegex().Match(externalId);
            if (claudeMatch.Success)
            {
                return claudeMatch.Groups[1].Value;
            }

            var prMatch = GitHubPullUrlRegex().Match(externalId);
            if (prMatch.Success)
            {
                return $"{prMatch.Groups[1].Value} #{prMatch.Groups[2].Value}";
            }

            return Truncate(externalId, 80);
        }

        return action switch
        {
            "browse" => $"{provider.ProviderLabel} Cloud Sessions",
            "teleport" => "Teleported Cloud Session",
            _ => $"{provider.ProviderLabel} Cloud Session"
        };
    }

    private static string? ExtractShortExternalHint(string providerId, string? externalId)
    {
        if (string.IsNullOrWhiteSpace(externalId))
        {
            return null;
        }

        var prMatch = GitHubPullUrlRegex().Match(externalId);
        if (prMatch.Success)
        {
            return prMatch.Groups[1].Value;
        }

        if (providerId == AnthropicProviderId && ClaudeCloudUrlRegex().IsMatch(externalId))
        {
            return "claude.ai/code";
        }

        return null;
    }

    private static string NormalizeGenericStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "running";
        return TryNormalizeStatus(value, out var normalized) ? normalized : "running";
    }

    private static bool TryNormalizeStatus(string value, out string normalized)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "running":
            case "in_progress":
            case "in progress":
            case "open":
            case "active":
            case "working":
            case "requires_action":
            case "waiting_for_input":
                normalized = "running";
                return true;
            case "idle":
                normalized = "idle";
                return true;
            case "queued":
            case "pending":
            case "starting":
            case "initializing":
                normalized = "queued";
                return true;
            case "completed":
            case "complete":
            case "done":
            case "ready":
            case "merged":
            case "succeeded":
            case "success":
                normalized = "completed";
                return true;
            case "failed":
            case "failure":
            case "error":
            case "cancelled":
            case "canceled":
            case "closed":
                normalized = "failed";
                return true;
            default:
                normalized = string.Empty;
                return false;
        }
    }

    private static string? TryGetStringProperty(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            var value = prop.GetString()?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
        return null;
    }

    private static string? TryGetNestedStringProperty(JsonElement element, string outer, string inner)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(outer, out var nested) &&
            nested.ValueKind == JsonValueKind.Object)
        {
            return TryGetStringProperty(nested, inner);
        }
        return null;
    }

    private static DateTimeOffset? TryGetTimestampProperty(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var seconds))
        {
            if (seconds > 10_000_000_000)
            {
                return DateTimeOffset.FromUnixTimeMilliseconds((long)seconds);
            }
            if (seconds > 0)
            {
                return DateTimeOffset.FromUnixTimeSeconds((long)seconds);
            }
        }
        else if (prop.ValueKind == JsonValueKind.String &&
                 DateTimeOffset.TryParse(prop.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed.ToUniversalTime();
        }

        return null;
    }

    private static string? TryExtractFirstPullUrl(JsonElement item)
    {
        if (item.TryGetProperty("pull_requests", out var prs) && prs.ValueKind == JsonValueKind.Array)
        {
            using var enumerator = prs.EnumerateArray();
            while (enumerator.MoveNext())
            {
                var pr = enumerator.Current;
                var url = TryGetStringProperty(pr, "url") ?? TryGetStringProperty(pr, "html_url");
                if (!string.IsNullOrWhiteSpace(url)) return url;
            }
        }
        return null;
    }

    private static string? TryExtractAnthropicSessionRepo(JsonElement item)
    {
        if (item.TryGetProperty("session_context", out var ctx) &&
            ctx.ValueKind == JsonValueKind.Object &&
            ctx.TryGetProperty("sources", out var sources) &&
            sources.ValueKind == JsonValueKind.Array)
        {
            using var enumerator = sources.EnumerateArray();
            while (enumerator.MoveNext())
            {
                var src = enumerator.Current;
                var url = TryGetStringProperty(src, "url");
                if (string.IsNullOrWhiteSpace(url)) continue;
                var trimmed = url.TrimEnd('/');
                if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                {
                    trimmed = trimmed[..^4];
                }
                var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    return $"{parts[^2]}/{parts[^1]}";
                }
                return trimmed;
            }
        }
        return null;
    }

    private static bool HasNonEmptyStringProperty(JsonElement element, string propertyName) =>
        element.TryGetProperty(propertyName, out var prop) &&
        prop.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(prop.GetString());

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : string.Concat(value.AsSpan(0, maxLength - 1), "…");
}
