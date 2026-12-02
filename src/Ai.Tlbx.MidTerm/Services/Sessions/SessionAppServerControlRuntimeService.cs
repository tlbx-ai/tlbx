using System.Globalization;
using Ai.Tlbx.MidTerm.Common.Logging;
using Ai.Tlbx.MidTerm.Common.Protocol;
using Ai.Tlbx.MidTerm.Models.Sessions;
using Ai.Tlbx.MidTerm.Settings;

namespace Ai.Tlbx.MidTerm.Services.Sessions;

public sealed class SessionAppServerControlRuntimeService : IAsyncDisposable, ISessionAppServerControlHeatSource
{
    private readonly TtyHostSessionManager _sessionManager;
    private readonly AiCliProfileService _profileService;
    private readonly SessionAppServerControlHostRuntimeService _hostRuntime;

    public SessionAppServerControlRuntimeService(
        TtyHostSessionManager sessionManager,
        AiCliProfileService profileService,
        SessionAppServerControlHostRuntimeService hostRuntime,
        SettingsService? settingsService = null)
    {
        _sessionManager = sessionManager;
        _profileService = profileService;
        _hostRuntime = hostRuntime;
        sessionManager.OnSessionClosed += Forget;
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
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sessionManager);

        var recovered = 0;
        var pendingAutoResume = new List<SessionInfoDto>();
        foreach (var session in sessionManager.GetSessionList(includeHidden: true).Sessions)
        {
            ct.ThrowIfCancellationRequested();

            var profile = ResolveAttachProfile(session);
            if (!_hostRuntime.IsEnabledFor(profile))
            {
                continue;
            }

            if (_hostRuntime.MayHaveRecoverableHost(session.Id))
            {
                try
                {
                    if (await _hostRuntime.RecoverExistingHostAsync(session.Id, profile, session, ct: ct).ConfigureAwait(false))
                    {
                        recovered++;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn(() => $"App Server Controller runtime recovery failed for {session.Id}: {ex.Message}");
                    await _hostRuntime.DetachAsync(session.Id, ct).ConfigureAwait(false);
                }

                continue;
            }

            if (session.AppServerControlOnly && !string.IsNullOrWhiteSpace(session.AppServerControlResumeThreadId))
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

    public async Task<AppServerControlCommandAcceptedResponse> CompactThreadAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        if (!_hostRuntime.OwnsSession(sessionId))
        {
            throw new InvalidOperationException("App Server Controller runtime is not attached.");
        }

        return await _hostRuntime.CompactThreadAsync(sessionId, ct).ConfigureAwait(false);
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
