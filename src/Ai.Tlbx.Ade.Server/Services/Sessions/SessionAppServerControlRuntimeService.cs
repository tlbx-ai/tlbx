using System.Globalization;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed class SessionAppServerControlRuntimeService : IAsyncDisposable, ISessionAppServerControlHeatSource
{
    private readonly TtyHostSessionManager _sessionManager;
    private readonly AiCliProfileService _profileService;
    private readonly SessionAppServerControlHostRuntimeService _hostRuntime;
    private readonly ConversationIndexService? _conversationIndex;

    public SessionAppServerControlRuntimeService(
        TtyHostSessionManager sessionManager,
        AiCliProfileService profileService,
        SessionAppServerControlHostRuntimeService hostRuntime,
        SettingsService? settingsService = null,
        ConversationIndexService? conversationIndex = null)
    {
        _sessionManager = sessionManager;
        _profileService = profileService;
        _hostRuntime = hostRuntime;
        _conversationIndex = conversationIndex;
        sessionManager.OnSessionClosed += Forget;
        _hostRuntime.HistoryWindowCached += OnHistoryWindowCached;
    }

    private void OnHistoryWindowCached(
        string sessionId,
        string profile,
        string workingDirectory,
        AppServerControlHistoryWindowResponse window)
    {
        if (_conversationIndex is null)
        {
            return;
        }

        var session = _sessionManager.GetSession(sessionId);
        _conversationIndex.RecordSessionWindowSnapshot(
            sessionId,
            profile,
            string.IsNullOrWhiteSpace(workingDirectory) ? (session?.CurrentDirectory ?? string.Empty) : workingDirectory,
            session?.Topic,
            window);
    }

    public async Task<bool> EnsureAttachedAsync(
        string sessionId,
        SessionInfoDto session,
        string? resumeThreadIdOverride = null,
        CancellationToken ct = default)
    {
        // A connected transport may still be initializing its native provider.
        // The host's gate joins the real attach; ownership alone is not readiness.
        var profile = ResolveAttachProfile(session);
        if (!IsAttachableProfile(profile))
        {
            if (session.AppServerControlOnly)
            {
                await _hostRuntime.RecordAttachFailureAsync(sessionId, profile,
                    $"Agent Controller runtime is not enabled for profile '{profile}'.", ct).ConfigureAwait(false);
            }
            return false;
        }

        var cwd = session.CurrentDirectory;
        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
        {
            if (session.AppServerControlOnly)
            {
                await _hostRuntime.RecordAttachFailureAsync(sessionId, profile,
                    "Agent Controller working directory is missing or unavailable.", ct).ConfigureAwait(false);
            }
            return false;
        }

        try
        {
            return await _hostRuntime.EnsureAttachedAsync(sessionId, profile, session, resumeThreadIdOverride, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"App Server Controller host attach failed for {sessionId}. {ex.Message}");
            await _hostRuntime.RecordAttachFailureAsync(sessionId, profile, ex.Message, ct).ConfigureAwait(false);
            return false;
        }
    }

    public async Task DiscoverExistingSessionsAsync(
        TtyHostSessionManager sessionManager,
        Func<string, bool>? isRestoringAutomation = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sessionManager);

        var sessions = sessionManager.GetSessionList(includeHidden: true).Sessions;
        var orphaned = await _hostRuntime.TerminateOrphanedHostsAsync(
            sessions.Select(static session => session.Id).ToHashSet(StringComparer.Ordinal), ct).ConfigureAwait(false);
        if (orphaned > 0)
        {
            Log.Info(() => string.Create(CultureInfo.InvariantCulture, $"Ended {orphaned} agent hosts without a session."));
        }

        var recovered = 0;
        var pendingAutoResume = new List<SessionInfoDto>();
        foreach (var session in sessions)
        {
            ct.ThrowIfCancellationRequested();

            var profile = ResolveAttachProfile(session);
            if (!_hostRuntime.IsEnabledFor(profile))
            {
                continue;
            }

            var scheduled = session.AppServerControlOnly && isRestoringAutomation?.Invoke(session.Id) == true;
            if (_hostRuntime.MayHaveRecoverableHost(session.Id))
            {
                try
                {
                    if (await _hostRuntime.RecoverExistingHostAsync(session.Id, profile, session, ct: ct).ConfigureAwait(false))
                    {
                        recovered++;
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn(() => $"App Server Controller runtime recovery failed for {session.Id}: {ex.Message}");
                    await _hostRuntime.DetachAsync(session.Id, ct).ConfigureAwait(false);
                }

                if (!scheduled) continue;
            }

            // Before the first scheduled prompt a fresh controller may not yet have a native thread ID.
            if (scheduled || (session.AppServerControlOnly && !string.IsNullOrWhiteSpace(session.AppServerControlResumeThreadId)))
            {
                pendingAutoResume.Add(session);
            }
        }

        var resumed = 0;
        if (pendingAutoResume.Count > 0)
        {
            using var gate = new SemaphoreSlim(3, 3);
            var tasks = pendingAutoResume.Select(async session =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (await EnsureAttachedAsync(session.Id, session, session.AppServerControlResumeThreadId, ct).ConfigureAwait(false))
                    {
                        Interlocked.Increment(ref resumed);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.Warn(() => $"App Server Controller auto-resume failed for {session.Id}: {ex.Message}");
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }

        Log.Info(() => string.Create(CultureInfo.InvariantCulture,
            $"SessionAppServerControlRuntimeService: Recovered {recovered} existing and auto-resumed {resumed} restored App Server Controller runtimes on startup."));
    }

    public bool IsAttached(string sessionId)
    {
        return _hostRuntime.OwnsSession(sessionId);
    }

    public bool IsEnabledFor(string? profile)
    {
        return _hostRuntime.IsEnabledFor(profile);
    }

    public Task<TtyHostGitRepoMetadata[]?> GetGitMetadataAsync(string sessionId, CancellationToken ct = default)
    {
        return _hostRuntime.GetGitMetadataAsync(sessionId, ct);
    }

    public Task<TtyHostGitRepoMetadata[]?> SetGitMetadataAsync(
        string sessionId,
        IEnumerable<TtyHostGitRepoMetadata> repos,
        CancellationToken ct = default)
    {
        return _hostRuntime.SetGitMetadataAsync(sessionId, repos, ct);
    }

    public Task<bool> ResumeAsync(SessionInfoDto session, string threadId, string workingDirectory, CancellationToken ct)
    {
        var profile = ResolveAttachProfile(session);
        if (!session.AppServerControlOnly || !IsAttachableProfile(profile))
            throw new InvalidOperationException("Resume requires a dedicated Agent Controller session.");
        session.CurrentDirectory = workingDirectory;
        session.AgentAttachPoint = null;
        return _hostRuntime.ResumeAsync(session.Id, profile, session, threadId, () =>
        {
            _sessionManager.SetAppServerControlResumeThreadId(session.Id, threadId);
            _sessionManager.SetAgentWorkingDirectory(session.Id, workingDirectory);
        }, ct);
    }

    public async Task<AgentHarnessHandoffResponse> SwitchHarnessAsync(
        SessionInfoDto session,
        AgentHarnessHandoffRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(request);

        if (!session.AppServerControlOnly)
        {
            throw new InvalidOperationException("Harness handoff requires a dedicated Agent Controller session.");
        }

        var targetProfile = (request.TargetProvider ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(targetProfile) || !IsAttachableProfile(targetProfile))
        {
            throw new InvalidOperationException($"Target harness '{request.TargetProvider}' is not installed or enabled.");
        }

        var fromProfile = ResolveAttachProfile(session);
        if (string.IsNullOrWhiteSpace(fromProfile))
        {
            fromProfile = session.ProfileHint?.Trim().ToLowerInvariant() ?? "unknown";
        }

        var cwd = session.CurrentDirectory ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
        {
            throw new InvalidOperationException("Session working directory is missing or unavailable.");
        }

        // Fast path: switching model/effort/permission/fastMode on the same already-attached
        // harness does not need host teardown or a redundant self-handoff envelope.
        if (string.Equals(fromProfile, targetProfile, StringComparison.OrdinalIgnoreCase) &&
            _hostRuntime.OwnsSession(session.Id))
        {
            var sameHarnessWindow = _hostRuntime.TryGetCachedHistoryWindow(session.Id, out var sameCached)
                ? sameCached
                : await GetHistoryWindowAsync(session.Id, startIndex: null, count: 16, updateCache: false, ct: ct).ConfigureAwait(false);
            var activeThreadId = sameHarnessWindow?.Thread?.ThreadId;
            if (string.IsNullOrWhiteSpace(activeThreadId))
            {
                activeThreadId = session.AppServerControlResumeThreadId;
            }

            var currentModel = sameHarnessWindow?.QuickSettings?.Model;
            var configSettings = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(request.TargetModel))
            {
                configSettings["model"] = JsonSerializer.SerializeToElement(request.TargetModel.Trim(), AppServerControlHostJsonContext.Default.String);
            }
            if (!string.IsNullOrWhiteSpace(request.TargetEffort))
            {
                configSettings["effort"] = JsonSerializer.SerializeToElement(request.TargetEffort.Trim(), AppServerControlHostJsonContext.Default.String);
            }
            if (!string.IsNullOrWhiteSpace(request.TargetPermissionMode))
            {
                configSettings["permissionMode"] = JsonSerializer.SerializeToElement(request.TargetPermissionMode.Trim(), AppServerControlHostJsonContext.Default.String);
            }
            if (request.TargetFastMode is bool sameFast)
            {
                configSettings["fastMode"] = JsonSerializer.SerializeToElement(
                    sameFast ? AppServerControlQuickSettings.FastModeOn : AppServerControlQuickSettings.FastModeOff,
                    AppServerControlHostJsonContext.Default.String);
            }

            if (configSettings.Count > 0 && !string.IsNullOrWhiteSpace(activeThreadId))
            {
                await ConfigureAsync(
                    session.Id,
                    new AppServerControlConfigureRequest
                    {
                        ExpectedThreadId = activeThreadId,
                        Settings = configSettings
                    },
                    ct).ConfigureAwait(false);
            }

            var updatedSameWindow = _hostRuntime.TryGetCachedHistoryWindow(session.Id, out var postCfg) ? postCfg : sameHarnessWindow;
            var sameResolvedModel = !string.IsNullOrWhiteSpace(request.TargetModel)
                ? request.TargetModel.Trim()
                : updatedSameWindow?.QuickSettings?.Model ?? currentModel;
            var sameConversationId = _conversationIndex?.EnsureConversationForSession(
                session.Id,
                targetProfile,
                activeThreadId,
                cwd,
                tlbxTopic: session.Topic,
                model: sameResolvedModel,
                effort: request.TargetEffort ?? updatedSameWindow?.QuickSettings?.Effort,
                permissionMode: request.TargetPermissionMode ?? updatedSameWindow?.QuickSettings?.PermissionMode,
                fastMode: request.TargetFastMode) ?? $"conv_{Guid.NewGuid():N}"[..17];

            string? sameImmediateTurnId = null;
            var samePromptText = !string.IsNullOrWhiteSpace(request.Message)
                ? request.Message.Trim()
                : !string.IsNullOrWhiteSpace(request.HandoffNote)
                    ? request.HandoffNote.Trim()
                    : null;
            if (!string.IsNullOrWhiteSpace(samePromptText))
            {
                var turnStart = await StartTurnAsync(
                    session.Id,
                    new AppServerControlTurnRequest
                    {
                        Text = samePromptText,
                        Model = request.TargetModel,
                        Effort = request.TargetEffort,
                        PermissionMode = request.TargetPermissionMode,
                        FastMode = request.TargetFastMode is bool fm
                            ? (fm ? AppServerControlQuickSettings.FastModeOn : AppServerControlQuickSettings.FastModeOff)
                            : null,
                        Attachments = []
                    },
                    ct).ConfigureAwait(false);
                sameImmediateTurnId = turnStart.TurnId;
            }

            return new AgentHarnessHandoffResponse
            {
                SessionId = session.Id,
                ConversationId = sameConversationId,
                FromProvider = fromProfile,
                FromModel = currentModel,
                ToProvider = targetProfile,
                ToModel = sameResolvedModel,
                ResumedExistingSegment = true,
                HandoffMode = "none",
                IncludedTurns = 0,
                SkippedToolCalls = 0,
                HandoffChars = 0,
                PendingInlineDelivery = false,
                ImmediateTurnId = sameImmediateTurnId
            };
        }

        // Snapshot canonical RAM history before swapping the underlying AgentHost.
        var historyItems = new List<AppServerControlHistoryItem>();
        string? fromModel = null;
        string? fromThreadId = session.AppServerControlResumeThreadId;
        string? agentTopic = null;

        if (_hostRuntime.OwnsSession(session.Id))
        {
            var latestWindow = await GetHistoryWindowAsync(session.Id, startIndex: null, count: 128, updateCache: false, ct: ct).ConfigureAwait(false);
            if (latestWindow is not null)
            {
                fromModel = latestWindow.QuickSettings?.Model;
                if (!string.IsNullOrWhiteSpace(latestWindow.Thread?.ThreadId))
                {
                    fromThreadId = latestWindow.Thread.ThreadId;
                }

                var pages = new List<List<AppServerControlHistoryItem>> { latestWindow.History };
                var cursorEnd = latestWindow.HistoryWindowStart;
                while (cursorEnd > 0)
                {
                    var pageStart = Math.Max(0, cursorEnd - 128);
                    var page = await GetHistoryWindowAsync(session.Id, pageStart, cursorEnd - pageStart, updateCache: false, ct: ct).ConfigureAwait(false);
                    if (page is null || page.History.Count == 0)
                    {
                        break;
                    }

                    pages.Add(page.History);
                    cursorEnd = page.HistoryWindowStart;
                }

                pages.Reverse();
                foreach (var page in pages)
                {
                    historyItems.AddRange(page);
                }

                foreach (var item in historyItems)
                {
                    if (string.Equals(item.Kind, "user", StringComparison.OrdinalIgnoreCase))
                    {
                        var cleaned = HarnessHandoffBuilder.StripExistingHandoffEnvelope(item.Body);
                        if (!string.IsNullOrWhiteSpace(cleaned))
                        {
                            agentTopic = cleaned.Length <= 120 ? cleaned : cleaned[..119] + "…";
                            break;
                        }
                    }
                }
            }
        }

        var existingConversationId = _conversationIndex?.GetConversationIdForSession(session.Id);
        var conversationId = !string.IsNullOrWhiteSpace(existingConversationId)
            ? existingConversationId
            : _conversationIndex?.EnsureConversationForSession(
                session.Id,
                fromProfile,
                fromThreadId,
                cwd,
                tlbxTopic: session.Topic,
                agentTopic: agentTopic,
                model: fromModel) ?? $"conv_{Guid.NewGuid():N}"[..17];

        // Check if we previously ran on targetProfile in this conversation -> delta resume (A -> B -> A).
        var previousTargetSegment = _conversationIndex?.TryFindPreviousSegmentForProvider(session.Id, targetProfile);
        var resumeSegmentThreadId = previousTargetSegment?.NativeThreadId;
        var isDelta = !string.IsNullOrWhiteSpace(resumeSegmentThreadId);

        // When returning to a previously visited harness (A -> B -> ... -> A), find the last
        // handoff divider where targetProfile handed off so the delta only contains turns that
        // happened on other harnesses after targetProfile left.
        long? deltaAfterOrder = null;
        if (isDelta)
        {
            if (string.Equals(fromProfile, targetProfile, StringComparison.Ordinal))
            {
                deltaAfterOrder = previousTargetSegment?.LastHandedOffOrder;
            }
            else
            {
                deltaAfterOrder = FindLastDepartureOrderForProvider(historyItems, targetProfile);
            }
        }

        var handoff = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
            ConversationId: conversationId,
            FromProvider: fromProfile,
            FromModel: fromModel,
            FromThreadId: fromThreadId,
            ToProvider: targetProfile,
            ToModel: request.TargetModel,
            WorkingDirectory: cwd,
            TlbxTopic: session.Topic,
            AgentTopic: agentTopic,
            HandoffNote: request.HandoffNote,
            IsDelta: isDelta,
            AfterOrder: deltaAfterOrder,
            HistoryItems: historyItems));

        var targetPreferences = BuildTargetPreferencesOverride(request);
        session.ProfileHint = targetProfile;
        session.AgentAttachPoint = null;

        var resumedExistingSegment = false;
        var attached = false;
        if (!string.IsNullOrWhiteSpace(resumeSegmentThreadId))
        {
            session.AppServerControlResumeThreadId = resumeSegmentThreadId;
            attached = await _hostRuntime.SwitchHarnessAsync(
                session.Id,
                targetProfile,
                session,
                resumeSegmentThreadId,
                targetPreferences,
                () =>
                {
                    _sessionManager.SetProfileHint(session.Id, targetProfile);
                    _sessionManager.SetAppServerControlResumeThreadId(session.Id, resumeSegmentThreadId);
                },
                ct).ConfigureAwait(false);
            resumedExistingSegment = attached;
        }

        if (!attached)
        {
            // Fallback (or fresh first switch): start a clean native thread on targetProfile with a full handoff.
            if (isDelta)
            {
                handoff = HarnessHandoffBuilder.Build(new HarnessHandoffBuildInput(
                    ConversationId: conversationId,
                    FromProvider: fromProfile,
                    FromModel: fromModel,
                    FromThreadId: fromThreadId,
                    ToProvider: targetProfile,
                    ToModel: request.TargetModel,
                    WorkingDirectory: cwd,
                    TlbxTopic: session.Topic,
                    AgentTopic: agentTopic,
                    HandoffNote: request.HandoffNote,
                    IsDelta: false,
                    AfterOrder: null,
                    HistoryItems: historyItems));
            }

            session.AppServerControlResumeThreadId = null;
            attached = await _hostRuntime.SwitchHarnessAsync(
                session.Id,
                targetProfile,
                session,
                resumeThreadIdOverride: null,
                targetPreferences,
                () =>
                {
                    _sessionManager.SetProfileHint(session.Id, targetProfile);
                    _sessionManager.SetAppServerControlResumeThreadId(session.Id, null);
                },
                ct).ConfigureAwait(false);
        }

        if (!attached)
        {
            var detail = _hostRuntime.GetLastAttachError(session.Id);
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(detail)
                ? $"Failed to attach target harness '{targetProfile}'."
                : $"Failed to attach target harness '{targetProfile}': {detail}");
        }

        var newWindow = _hostRuntime.TryGetCachedHistoryWindow(session.Id, out var cached) ? cached : null;
        var newThreadId = newWindow?.Thread?.ThreadId;
        var resolvedModel = !string.IsNullOrWhiteSpace(newWindow?.QuickSettings?.Model)
            ? newWindow.QuickSettings.Model
            : request.TargetModel;

        if (!string.IsNullOrWhiteSpace(newThreadId))
        {
            _sessionManager.SetAppServerControlResumeThreadId(session.Id, newThreadId);
        }

        var hasHandoffEnvelope = !string.Equals(handoff.HandoffMode, "none", StringComparison.Ordinal);
        if (hasHandoffEnvelope)
        {
            _hostRuntime.StagePendingHandoff(session.Id, handoff.Envelope);
        }
        else
        {
            _hostRuntime.ClearPendingHandoff(session.Id);
        }

        if (!resumedExistingSegment || (newWindow?.HistoryCount ?? 0) == 0)
        {
            var carriedHistory = new List<AppServerControlHistoryItem>(historyItems.Count + 1);
            carriedHistory.AddRange(historyItems);
            if (historyItems.Count > 0 || hasHandoffEnvelope)
            {
                var fromSide = string.IsNullOrWhiteSpace(fromModel) ? fromProfile : $"{fromProfile} ({fromModel})";
                var toSide = string.IsNullOrWhiteSpace(resolvedModel) ? targetProfile : $"{targetProfile} ({resolvedModel})";
                var metaParts = new List<string>(2);
                if (handoff.IncludedTurns > 0) metaParts.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{handoff.IncludedTurns} turns"));
                if (handoff.SkippedToolCalls > 0) metaParts.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{handoff.SkippedToolCalls} tools omitted"));
                var dividerNow = DateTimeOffset.UtcNow;
                carriedHistory.Add(new AppServerControlHistoryItem
                {
                    EntryId = $"handoff-divider:{Guid.NewGuid():N}",
                    Kind = "notice",
                    ItemType = "harness_handoff",
                    Title = $"{fromSide} → {toSide}",
                    Status = metaParts.Count > 0 ? string.Join(" · ", metaParts) : string.Empty,
                    Body = ExtractHandoffDividerBody(handoff.Envelope),
                    EstimatedHeightPx = 72,
                    CreatedAt = dividerNow,
                    UpdatedAt = dividerNow
                });
            }
            _hostRuntime.SetHandoffHistoryPrefix(session.Id, carriedHistory);
        }
        else
        {
            _hostRuntime.ClearHandoffHistoryPrefix(session.Id);
        }

        _conversationIndex?.RecordHarnessSwitch(
            sessionId: session.Id,
            fromProvider: fromProfile,
            fromNativeThreadId: fromThreadId,
            fromLastHandedOffOrder: handoff.MaxObservedOrder,
            toProvider: targetProfile,
            toNativeThreadId: newThreadId,
            toModel: resolvedModel,
            toEffort: request.TargetEffort ?? newWindow?.QuickSettings?.Effort,
            toPermissionMode: request.TargetPermissionMode ?? newWindow?.QuickSettings?.PermissionMode,
            toFastMode: request.TargetFastMode,
            workingDirectory: cwd,
            tlbxTopic: session.Topic,
            agentTopic: agentTopic,
            handoffSnapshot: hasHandoffEnvelope ? handoff.Envelope : null);

        string? immediateTurnId = null;
        if (!string.IsNullOrWhiteSpace(request.Message))
        {
            var turnStart = await StartTurnAsync(
                session.Id,
                new AppServerControlTurnRequest
                {
                    Text = request.Message.Trim(),
                    Model = request.TargetModel,
                    Effort = request.TargetEffort,
                    PermissionMode = request.TargetPermissionMode,
                    FastMode = request.TargetFastMode is bool fm
                        ? (fm ? AppServerControlQuickSettings.FastModeOn : AppServerControlQuickSettings.FastModeOff)
                        : null,
                    Attachments = []
                },
                ct).ConfigureAwait(false);
            immediateTurnId = turnStart.TurnId;
        }

        return new AgentHarnessHandoffResponse
        {
            SessionId = session.Id,
            ConversationId = conversationId,
            FromProvider = fromProfile,
            FromModel = fromModel,
            ToProvider = targetProfile,
            ToModel = resolvedModel,
            ResumedExistingSegment = resumedExistingSegment,
            HandoffMode = handoff.HandoffMode,
            IncludedTurns = handoff.IncludedTurns,
            SkippedToolCalls = handoff.SkippedToolCalls,
            HandoffChars = handoff.Envelope.Length,
            PendingInlineDelivery = _hostRuntime.HasPendingHandoff(session.Id),
            ImmediateTurnId = immediateTurnId
        };
    }

    internal static long? FindLastDepartureOrderForProvider(
        IReadOnlyList<AppServerControlHistoryItem> historyItems,
        string provider)
    {
        if (historyItems.Count == 0 || string.IsNullOrWhiteSpace(provider))
        {
            return null;
        }

        var normalized = provider.Trim();
        for (var i = historyItems.Count - 1; i >= 0; i--)
        {
            var item = historyItems[i];
            if (!string.Equals(item.ItemType, "harness_handoff", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var title = (item.Title ?? string.Empty).Trim();
            if (title.StartsWith(normalized + " (", StringComparison.OrdinalIgnoreCase) ||
                title.StartsWith(normalized + " →", StringComparison.OrdinalIgnoreCase) ||
                title.StartsWith(normalized + " ->", StringComparison.OrdinalIgnoreCase))
            {
                return item.Order;
            }
        }

        return null;
    }

    private static string ExtractHandoffDividerBody(string envelope)
    {
        if (string.IsNullOrWhiteSpace(envelope))
        {
            return string.Empty;
        }

        const string startEnd = "-->";
        const string endMarker = "<!-- /tlbx:handoff -->";
        var startEndIdx = envelope.IndexOf(startEnd, StringComparison.Ordinal);
        var endIdx = envelope.IndexOf(endMarker, StringComparison.Ordinal);
        if (startEndIdx >= 0 && endIdx > startEndIdx + startEnd.Length)
        {
            return envelope[(startEndIdx + startEnd.Length)..endIdx].Trim();
        }

        return envelope.Trim();
    }

    private static Dictionary<string, string?>? BuildTargetPreferencesOverride(AgentHarnessHandoffRequest request)
    {
        var prefs = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(request.TargetModel))
        {
            prefs["model"] = request.TargetModel.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.TargetEffort))
        {
            prefs["effort"] = request.TargetEffort.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.TargetPermissionMode))
        {
            prefs["permissionMode"] = request.TargetPermissionMode.Trim();
        }

        if (request.TargetFastMode is bool fastMode)
        {
            prefs["fastMode"] = fastMode
                ? AppServerControlQuickSettings.FastModeOn
                : AppServerControlQuickSettings.FastModeOff;
        }

        return prefs.Count > 0 ? prefs : null;
    }

    public Task DetachAsync(string sessionId, CancellationToken ct = default)
    {
        return _hostRuntime.DetachAsync(sessionId, ct);
    }

    public bool TryGetRuntimeSummary(string sessionId, out AppServerControlRuntimeSummary summary)
    {
        return _hostRuntime.TryGetRuntimeSummary(sessionId, out summary);
    }

    public bool HasHistory(string sessionId)
    {
        return _hostRuntime.HasHistory(sessionId);
    }

    public bool TryGetCachedHistoryWindow(string sessionId, out AppServerControlHistoryWindowResponse historyWindow)
    {
        return _hostRuntime.TryGetCachedHistoryWindow(sessionId, out historyWindow);
    }

    public event Action<string>? TextActivity
    {
        add => _hostRuntime.TextActivity += value;
        remove => _hostRuntime.TextActivity -= value;
    }

    public event Action<string>? StateChanged
    {
        add => _hostRuntime.StateChanged += value;
        remove => _hostRuntime.StateChanged -= value;
    }

    public event Action<TerminalNotificationMessage>? NotificationRequested
    {
        add => _hostRuntime.NotificationRequested += value;
        remove => _hostRuntime.NotificationRequested -= value;
    }

    public SessionAppServerControlHeatSnapshot GetHeatSnapshot(string sessionId)
    {
        var isBusy = _hostRuntime.IsBusy(sessionId);
        var now = DateTimeOffset.UtcNow;
        var activityAt = isBusy ? now : _hostRuntime.GetLastActivityAt(sessionId);
        return new SessionAppServerControlHeatSnapshot
        {
            IsDedicatedSession = _sessionManager.IsAppServerControlOnly(sessionId),
            IsBusy = isBusy,
            CurrentHeat = isBusy ? 1.0 : TerminalHeat.FromTextOutput(activityAt, now),
            LastActivityAt = activityAt
        };
    }

    public Task<AppServerControlHistoryWindowResponse?> GetHistoryWindowAsync(
        string sessionId,
        int? startIndex = null,
        int? count = null,
        int? viewportWidth = null,
        bool updateCache = true,
        CancellationToken ct = default)
    {
        return _hostRuntime.GetHistoryWindowAsync(sessionId, startIndex, count, viewportWidth, updateCache, ct);
    }

    public AppServerControlHistoryPatchSubscription SubscribeHistoryPatches(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        return _hostRuntime.SubscribeHistoryPatches(sessionId, cancellationToken);
    }

    public async Task<bool> TrySendPromptAsync(
        string sessionId,
        SessionPromptRequest request,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId))
        {
            return false;
        }

        return await _hostRuntime.TrySendPromptAsync(sessionId, request, ct).ConfigureAwait(false);
    }

    public async Task<AppServerControlTurnStartResponse> StartTurnAsync(
        string sessionId,
        AppServerControlTurnRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return await _hostRuntime.StartTurnAsync(sessionId, request, ct).ConfigureAwait(false);
    }

    internal bool IsAutomationIdle(string sessionId) => _hostRuntime.IsAutomationIdle(sessionId);

    internal Task<bool> TryStartAutomationTurnAsync(
        string sessionId, string prompt, Func<bool> stillDue, CancellationToken ct) =>
        _hostRuntime.TryStartAutomationTurnAsync(sessionId, prompt, stillDue, ct);

    public async Task<AppServerControlTurnStartResponse> SendComposerTurnAsync(
        string sessionId,
        AppServerControlTurnRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await _hostRuntime.SendComposerTurnAsync(sessionId, request, ct).ConfigureAwait(false);
    }

    public async Task<AppServerControlCommandAcceptedResponse> InterruptTurnAsync(
        string sessionId,
        AppServerControlInterruptRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return await _hostRuntime.InterruptTurnAsync(sessionId, request, ct).ConfigureAwait(false);
    }

    public Task<AppServerControlCommandAcceptedResponse> CancelToolCallAsync(
        string sessionId,
        string toolCallId,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return _hostRuntime.CancelTargetAsync(sessionId, "tool.cancel", toolCallId, ct);
    }

    public Task<AppServerControlCommandAcceptedResponse> CancelTerminalAsync(
        string sessionId,
        string terminalId,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return _hostRuntime.CancelTargetAsync(sessionId, "terminal.cancel", terminalId, ct);
    }

    public Task<AppServerControlCommandAcceptedResponse> LogoutAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return _hostRuntime.LogoutAsync(sessionId, ct);
    }

    public Task<AppServerControlSessionListResponse> ListAgentSessionsAsync(
        string sessionId,
        AppServerControlSessionListRequest? request = null,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return _hostRuntime.ListAgentSessionsAsync(sessionId, request, ct);
    }

    public Task<AppServerControlCommandAcceptedResponse> DeleteAgentSessionAsync(
        string sessionId,
        string providerSessionId,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return _hostRuntime.DeleteAgentSessionAsync(sessionId, providerSessionId, ct);
    }

    public Task<AppServerControlSessionForkResponse> ForkAgentSessionAsync(
        string sessionId,
        AppServerControlSessionForkRequest? request = null,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId)) throw new InvalidOperationException("App Server Controller runtime is not attached.");
        return _hostRuntime.ForkAgentSessionAsync(sessionId, request, ct);
    }

    public Task<AppServerControlCommandAcceptedResponse> SetAgentSessionTitleAsync(
        string sessionId,
        AppServerControlSessionTitleRequest request,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId)) throw new InvalidOperationException("App Server Controller runtime is not attached.");
        return _hostRuntime.SetAgentSessionTitleAsync(sessionId, request, ct);
    }

    public Task<AppServerControlCommandAcceptedResponse> ArchiveAgentSessionAsync(
        string sessionId,
        string providerSessionId,
        bool unarchive,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId)) throw new InvalidOperationException("App Server Controller runtime is not attached.");
        return _hostRuntime.ArchiveAgentSessionAsync(sessionId, providerSessionId, unarchive, ct);
    }

    public Task<System.Text.Json.JsonElement> ExecuteRawAgentCommandAsync(
        string sessionId,
        string commandType,
        Action<AppServerControlHostCommandEnvelope>? configure = null,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId)) throw new InvalidOperationException("App Server Controller runtime is not attached.");
        return _hostRuntime.ExecuteRawAgentCommandAsync(sessionId, commandType, configure, ct);
    }

    public Task<AppServerControlUsageSummary> ReadUsageAsync(string sessionId, CancellationToken ct = default) =>
        _hostRuntime.ReadUsageAsync(sessionId, ct);

    public Task<AppServerControlConfigureResponse> ConfigureAsync(
        string sessionId, AppServerControlConfigureRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_hostRuntime.OwnsSession(sessionId))
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        return _hostRuntime.ConfigureAsync(sessionId, request, ct);
    }

    public async Task<AppServerControlCommandAcceptedResponse> SteerTurnAsync(
        string sessionId,
        AppServerControlSteerRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return await _hostRuntime.SteerTurnAsync(sessionId, request, ct).ConfigureAwait(false);
    }

    public void MarkPendingForkSession(string sessionId) => _hostRuntime.MarkPendingForkSession(sessionId);

    public void StagePendingHandoff(string sessionId, string envelope, IReadOnlyList<AppServerControlHistoryItem>? prefixItems = null)
    {
        _hostRuntime.StagePendingHandoff(sessionId, envelope);
        if (prefixItems is { Count: > 0 })
        {
            _hostRuntime.SetHandoffHistoryPrefix(sessionId, prefixItems);
        }
    }

    public AppServerControlHistoryWindowResponse? TryGetCachedHistoryWindow(string sessionId)
        => _hostRuntime.TryGetCachedHistoryWindow(sessionId);

    public async Task<AppServerControlCommandAcceptedResponse> CompactThreadAsync(
        string sessionId,
        string? instructions = null,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return await _hostRuntime.CompactThreadAsync(sessionId, instructions, ct).ConfigureAwait(false);
    }

    public async Task<AppServerControlCommandAcceptedResponse> RewindThreadAsync(
        string sessionId,
        AppServerControlRewindRequest? request = null,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return await _hostRuntime.RewindThreadAsync(sessionId, request, ct).ConfigureAwait(false);
    }

    public async Task<AppServerControlCommandAcceptedResponse> SetGoalAsync(
        string sessionId,
        AppServerControlGoalSetRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return await _hostRuntime.SetGoalAsync(sessionId, request, ct).ConfigureAwait(false);
    }

    public async Task<AppServerControlCommandAcceptedResponse> ResolveRequestAsync(
        string sessionId,
        string requestId,
        AppServerControlRequestDecisionRequest request,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(request);

        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return await _hostRuntime.ResolveRequestAsync(sessionId, requestId, request, ct).ConfigureAwait(false);
    }

    public async Task<AppServerControlCommandAcceptedResponse> ResolveUserInputAsync(
        string sessionId,
        string requestId,
        AppServerControlUserInputAnswerRequest request,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(request);

        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return await _hostRuntime.ResolveUserInputAsync(sessionId, requestId, request, ct).ConfigureAwait(false);
    }

    public void Forget(string sessionId)
    {
        _conversationIndex?.ClearActiveSession(sessionId);
        _hostRuntime.ClearPendingHandoff(sessionId);
        _hostRuntime.ClearHandoffHistoryPrefix(sessionId);
        _hostRuntime.Forget(sessionId);
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    private string ResolveAttachProfile(SessionInfoDto session)
    {
        var detectedProfile = _profileService.NormalizeProfile(null, session);
        if (IsAttachableProfile(detectedProfile))
        {
            return detectedProfile;
        }

        var attachPointProfile = _profileService.NormalizeProfile(session.AgentAttachPoint?.Provider);
        if (IsAttachableProfile(attachPointProfile))
        {
            return attachPointProfile;
        }

        return _hostRuntime.TryResolveRecoverableProfile(session.Id, out var recoverableProfile)
            ? recoverableProfile
            : detectedProfile;
    }

    private bool IsAttachableProfile(string? profile)
    {
        return _hostRuntime.IsEnabledFor(profile);
    }


}

public sealed class AppServerControlRuntimeSummary
{
    public string SessionId { get; init; } = string.Empty;
    public string Profile { get; init; } = string.Empty;
    public string TransportKey { get; init; } = string.Empty;
    public string TransportLabel { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public string StatusLabel { get; init; } = string.Empty;
    public string? LastError { get; init; }
    public DateTimeOffset? LastEventAt { get; init; }
    public string? AssistantText { get; init; }
    public string? UnifiedDiff { get; init; }
    public string? PendingQuestion { get; init; }
    public List<AgentSessionVibeActivity> Activities { get; init; } = [];
}
