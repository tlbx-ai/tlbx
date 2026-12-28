using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Ipc;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Hosting;
using Ai.Tlbx.Ade.Server.Services.Updates;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed partial class SessionAppServerControlHostRuntimeService : IAsyncDisposable
{
    internal const string AgentHostPathEnvironmentVariable = "MIDTERM_APP_SERVER_CONTROL_AGENTHOST_PATH";
    internal delegate bool RedirectedProcessLauncher(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        IReadOnlyList<string>? pathPrependEntries,
        string? runAsUser,
        string? runAsUserSid,
        out TtyHostSpawner.RedirectedProcessHandle? launchedProcess,
        out string? failure);

    private const string CodexMode = "codex";
    private const string ClaudeAgentSdkMode = "claude-agent-sdk";
    private const string ClaudeCloudMode = "claude-cloud";
    private const string OffMode = "off";
    private const string SyntheticMode = "synthetic";
    private const string HostModeEnvironmentVariable = "MIDTERM_APP_SERVER_CONTROL_HOST_MODE";
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(10);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    public event Action<string>? TextActivity;
    public event Action<string>? StateChanged;
    public event Action<TerminalNotificationMessage>? NotificationRequested;
    public event Action<string, string, string, AppServerControlHistoryWindowResponse>? HistoryWindowCached;
    public event Action<string, string, string?, string?, string?, AppServerControlUsageSummary, string?>? UsageObserved;

    private readonly ConcurrentDictionary<string, HostRuntimeState> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _pendingHandoffEnvelopes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _pendingForkSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string? Agent, string[] AdditionalDirectories)> _sessionLaunchExtras = new(StringComparer.Ordinal);

    public void SetSessionLaunchExtras(string sessionId, string? agent, IReadOnlyList<string>? additionalDirectories)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var cleanAgent = string.IsNullOrWhiteSpace(agent) ? null : agent.Trim();
        var dirs = additionalDirectories is { Count: > 0 }
            ? additionalDirectories.Where(static d => !string.IsNullOrWhiteSpace(d)).Select(static d => d.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : [];
        if (cleanAgent is null && dirs.Length == 0)
        {
            _sessionLaunchExtras.TryRemove(sessionId, out _);
            return;
        }
        _sessionLaunchExtras[sessionId] = (cleanAgent, dirs);
    }

    internal static List<string> BuildAntigravityAcpArguments(
        IReadOnlyList<string>? baseArguments,
        string? customAgent,
        IReadOnlyList<string>? additionalDirectories,
        string? workingDirectory)
    {
        var args = baseArguments is not null ? new List<string>(baseArguments) : [];
        if (!string.IsNullOrWhiteSpace(customAgent))
        {
            args.Add("--agent");
            args.Add(customAgent.Trim());
        }

        if (additionalDirectories is { Count: > 0 })
        {
            var normalizedCwd = !string.IsNullOrWhiteSpace(workingDirectory)
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory))
                : null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (normalizedCwd is not null) seen.Add(normalizedCwd);

            foreach (var rawDir in additionalDirectories)
            {
                if (string.IsNullOrWhiteSpace(rawDir)) continue;
                try
                {
                    var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawDir.Trim()));
                    if (Directory.Exists(full) && seen.Add(full))
                    {
                        args.Add("--add-dir");
                        args.Add(full);
                    }
                }
                catch
                {
                }
            }
        }

        return args;
    }
    private readonly ConcurrentDictionary<string, List<AppServerControlHistoryItem>> _handoffHistoryPrefixes = new(StringComparer.Ordinal);
    private readonly SettingsService _settingsService;
    private readonly AcpAgentCatalogService _acpAgentCatalog;
    private readonly MidTermInstanceIdentity _instanceIdentity;
    private readonly AppServerControlHostOwnershipRegistry _ownershipRegistry;
    private readonly bool _preserveHostsOnDispose;
    private readonly string _mode;
    private readonly RedirectedProcessLauncher _launcher;
    private readonly SessionPathAllowlistService? _pathAllowlist;
    private readonly SessionControlStateService? _sessionControlState;

    internal IEnumerable<KeyValuePair<int, string>> GetProcessContextRoots() =>
        _states.Values.Where(state => state.HostPid > 0)
            .Select(state => new KeyValuePair<int, string>(state.HostPid, state.SessionId));

    private Func<string, int, AppServerControlMcpServer?>? _mcpServerFactory;

    // Installed after server/auth initialization to avoid the hosts -> context -> hosts DI cycle.
    internal void ConfigureMcp(Func<string, int, AppServerControlMcpServer?> factory) => _mcpServerFactory = factory;

    internal IEnumerable<(int ProcessId, string SessionId, string ScopeIdentity)> GetMcpProcessContextRoots() =>
        _states.Values.Where(state => state.HostPid > 0 && !string.IsNullOrEmpty(state.McpScopeIdentity) &&
            // Model failures affect presentation status, not runtime identity.
            // A live IPC reader is required so disconnected hosts cannot retain
            // stale authority while their canonical scope changes unseen.
            state.Status != HostRuntimeStatus.Stopped && state.Input is not null && state.Output is not null &&
            state.ReaderTask is { IsCompleted: false })
            .Select(state => (state.HostPid, state.SessionId, state.McpScopeIdentity!));

    public SessionAppServerControlHostRuntimeService(
        SettingsService settingsService,
        MidTermInstanceIdentity? instanceIdentity = null,
        string? mode = null,
        AcpAgentCatalogService? acpAgentCatalog = null,
        SessionPathAllowlistService? pathAllowlist = null,
        SessionControlStateService? sessionControlState = null)
        : this(settingsService, instanceIdentity, mode, null, acpAgentCatalog, pathAllowlist, sessionControlState)
    {
    }

    internal SessionAppServerControlHostRuntimeService(
        SettingsService settingsService,
        MidTermInstanceIdentity? instanceIdentity,
        string? mode,
        RedirectedProcessLauncher? launcher,
        AcpAgentCatalogService? acpAgentCatalog = null,
        SessionPathAllowlistService? pathAllowlist = null,
        SessionControlStateService? sessionControlState = null)
    {
        _settingsService = settingsService;
        _sessionControlState = sessionControlState;
        _pathAllowlist = pathAllowlist;
        _acpAgentCatalog = acpAgentCatalog ?? new AcpAgentCatalogService(settingsService);
        _instanceIdentity = instanceIdentity ?? MidTermInstanceIdentity.Load(
            Path.Combine(Path.GetTempPath(), "midterm-test-agenthost", Guid.NewGuid().ToString("N")),
            0);
        _ownershipRegistry = new AppServerControlHostOwnershipRegistry(
            Path.Combine(
                Path.GetDirectoryName(_instanceIdentity.SessionRegistryPath) ?? Path.GetTempPath(),
                $"appServerControl-host-sessions-{_instanceIdentity.InstanceId}.json"));
        _preserveHostsOnDispose = !IsTestBinaryBaseDirectory(AppContext.BaseDirectory);
        _mode = NormalizeMode(mode ?? Environment.GetEnvironmentVariable(HostModeEnvironmentVariable));
        _launcher = launcher ?? TtyHostSpawner.TryStartAgentHost;
    }

    public bool IsEnabledFor(string? profile)
    {
        return _mode is SyntheticMode or CodexMode &&
            (string.Equals(profile, AiCliProfileService.CodexProfile, StringComparison.Ordinal) ||
             string.Equals(profile, AiCliProfileService.ClaudeProfile, StringComparison.Ordinal) ||
             string.Equals(profile, AiCliProfileService.ClaudeCloudProfile, StringComparison.Ordinal) ||
                _acpAgentCatalog.ContainsProfile(profile));
    }

    internal bool TryResolveRecoverableProfile(string sessionId, [NotNullWhen(true)] out string? profile)
    {
        profile = null;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        if (_states.TryGetValue(sessionId, out var state))
        {
            var connectedProfile = NormalizeRecoverableProfile(state.Profile);
            if (connectedProfile is not null)
            {
                profile = connectedProfile;
                return true;
            }

            var cachedHistoryProfile = NormalizeRecoverableProfile(state.CachedHistoryWindow?.Provider);
            if (cachedHistoryProfile is not null)
            {
                profile = cachedHistoryProfile;
                return true;
            }
        }

        var recordedProfile = _ownershipRegistry.GetSessions()
            .Where(record => string.Equals(record.SessionId, sessionId, StringComparison.Ordinal))
            .Select(record => NormalizeRecoverableProfile(record.Profile))
            .FirstOrDefault(candidate => candidate is not null);
        if (recordedProfile is not null)
        {
            profile = recordedProfile;
            return true;
        }

        return false;
    }

    public bool OwnsSession(string sessionId)
    {
        return _states.TryGetValue(sessionId, out var state) && state.ProviderReady &&
               state.ReaderTask is { IsCompleted: false } &&
               state.Input is not null &&
               state.Output is not null &&
               state.Status is not HostRuntimeStatus.None and not HostRuntimeStatus.Stopped;
    }

    public async Task<TtyHostGitRepoMetadata[]?> GetGitMetadataAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        if (!_states.TryGetValue(sessionId, out var state))
        {
            return null;
        }

        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (state.Input is null || state.Output is null)
            {
                return null;
            }

            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "session.git-metadata.get"
                },
                ct).ConfigureAwait(false);
            return result.GitMetadata?.Repos.ToArray() ?? [];
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<TtyHostGitRepoMetadata[]?> SetGitMetadataAsync(
        string sessionId,
        IEnumerable<TtyHostGitRepoMetadata> repos,
        CancellationToken ct = default)
    {
        if (!_states.TryGetValue(sessionId, out var state))
        {
            return null;
        }

        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (state.Input is null || state.Output is null)
            {
                return null;
            }

            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "session.git-metadata.set",
                    GitMetadata = new AppServerControlHostGitMetadata { Repos = repos.ToList() }
                },
                ct).ConfigureAwait(false);
            return result.GitMetadata?.Repos.ToArray();
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<bool> EnsureAttachedAsync(
        string sessionId,
        string profile,
        SessionInfoDto session,
        string? resumeThreadIdOverride = null,
        CancellationToken ct = default)
    {
        return await EnsureAttachedAsync(
            sessionId,
            profile,
            session,
            resumeThreadIdOverride,
            allowSpawn: true,
            ct).ConfigureAwait(false);
    }

    public Task<bool> ResumeAsync(string sessionId, string profile, SessionInfoDto session,
        string threadId, Action prepareReplacement, CancellationToken ct)
    {
        ClearHandoffHistoryPrefix(sessionId);
        return EnsureAttachedAsync(sessionId, profile, session, threadId, allowSpawn: true, ct, prepareReplacement);
    }

    public Task<bool> SwitchHarnessAsync(
        string sessionId,
        string targetProfile,
        SessionInfoDto session,
        string? resumeThreadIdOverride,
        Dictionary<string, string?>? targetPreferencesOverride,
        Action prepareReplacement,
        CancellationToken ct) =>
        EnsureAttachedAsync(
            sessionId,
            targetProfile,
            session,
            resumeThreadIdOverride,
            allowSpawn: true,
            ct,
            prepareReplacement,
            targetPreferencesOverride);

    public void MarkPendingForkSession(string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _pendingForkSessions[sessionId] = true;
        }
    }

    public AppServerControlSwarm? GetSwarm(string sessionId)
    {
        if (!_states.TryGetValue(sessionId, out var state)) return null;
        lock (state.HistoryCacheSync) return state.CachedHistoryWindow?.Session.Swarm;
    }

    public AppServerControlHistoryWindowResponse? TryGetCachedHistoryWindow(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_states.TryGetValue(sessionId, out var state))
            return null;
        lock (state.HistoryCacheSync)
        {
            return state.CachedHistoryWindow is null ? null : CloneHistoryWindow(state.CachedHistoryWindow);
        }
    }

    public void StagePendingHandoff(string sessionId, string envelope)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(envelope))
        {
            return;
        }

        _pendingHandoffEnvelopes[sessionId] = envelope;
    }

    public void ClearPendingHandoff(string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _pendingHandoffEnvelopes.TryRemove(sessionId, out _);
        }
    }

    public bool HasPendingHandoff(string sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) && _pendingHandoffEnvelopes.ContainsKey(sessionId);

    public void SetHandoffHistoryPrefix(string sessionId, IReadOnlyList<AppServerControlHistoryItem> items)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        if (items.Count == 0)
        {
            _handoffHistoryPrefixes.TryRemove(sessionId, out _);
            return;
        }

        var hopId = Guid.NewGuid().ToString("N")[..8];
        var cloned = new List<AppServerControlHistoryItem>(items.Count);
        for (var index = 0; index < items.Count; index++)
        {
            var copy = CloneHistoryEntry(items[index]);
            copy.Order = index;
            if (!copy.EntryId.StartsWith("handoff:", StringComparison.Ordinal))
            {
                copy.EntryId = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"handoff:{hopId}:{index}:{copy.EntryId}");
            }
            cloned.Add(copy);
        }

        _handoffHistoryPrefixes[sessionId] = cloned;
        if (_states.TryGetValue(sessionId, out var state))
        {
            lock (state.HistoryCacheSync)
            {
                if (state.CachedHistoryWindow is { } cached)
                {
                    state.CachedHistoryWindow = MergeHandoffPrefixIntoWindow(cloned, cached, startIndex: null, count: Math.Max(80, cached.History.Count));
                }
            }
        }
    }

    public void ClearHandoffHistoryPrefix(string sessionId)
    {
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            _handoffHistoryPrefixes.TryRemove(sessionId, out _);
        }
    }

    public bool MayHaveRecoverableHost(string sessionId)
    {
        if (OwnsSession(sessionId))
        {
            return true;
        }

        if (_ownershipRegistry.GetSessions().Any(record => string.Equals(record.SessionId, sessionId, StringComparison.Ordinal)))
        {
            return true;
        }

        return AppServerControlHostEndpointDiscovery.FindEndpointPid(_instanceIdentity.InstanceId, sessionId).HasValue;
    }

    public async Task<bool> RecoverExistingHostAsync(
        string sessionId,
        string profile,
        SessionInfoDto session,
        string? resumeThreadIdOverride = null,
        CancellationToken ct = default)
    {
        return await EnsureAttachedAsync(
            sessionId,
            profile,
            session,
            resumeThreadIdOverride,
            allowSpawn: false,
            ct).ConfigureAwait(false);
    }

    private async Task<bool> EnsureAttachedAsync(
        string sessionId,
        string profile,
        SessionInfoDto session,
        string? resumeThreadIdOverride,
        bool allowSpawn,
        CancellationToken ct,
        Action? prepareReplacement = null,
        Dictionary<string, string?>? targetPreferencesOverride = null)
    {
        var workingDirectory = session.CurrentDirectory;
        if (!IsEnabledFor(profile) ||
            string.IsNullOrWhiteSpace(sessionId) ||
            string.IsNullOrWhiteSpace(workingDirectory) ||
            !Directory.Exists(workingDirectory))
        {
            return false;
        }

        var state = _states.GetOrAdd(sessionId, static id => new HostRuntimeState(id));
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        Dictionary<string, string?>? preResumePreferences = null;
        if (prepareReplacement is not null)
        {
            try
            {
                AppServerControlQuickSettingsSummary? previousSettings = state.CachedHistoryWindow?.QuickSettings;
                if (state.ProviderReady)
                {
                    var current = await SendCommandAsync(state, id => new AppServerControlHostCommandEnvelope
                    {
                        CommandId = id, SessionId = sessionId, Type = "history.window.get",
                        HistoryWindow = new() { Count = 1 }
                    }, ct).ConfigureAwait(false);
                    if (current.HistoryWindow?.CurrentTurn.State?.ToLowerInvariant() is
                        "running" or "in_progress" or "started" or "submitted")
                        throw new InvalidOperationException("Interrupt the active turn before resuming another conversation.");
                    previousSettings = current.HistoryWindow?.QuickSettings ?? previousSettings;
                }
                var sameProvider = string.Equals(state.Profile, profile, StringComparison.Ordinal);
                preResumePreferences = BuildResumeSettingsPreferences(
                    sameProvider ? previousSettings : null,
                    _settingsService.ReadAppServerControlProviderPreferences(profile));
                prepareReplacement();
                await DisposeOwnedStateAsync(state, terminateHost: true).ConfigureAwait(false);
                state.LastActivityNotificationAt = null;
            }
            catch
            {
                state.Gate.Release();
                throw;
            }
        }
        try
        {
            state.Profile = profile;
            state.WorkingDirectory = workingDirectory;
            var attachPoint = SelectAttachPoint(profile, session);

            // An IPC hello is not a completed native provider attach. In particular,
            // another waiter must not accept a transport whose attach just failed.
            if (state.ProviderReady && state.ReaderTask is { IsCompleted: false } &&
                state.Input is not null && state.Output is not null)
            {
                return true;
            }

            await DisposeStateAsync(state, terminateHost: false).ConfigureAwait(false);
            var settings = _settingsService.Load();
            var userProfileDirectory = AppServerControlHostEnvironmentResolver.ResolveConfiguredWindowsProfileDirectory(settings);
            var isCodex = string.Equals(profile, AiCliProfileService.CodexProfile, StringComparison.Ordinal);
            var isClaude = string.Equals(profile, AiCliProfileService.ClaudeProfile, StringComparison.Ordinal);
            var isClaudeCloud = string.Equals(profile, AiCliProfileService.ClaudeCloudProfile, StringComparison.Ordinal);
            ResolvedAcpAgentDefinition? acpAgent = null;
            var executablePath = attachPoint is null && (isCodex || isClaude)
                ? AiCliCommandLocator.ResolveExecutablePath(profile, session, userProfileDirectory)
                : null;
            if (!isCodex && !isClaude && !isClaudeCloud && !_acpAgentCatalog.TryResolve(profile, userProfileDirectory, out acpAgent))
            {
                state.Status = HostRuntimeStatus.Error;
                state.LastError = $"ACP executable for profile '{profile}' could not be resolved from the trusted catalog.";
                return false;
            }

            executablePath ??= acpAgent?.ExecutablePath;
            var preferredProfileDirectory = AppServerControlHostEnvironmentResolver.ResolvePreferredWindowsProfileDirectory(settings, executablePath);
            if (isClaudeCloud && string.IsNullOrWhiteSpace(preferredProfileDirectory))
            {
                preferredProfileDirectory = ProviderResumeCatalogService.ResolveProviderProfileDirectory(settings, AiCliProfileService.ClaudeProfile);
            }
            BuildLaunchEnvironment(
                settings,
                executablePath,
                preferredProfileDirectory,
                _instanceIdentity,
                out var environmentOverrides,
                out var pathPrependEntries);

            var reconnected = await TryConnectExistingHostAsync(state, profile, workingDirectory, ct).ConfigureAwait(false);
            if (!reconnected)
            {
                if (!allowSpawn)
                {
                    state.Status = HostRuntimeStatus.None;
                    state.LastError = null;
                    return false;
                }

                if (!TryResolveLaunch(profile, _mode, _settingsService.SettingsDirectory, out var launch))
                {
                    state.Status = HostRuntimeStatus.Error;
                    state.LastError = "mtagenthost executable could not be resolved.";
                    return false;
                }

                TtyHostSpawner.RedirectedProcessHandle? launchedProcess = null;
                try
                {
                    if (!_launcher(
                            launch.FileName,
                            BuildIpcLaunchArguments(launch.Arguments, sessionId, _instanceIdentity.InstanceId, _instanceIdentity.OwnerToken),
                            // Bootstrap the trusted host independently of the selected workspace.
                            // The provider receives its workspace through runtime.attach below.
                            AppContext.BaseDirectory,
                            environmentOverrides,
                            pathPrependEntries,
                            settings.RunAsUser,
                            settings.RunAsUserSid,
                            out launchedProcess,
                            out var launchFailure))
                    {
                        state.Status = HostRuntimeStatus.Error;
                        state.LastError = string.IsNullOrWhiteSpace(launchFailure)
                            ? "mtagenthost process failed to start."
                            : launchFailure;
                        return false;
                    }

                    if (launchedProcess is null)
                    {
                        state.Status = HostRuntimeStatus.Error;
                        state.LastError = "mtagenthost process launcher returned no handle.";
                        return false;
                    }

                    var launchedResources = launchedProcess.DetachForIpc();
                    state.AttachOwnedLaunch(launchedResources.Process, launchedResources.Error);
                    // Recorded before the provider attach so a restarted server knows every host it has to look after.
                    _ownershipRegistry.Upsert(sessionId, launchedResources.Process.Id, profile, workingDirectory);
                    launchedProcess.Dispose();
                    launchedProcess = null;

                    if (!await ConnectToSpawnedHostAsync(state, ct).ConfigureAwait(false))
                    {
                        state.LastError = "mtagenthost IPC endpoint did not become available.";
                        await DisposeOwnedStateAsync(state, terminateHost: true).ConfigureAwait(false);
                        state.Status = HostRuntimeStatus.Error;
                        return false;
                    }
                }
                finally
                {
                    launchedProcess?.Dispose();
                }
            }

            // Trusted hello supplies the host-owned epoch before native MCP startup.
            // A backend death while Web was disconnected changes the next hello too.
            if (_mcpServerFactory is not null && string.IsNullOrEmpty(state.McpScopeIdentity))
                throw new InvalidOperationException("TLBX_MCP_HOST_UPDATE_REQUIRED: This AgentHost does not advertise a live MCP runtime scope; update the host before configuring MCP.");
            state.Status = HostRuntimeStatus.Starting;
            // Native provider attach verifies actual MCP binding. Loaded Codex threads
            // require a scoped idle unsubscribe/resume before new config can take effect.
            var isAntigravity = string.Equals(profile, "antigravity", StringComparison.Ordinal);
            if (isAntigravity)
            {
                _ = AntigravityUsageReader.CheckVersionWarningOnceAsync(settings, workingDirectory, CancellationToken.None);
            }

            List<string> ResolveExecutableArguments()
            {
                if (!isAntigravity)
                {
                    return acpAgent?.Arguments.ToList() ?? [];
                }

                _sessionLaunchExtras.TryGetValue(sessionId, out var extras);
                return BuildAntigravityAcpArguments(
                    acpAgent?.Arguments,
                    extras.Agent,
                    extras.AdditionalDirectories,
                    workingDirectory);
            }

            Dictionary<string, string?> ResolveAttachEnvironmentVariables()
            {
                var env = acpAgent?.EnvironmentVariables is { } environment
                    ? new Dictionary<string, string?>(environment, StringComparer.Ordinal)
                    : new Dictionary<string, string?>(StringComparer.Ordinal);
                if (isClaudeCloud &&
                    _sessionLaunchExtras.TryGetValue(sessionId, out var cloudExtras) &&
                    !string.IsNullOrWhiteSpace(cloudExtras.Agent))
                {
                    env["TLBX_CLOUD_ENVIRONMENT_ID"] = cloudExtras.Agent;
                }

                return env;
            }

            AppServerControlAttachRuntimeRequest CreateAttach() => new()
                    {
                        SessionId = sessionId,
                        Provider = profile,
                        RuntimeKind = isCodex ? CodexMode : isClaude ? ClaudeAgentSdkMode : isClaudeCloud ? ClaudeCloudMode : acpAgent?.RuntimeKind ?? "acp-v1",
                        WorkingDirectory = workingDirectory,
                        InstanceId = _instanceIdentity.InstanceId,
                        OwnerToken = _instanceIdentity.OwnerToken,
                        AttachPoint = attachPoint,
                        ExecutablePath = executablePath,
                        AgentName = isClaudeCloud ? "Claude Cloud" : acpAgent?.Name,
                        ExecutableArguments = ResolveExecutableArguments(),
                        EnvironmentVariables = ResolveAttachEnvironmentVariables(),
                        AuthenticationMethodId = acpAgent?.AuthenticationMethodId,
                        JetBrainsAir = acpAgent?.JetBrainsAir == true,
                        UserProfileDirectory = preferredProfileDirectory,
                        ResumeThreadId = prepareReplacement is not null
                            ? resumeThreadIdOverride
                            : resumeThreadIdOverride ?? session.AppServerControlResumeThreadId ?? attachPoint?.PreferredThreadId,
                        ForkSession = _pendingForkSessions.TryRemove(sessionId, out var isFork) && isFork
                    };
            AppServerControlHostCommandEnvelope AttachCommand(string commandId, AppServerControlAttachRuntimeRequest request) => new()
            {
                CommandId = commandId, SessionId = sessionId, Type = "runtime.attach", AttachRuntime = request
            };
            AppServerControlHostCommandResultEnvelope attachResult;
            bool newThread;
            for (var attempt = 0; ; attempt++)
            {
                var request = CreateAttach();
                if (attempt > 0 && !string.IsNullOrEmpty(state.McpProviderThreadId)) request.ResumeThreadId = state.McpProviderThreadId;
                if (_mcpServerFactory is not null)
                {
                    var prepare = CreateAttach();
                    prepare.ResumeThreadId = request.ResumeThreadId;
                    prepare.McpPrepareOnly = true;
                    var prepared = await SendCommandAsync(state, id => AttachCommand(id, prepare), ct).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(prepared.McpScopeIdentity))
                        throw new InvalidOperationException("TLBX_MCP_HOST_UPDATE_REQUIRED: The host did not prepare a runtime scope.");
                    request.ResumeThreadId ??= prepared.McpProviderThreadId;
                    request.McpServer = _mcpServerFactory.Invoke(sessionId, state.HostPid);
                    if (request.McpServer is not null) request.McpServer.ScopeIdentity = prepared.McpScopeIdentity;
                }
                newThread = !reconnected && attachPoint is null && string.IsNullOrWhiteSpace(request.ResumeThreadId);
                try
                {
                    attachResult = await SendCommandAsync(state, id => AttachCommand(id, request), ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException error) when (attempt == 0 && request.McpServer is not null &&
                    error.Message.StartsWith("TLBX_MCP_SCOPE_CHANGED:", StringComparison.Ordinal))
                {
                    continue; // Identity-only attach; no model turn or application mutation was dispatched.
                }
                if (request.McpServer is null || string.Equals(request.McpServer.ScopeIdentity, attachResult.McpScopeIdentity, StringComparison.Ordinal)) break;
                if (attempt > 0)
                    throw new InvalidOperationException("TLBX_MCP_SCOPE_CHANGED: The canonical runtime changed again during MCP registration.");
            }

            if (attachResult.Status == "accepted")
            {
                state.LastAttachError = null;
                await RefreshCachedHistoryWindowAsync(state, ct).ConfigureAwait(false);
                if (newThread)
                {
                    var prefs = MergePreferences(
                        _settingsService.ReadAppServerControlProviderPreferences(profile),
                        targetPreferencesOverride);
                    await RestorePreferencesAsync(state, profile, prefs, ct).ConfigureAwait(false);
                }
                else if (session.AppServerControlOnly && !reconnected)
                {
                    var resumedPrefs = MergePreferences(preResumePreferences, targetPreferencesOverride);
                    await RestoreResumedSessionSettingsAsync(state, profile, resumedPrefs, ct).ConfigureAwait(false);
                }
            }
            state.ProviderReady = attachResult.Status == "accepted";
            state.Status = state.ProviderReady ? HostRuntimeStatus.Ready : HostRuntimeStatus.Error;
            state.LastError = attachResult.Status == "accepted" ? null : attachResult.Message;
            if (attachResult.Status == "accepted")
            {
                state.TransportKey = attachPoint?.TransportKind ?? "mtagenthost-ipc";
                state.TransportLabel = DescribeTransportLabel(_mode, profile, attachPoint);
                _ownershipRegistry.Upsert(sessionId, state.HostPid, profile, workingDirectory, state.EndpointSessionId);
            }
            return state.ProviderReady;
        }
        catch (Exception ex)
        {
            // Keep cleanup and the failure visible under the same gate as attach.
            // Removing the state after releasing the gate lets a concurrent caller
            // mistake the failed pipe for a ready provider, or retain an orphan state.
            await RecordAttachFailureUnderGateAsync(state, profile, ex.Message).ConfigureAwait(false);
            Log.Warn(() => $"App Server Controller host attach failed for {sessionId}. {ex.Message}");
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            return false;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private static SessionAgentAttachPoint? SelectAttachPoint(string profile, SessionInfoDto session)
    {
        if (session.AgentAttachPoint is null)
        {
            return null;
        }

        return string.Equals(session.AgentAttachPoint.Provider, profile, StringComparison.OrdinalIgnoreCase)
            ? session.AgentAttachPoint
            : null;
    }

    private string? NormalizeRecoverableProfile(string? profile)
    {
        var normalized = string.IsNullOrWhiteSpace(profile)
            ? null
            : profile.Trim().ToLowerInvariant();
        return IsEnabledFor(normalized) ? normalized : null;
    }

    public async Task<bool> TrySendPromptAsync(
        string sessionId,
        SessionPromptRequest request,
        CancellationToken ct = default)
    {
        if (!_states.TryGetValue(sessionId, out var state))
        {
            return false;
        }

        if (!SessionApiEndpoints.TryGetInputBytes(
                new SessionInputRequest
                {
                    Text = request.Text,
                    Base64 = request.Base64,
                    AppendNewline = false
                },
                out var promptBytes,
                out _))
        {
            return false;
        }

        var promptText = Encoding.UTF8.GetString(promptBytes);
        if (string.IsNullOrWhiteSpace(promptText))
        {
            return false;
        }

        await StartTurnAsync(
            sessionId,
            new AppServerControlTurnRequest
            {
                Text = promptText,
                Attachments = []
            },
            ct).ConfigureAwait(false);
        return true;
    }

    public async Task<AppServerControlTurnStartResponse> StartTurnAsync(
        string sessionId,
        AppServerControlTurnRequest request,
        CancellationToken ct = default)
    {
        return (await StartTurnCoreAsync(sessionId, request, null, ct).ConfigureAwait(false))!;
    }

    internal async Task<bool> TryStartAutomationTurnAsync(
        string sessionId, string prompt, Func<bool> stillDue, CancellationToken ct)
    {
        var request = new AppServerControlTurnRequest { Text = prompt, Attachments = [] };
        return await StartTurnCoreAsync(sessionId, request, stillDue, ct).ConfigureAwait(false) is not null;
    }

    private async Task<AppServerControlTurnStartResponse?> StartTurnCoreAsync(
        string sessionId, AppServerControlTurnRequest request, Func<bool>? stillDue, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = await AcquireReadyStateAsync(sessionId, ct).ConfigureAwait(false);
        var marked = false;
        try
        {
            if (stillDue is not null)
            {
                // A manual turn or approval may have arrived after the queue checked the cache.
                // Recheck under the same gate as the composer. Never steer an existing turn.
                if (IsBusy(sessionId)) return null;
                var current = await ReadCurrentTurnAsync(state, sessionId, ct).ConfigureAwait(false);
                if (HasOpenRequest(current) || IsHistoryBusy(current) || !stillDue()) return null;
            }

            MarkPendingTurnStart(state);
            marked = true;
            var effectiveRequest = ApplyPendingHandoffIfEligible(sessionId, request, out var deliveredPendingHandoff);
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "turn.start",
                    StartTurn = effectiveRequest
                },
                ct).ConfigureAwait(false);

            if (deliveredPendingHandoff)
            {
                _pendingHandoffEnvelopes.TryRemove(sessionId, out _);
            }

            state.Status = HostRuntimeStatus.Running;
            var turnStarted = result.TurnStarted
                              ?? throw new InvalidOperationException("App Server Controller host did not return turn-start metadata.");
            return turnStarted;
        }
        catch
        {
            if (marked) ClearPendingTurnStart(state);
            throw;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task<AppServerControlHistoryWindowResponse> ReadCurrentTurnAsync(
        HostRuntimeState state, string sessionId, CancellationToken ct)
    {
        var result = await SendCommandAsync(state, id => new AppServerControlHostCommandEnvelope
        {
            CommandId = id,
            SessionId = sessionId,
            Type = "history.window.get",
            HistoryWindow = new AppServerControlHostHistoryWindowRequest { Count = 1 }
        }, ct).ConfigureAwait(false);
        if (result.HistoryWindow?.CurrentTurn is null)
        {
            throw new InvalidOperationException("Agent Controller host did not return current turn metadata.");
        }
        return result.HistoryWindow;
    }

    public async Task<AppServerControlTurnStartResponse> SendComposerTurnAsync(
        string sessionId,
        AppServerControlTurnRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = await AcquireReadyStateAsync(sessionId, ct).ConfigureAwait(false);
        try
        {
            MarkPendingTurnStart(state);
            // Read authoritative turn metadata under the same dispatch gate.
            // This also covers a second send before the first start patch arrives.
            var current = await ReadCurrentTurnAsync(state, sessionId, ct).ConfigureAwait(false);
            var turn = current.CurrentTurn;
            var running = turn.State?.Trim().ToLowerInvariant() is "running" or "in_progress" or "started" or "submitted";
            if (running && string.IsNullOrWhiteSpace(turn.TurnId))
            {
                throw new InvalidOperationException("Active Agent Controller turn has no steering identity.");
            }

            var deliveredPendingHandoff = false;
            var effectiveStartRequest = running
                ? null
                : ApplyPendingHandoffIfEligible(sessionId, request, out deliveredPendingHandoff);
            var sent = await SendCommandAsync(state, id => new AppServerControlHostCommandEnvelope
            {
                CommandId = id,
                SessionId = sessionId,
                Type = running ? "turn.steer" : "turn.start",
                StartTurn = effectiveStartRequest,
                SteerTurn = running ? new AppServerControlSteerRequest
                {
                    Text = request.Text,
                    Attachments = request.Attachments,
                    ExpectedTurnId = turn.TurnId
                } : null
            }, ct).ConfigureAwait(false);
            if (deliveredPendingHandoff)
            {
                _pendingHandoffEnvelopes.TryRemove(sessionId, out _);
            }
            state.Status = HostRuntimeStatus.Running;
            return sent.TurnStarted ?? new AppServerControlTurnStartResponse
            {
                SessionId = sessionId, Provider = state.Profile ?? string.Empty,
                ThreadId = current.Thread.ThreadId ?? string.Empty,
                TurnId = sent.Accepted?.TurnId ?? turn.TurnId,
                QuickSettings = current.QuickSettings
            };
        }
        catch
        {
            ClearPendingTurnStart(state);
            throw;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> InterruptTurnAsync(
        string sessionId,
        AppServerControlInterruptRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = GetRequiredState(sessionId);

        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "turn.interrupt",
                    InterruptTurn = request
                },
                ct).ConfigureAwait(false);

            ClearPendingTurnStart(state);

            return result.Accepted ?? new AppServerControlCommandAcceptedResponse
            {
                SessionId = sessionId,
                Status = result.Status
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> CancelTargetAsync(
        string sessionId,
        string commandType,
        string targetId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandType);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        var state = GetRequiredState(sessionId);

        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = commandType,
                    CancelTarget = new AppServerControlCancelTargetRequest { TargetId = targetId }
                },
                ct).ConfigureAwait(false);

            return result.Accepted ?? new AppServerControlCommandAcceptedResponse
            {
                SessionId = sessionId,
                Status = result.Status
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> LogoutAsync(
        string sessionId,
        CancellationToken ct = default)
    {
        var state = GetRequiredState(sessionId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "auth.logout"
                },
                ct).ConfigureAwait(false);

            return result.Accepted ?? new AppServerControlCommandAcceptedResponse
            {
                SessionId = sessionId,
                Status = result.Status
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlSessionListResponse> ListAgentSessionsAsync(
        string sessionId,
        AppServerControlSessionListRequest? request = null,
        CancellationToken ct = default)
    {
        var state = GetRequiredState(sessionId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "session.list",
                    ListSessions = request ?? new AppServerControlSessionListRequest()
                },
                ct).ConfigureAwait(false);

            return result.SessionList ?? new AppServerControlSessionListResponse();
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> DeleteAgentSessionAsync(
        string sessionId,
        string providerSessionId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerSessionId);
        var state = GetRequiredState(sessionId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "session.delete",
                    SessionTarget = new AppServerControlSessionTargetRequest { ProviderSessionId = providerSessionId }
                },
                ct).ConfigureAwait(false);

            return result.Accepted ?? new AppServerControlCommandAcceptedResponse
            {
                SessionId = sessionId,
                Status = result.Status
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlSessionForkResponse> ForkAgentSessionAsync(
        string sessionId,
        AppServerControlSessionForkRequest? request = null,
        CancellationToken ct = default)
    {
        var state = GetRequiredState(sessionId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "session.fork",
                    ForkSession = request ?? new AppServerControlSessionForkRequest()
                },
                ct).ConfigureAwait(false);

            return result.ForkedSession ?? throw new InvalidOperationException("Agent runtime did not return forked session metadata.");
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> SetAgentSessionTitleAsync(
        string sessionId,
        AppServerControlSessionTitleRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = GetRequiredState(sessionId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "session.set_title",
                    SessionTitle = request
                },
                ct).ConfigureAwait(false);

            return result.Accepted ?? new AppServerControlCommandAcceptedResponse { SessionId = sessionId, Status = result.Status };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> ArchiveAgentSessionAsync(
        string sessionId,
        string providerSessionId,
        bool unarchive,
        CancellationToken ct = default)
    {
        var state = GetRequiredState(sessionId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = unarchive ? "session.unarchive" : "session.archive",
                    SessionTarget = new AppServerControlSessionTargetRequest { ProviderSessionId = providerSessionId }
                },
                ct).ConfigureAwait(false);

            return result.Accepted ?? new AppServerControlCommandAcceptedResponse { SessionId = sessionId, Status = result.Status };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<JsonElement> ExecuteRawAgentCommandAsync(
        string sessionId,
        string commandType,
        Action<AppServerControlHostCommandEnvelope>? configure = null,
        CancellationToken ct = default)
    {
        var state = GetRequiredState(sessionId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId =>
                {
                    var env = new AppServerControlHostCommandEnvelope
                    {
                        CommandId = commandId,
                        SessionId = sessionId,
                        Type = commandType
                    };
                    configure?.Invoke(env);
                    return env;
                },
                ct).ConfigureAwait(false);

            return result.RawPayload ?? JsonElement.Parse("{}");
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlConfigureResponse> ConfigureAsync(
        string sessionId, AppServerControlConfigureRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = GetRequiredState(sessionId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(state, commandId => new AppServerControlHostCommandEnvelope
            {
                CommandId = commandId, SessionId = sessionId, Type = "runtime.configure", Configure = request
            }, ct).ConfigureAwait(false);
            var configured = result.Configured ?? throw new InvalidOperationException("Runtime did not acknowledge configuration.");
            if (state.Profile is { } provider)
                RememberProviderPreferences(provider, request, configured);
            if (configured.ThreadStatus is "applied" or "acknowledged" &&
                request.Settings.ContainsKey("permissionMode") && !configured.UnconfirmedFields.Contains("permissionMode"))
            {
                _sessionControlState?.SetAppServerControlResumePermission(sessionId, null);
            }
            return configured;
        }
        finally { state.Gate.Release(); }
    }

    private static Dictionary<string, string?> BuildResumeSettingsPreferences(
        AppServerControlQuickSettingsSummary? source,
        IReadOnlyDictionary<string, string?> fallbackPreferences)
    {
        var merged = new Dictionary<string, string?>(fallbackPreferences, StringComparer.Ordinal);
        if (source is null)
        {
            return merged;
        }

        if (!string.IsNullOrWhiteSpace(source.Model))
            merged["model"] = source.Model.Trim();
        if (!string.IsNullOrWhiteSpace(source.Effort))
            merged["effort"] = source.Effort.Trim();
        var normalizedPermission = AppServerControlQuickSettings.NormalizePermissionMode(source.PermissionMode);
        if (!string.IsNullOrWhiteSpace(normalizedPermission))
            merged["permissionMode"] = normalizedPermission;
        var normalizedFast = AppServerControlQuickSettings.NormalizeFastMode(source.FastMode);
        if (!string.IsNullOrWhiteSpace(normalizedFast) && normalizedFast != AppServerControlQuickSettings.FastModeOff)
            merged["fastMode"] = normalizedFast;
        return merged;
    }

    private async Task RestoreResumedSessionSettingsAsync(
        HostRuntimeState state,
        string profile,
        IReadOnlyDictionary<string, string?>? preResumePreferences,
        CancellationToken ct)
    {
        var history = state.CachedHistoryWindow;
        if (history is null || string.IsNullOrWhiteSpace(history.Thread.ThreadId) || history.Thread.ThreadId == state.SessionId)
        {
            return;
        }

        if (preResumePreferences is { Count: > 0 })
        {
            await RestorePreferencesAsync(state, profile, preResumePreferences, ct).ConfigureAwait(false);
            _sessionControlState?.SetAppServerControlResumePermission(state.SessionId, null);
            return;
        }

        var fallback = _settingsService.ReadAppServerControlProviderPreferences(profile);
        var snapshot = _sessionControlState?.GetAppServerControlResumePermission(state.SessionId);
        if (snapshot is not null && snapshot.ThreadId == history.Thread.ThreadId)
        {
            var merged = new Dictionary<string, string?>(fallback, StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(snapshot.Model))
                merged["model"] = snapshot.Model.Trim();
            if (!string.IsNullOrWhiteSpace(snapshot.Effort))
                merged["effort"] = snapshot.Effort.Trim();
            if (!string.IsNullOrWhiteSpace(snapshot.Mode) &&
                AppServerControlQuickSettings.NormalizePermissionMode(snapshot.Mode) == snapshot.Mode)
                merged["permissionMode"] = snapshot.Mode;
            if (!string.IsNullOrWhiteSpace(snapshot.FastMode) &&
                snapshot.FastMode != AppServerControlQuickSettings.FastModeOff)
                merged["fastMode"] = snapshot.FastMode;

            if (merged.Count > 0)
            {
                await RestorePreferencesAsync(state, profile, merged, ct).ConfigureAwait(false);
            }

            if (string.IsNullOrWhiteSpace(snapshot.Mode) ||
                state.CachedHistoryWindow?.QuickSettings.PermissionMode == snapshot.Mode)
            {
                _sessionControlState?.SetAppServerControlResumePermission(state.SessionId, null);
            }
            return;
        }

        if (fallback.Count > 0)
        {
            await RestorePreferencesAsync(state, profile, fallback, ct).ConfigureAwait(false);
        }
    }

    private static Dictionary<string, string?> MergePreferences(
        IReadOnlyDictionary<string, string?>? basePrefs,
        IReadOnlyDictionary<string, string?>? overrides)
    {
        var merged = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (basePrefs is not null)
        {
            foreach (var pair in basePrefs)
            {
                if (!string.IsNullOrWhiteSpace(pair.Value))
                {
                    merged[pair.Key] = pair.Value;
                }
            }
        }

        if (overrides is not null)
        {
            foreach (var pair in overrides)
            {
                if (!string.IsNullOrWhiteSpace(pair.Value))
                {
                    merged[pair.Key] = pair.Value;
                }
            }
        }

        return merged;
    }

    private AppServerControlTurnRequest ApplyPendingHandoffIfEligible(
        string sessionId,
        AppServerControlTurnRequest request,
        out bool applied)
    {
        applied = false;
        if (!_pendingHandoffEnvelopes.TryGetValue(sessionId, out var envelope) ||
            string.IsNullOrWhiteSpace(envelope))
        {
            return request;
        }

        var trimmedText = (request.Text ?? string.Empty).TrimStart();
        // Slash commands (e.g. /compact, /usage, /resume) must open the prompt; defer handoff to the next regular turn.
        if (trimmedText.StartsWith("/", StringComparison.Ordinal))
        {
            return request;
        }

        applied = true;
        var combinedText = string.IsNullOrWhiteSpace(request.Text)
            ? envelope
            : $"{envelope}\n\n{request.Text}";
        return new AppServerControlTurnRequest
        {
            Text = combinedText,
            Model = request.Model,
            Effort = request.Effort,
            PlanMode = request.PlanMode,
            PermissionMode = request.PermissionMode,
            FastMode = request.FastMode,
            ConfigValues = new Dictionary<string, JsonElement>(request.ConfigValues, StringComparer.Ordinal),
            Attachments = [.. request.Attachments],
            TerminalReplay = [.. request.TerminalReplay]
        };
    }

    private async Task RestorePreferencesAsync(HostRuntimeState state, string provider,
        IReadOnlyDictionary<string, string?> preferences, CancellationToken ct)
    {
        var history = state.CachedHistoryWindow;
        if (preferences.Count == 0 || history is null || string.IsNullOrWhiteSpace(history.Thread.ThreadId) || history.Thread.ThreadId == state.SessionId)
            return;

        var current = history.QuickSettings;
        var filtered = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var pair in preferences)
        {
            if (string.IsNullOrWhiteSpace(pair.Value))
                continue;
            var currentValue = pair.Key switch
            {
                "model" => current.Model,
                "effort" => current.Effort,
                "permissionMode" => current.PermissionMode,
                "fastMode" => current.FastMode,
                _ => null
            };
            if (string.Equals(currentValue, pair.Value, StringComparison.Ordinal))
                continue;
            filtered[pair.Key] = JsonSerializer.SerializeToElement(pair.Value, AppServerControlHostJsonContext.Default.String);
        }

        if (filtered.Count == 0)
            return;

        var request = new AppServerControlConfigureRequest
        {
            ExpectedThreadId = history.Thread.ThreadId,
            Settings = filtered
        };
        try
        {
            await SendCommandAsync(state, id => new AppServerControlHostCommandEnvelope
            {
                CommandId = id, SessionId = state.SessionId, Type = "runtime.configure", Configure = request
            }, ct).ConfigureAwait(false);
            await RefreshCachedHistoryWindowAsync(state, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            Log.Warn(() => $"Could not restore Agent Controller preferences for {provider}: {ex.Message}");
        }
    }

    private void RememberProviderPreferences(string provider, AppServerControlConfigureRequest request,
        AppServerControlConfigureResponse response)
    {
        var settings = response.ThreadStatus switch
        {
            "applied" => response.EffectiveSettings,
            "acknowledged" => response.ConfirmedSettings,
            _ => null
        };
        if (settings is null) return;

        var patch = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var field in new[] { "model", "effort", "permissionMode", "fastMode" })
        {
            if (!request.Settings.ContainsKey(field) || response.UnconfirmedFields.Contains(field))
                continue;
            if (settings.TryGetValue(field, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Null)
                patch[field] = value.GetString();
            else if (field == "permissionMode" && provider == CodexMode &&
                     settings.TryGetValue("approvalPolicy", out var approval) &&
                     settings.TryGetValue("sandboxPolicy", out var sandbox) && sandbox.ValueKind == JsonValueKind.Object &&
                     sandbox.TryGetProperty("type", out var type))
            {
                if (approval.GetString() == "never" && type.GetString() == "dangerFullAccess")
                    patch[field] = "auto";
                else if (approval.GetString() == "on-request" && type.GetString() == "workspaceWrite")
                    patch[field] = "manual";
            }
        }
        if (patch.Count > 0)
            _settingsService.SaveAppServerControlProviderPreferences(provider, patch);
    }

    public async Task<AppServerControlCommandAcceptedResponse> SteerTurnAsync(
        string sessionId,
        AppServerControlSteerRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = GetRequiredState(sessionId);

        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "turn.steer",
                    SteerTurn = request
                },
                ct).ConfigureAwait(false);
            return result.Accepted ?? new AppServerControlCommandAcceptedResponse
            {
                SessionId = sessionId,
                Status = result.Status,
                TurnId = request.ExpectedTurnId
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> CompactThreadAsync(
        string sessionId,
        string? instructions = null,
        CancellationToken ct = default)
    {
        var state = GetRequiredState(sessionId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "thread.compact",
                    Compact = string.IsNullOrWhiteSpace(instructions)
                        ? null
                        : new AppServerControlCompactRequest { Instructions = instructions.Trim() }
                },
                ct).ConfigureAwait(false);
            return result.Accepted ?? new AppServerControlCommandAcceptedResponse
            {
                SessionId = sessionId,
                Status = result.Status
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> RewindThreadAsync(
        string sessionId,
        AppServerControlRewindRequest? request = null,
        CancellationToken ct = default)
    {
        var state = GetRequiredState(sessionId);
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "thread.rewind",
                    Rewind = request ?? new AppServerControlRewindRequest()
                },
                ct).ConfigureAwait(false);
            return result.Accepted ?? new AppServerControlCommandAcceptedResponse
            {
                SessionId = sessionId,
                Status = result.Status
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> ResolveRequestAsync(
        string sessionId,
        string requestId,
        AppServerControlRequestDecisionRequest request,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(request);
        var state = GetRequiredState(sessionId);

        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "request.resolve",
                    ResolveRequest = new AppServerControlRequestResolutionCommand
                    {
                        RequestId = requestId,
                        Decision = request.Decision,
                        OptionId = request.OptionId
                    }
                },
                ct).ConfigureAwait(false);

            return result.Accepted ?? new AppServerControlCommandAcceptedResponse
            {
                SessionId = sessionId,
                Status = result.Status,
                RequestId = requestId
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> SetGoalAsync(
        string sessionId,
        AppServerControlGoalSetRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = GetRequiredState(sessionId);

        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = request.Operation == "recover" ? "runtime.recover" : "thread.goal." + request.Operation,
                    SetGoal = request
                },
                ct).ConfigureAwait(false);

            return result.Accepted ?? new AppServerControlCommandAcceptedResponse
            {
                SessionId = sessionId,
                Status = result.Status
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<AppServerControlCommandAcceptedResponse> ResolveUserInputAsync(
        string sessionId,
        string requestId,
        AppServerControlUserInputAnswerRequest request,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(request);
        var state = GetRequiredState(sessionId);

        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var result = await SendCommandAsync(
                state,
                commandId => new AppServerControlHostCommandEnvelope
                {
                    CommandId = commandId,
                    SessionId = sessionId,
                    Type = "user-input.resolve",
                    ResolveUserInput = new AppServerControlUserInputResolutionCommand
                    {
                        RequestId = requestId,
                        Answers = request.Answers
                    }
                },
                ct).ConfigureAwait(false);

            return result.Accepted ?? new AppServerControlCommandAcceptedResponse
            {
                SessionId = sessionId,
                Status = result.Status,
                RequestId = requestId
            };
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task RecordAttachFailureAsync(string sessionId, string profile, string error, CancellationToken ct)
    {
        var state = _states.GetOrAdd(sessionId, static id => new HostRuntimeState(id));
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RecordAttachFailureUnderGateAsync(state, profile, error).ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task RecordAttachFailureUnderGateAsync(HostRuntimeState state, string profile, string error)
    {
        await DisposeOwnedStateAsync(state, terminateHost: true).ConfigureAwait(false);
        state.Profile = profile;
        state.Status = HostRuntimeStatus.Error;
        state.LastAttachError = AppServerControlHistoryTextSanitizer.Sanitize(error);
        state.LastError = state.LastAttachError;
    }

    public bool TryGetRuntimeSummary(string sessionId, out AppServerControlRuntimeSummary summary)
    {
        summary = default!;
        if (!_states.TryGetValue(sessionId, out var state) ||
            (state.LastAttachError is null &&
             (state.Status is HostRuntimeStatus.None or HostRuntimeStatus.Stopped ||
              (state.Status != HostRuntimeStatus.Error && (state.Input is null || state.Output is null)))))
        {
            return false;
        }

        var cachedHistory = state.CachedHistoryWindow;
        summary = new AppServerControlRuntimeSummary
        {
            SessionId = sessionId,
            Profile = state.Profile ?? AiCliProfileService.UnknownProfile,
            TransportKey = state.TransportKey,
            TransportLabel = state.TransportLabel,
            Status = ToStatusValue(state.Status),
            StatusLabel = ToStatusLabel(state.Status),
            LastError = state.LastAttachError ?? state.LastError ?? cachedHistory?.Session.LastError,
            LastEventAt = cachedHistory?.Session.LastEventAt,
            AssistantText = cachedHistory?.Streams.AssistantText,
            UnifiedDiff = cachedHistory?.Streams.UnifiedDiff,
            PendingQuestion = cachedHistory?.Requests.FirstOrDefault(static request => request.Kind == "interview" && request.State == "open")?.Detail,
            Activities = []
        };
        return true;
    }

    public bool HasHistory(string sessionId)
    {
        if (_states.TryGetValue(sessionId, out var state))
        {
            return (state.ProviderReady && state.CachedHistoryWindow?.HistoryCount > 0) || OwnsSession(sessionId);
        }

        return _ownershipRegistry.GetSessions().Any(record => string.Equals(record.SessionId, sessionId, StringComparison.Ordinal)) ||
               AppServerControlHostEndpointDiscovery.FindEndpointPid(_instanceIdentity.InstanceId, sessionId).HasValue;
    }

    public string? GetLastAttachError(string sessionId) =>
        _states.TryGetValue(sessionId, out var state) ? state.LastAttachError ?? state.LastError : null;

    public DateTimeOffset? GetLastActivityAt(string sessionId)
    {
        if (!_states.TryGetValue(sessionId, out var state) || !state.ProviderReady) return null;
        lock (state.HistoryCacheSync) return state.CachedHistoryWindow?.Session.LastActivityAt;
    }

    private static readonly TimeSpan PendingTurnStartTimeout = TimeSpan.FromSeconds(15);

    public bool IsBusy(string sessionId)
    {
        if (!_states.TryGetValue(sessionId, out var state) || !state.ProviderReady) return false;
        lock (state.HistoryCacheSync)
        {
            return IsStateBusyLocked(state, state.CachedHistoryWindow);
        }
    }

    internal bool IsAutomationIdle(string sessionId)
    {
        if (!_states.TryGetValue(sessionId, out var state) || !state.ProviderReady ||
            state.ReaderTask?.IsCompleted == true) return false;
        lock (state.HistoryCacheSync)
        {
            var history = state.CachedHistoryWindow;
            return !HasOpenRequest(history) && !IsStateBusyLocked(state, history);
        }
    }

    private void MarkPendingTurnStart(HostRuntimeState state)
    {
        var notify = false;
        lock (state.HistoryCacheSync)
        {
            var wasBusy = IsStateBusyLocked(state, state.CachedHistoryWindow);
            state.PendingTurnStart = true;
            state.PendingTurnStartAt = DateTimeOffset.UtcNow;
            if (!wasBusy && IsStateBusyLocked(state, state.CachedHistoryWindow))
            {
                notify = true;
            }
        }

        if (notify)
        {
            StateChanged?.Invoke(state.SessionId);
            TextActivity?.Invoke(state.SessionId);
        }

        var startedAt = state.PendingTurnStartAt;
        if (startedAt is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(PendingTurnStartTimeout + TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                    var expired = false;
                    lock (state.HistoryCacheSync)
                    {
                        if (state.PendingTurnStart && state.PendingTurnStartAt == startedAt)
                        {
                            var wasBusy = IsStateBusyLocked(state, state.CachedHistoryWindow);
                            state.PendingTurnStart = false;
                            state.PendingTurnStartAt = null;
                            if (wasBusy != IsStateBusyLocked(state, state.CachedHistoryWindow))
                            {
                                expired = true;
                            }
                        }
                    }
                    if (expired)
                    {
                        StateChanged?.Invoke(state.SessionId);
                    }
                }
                catch
                {
                    // Never fault background timeout cleanup.
                }
            });
        }
    }

    private void ClearPendingTurnStart(HostRuntimeState state)
    {
        var notify = false;
        lock (state.HistoryCacheSync)
        {
            if (!state.PendingTurnStart) return;
            var wasBusy = IsStateBusyLocked(state, state.CachedHistoryWindow);
            state.PendingTurnStart = false;
            state.PendingTurnStartAt = null;
            if (wasBusy != IsStateBusyLocked(state, state.CachedHistoryWindow))
            {
                notify = true;
            }
        }

        if (notify)
        {
            StateChanged?.Invoke(state.SessionId);
        }
    }

    private static bool IsPendingTurnStartActive(HostRuntimeState state, AppServerControlHistoryWindowResponse? history)
    {
        if (!state.PendingTurnStart) return false;
        if (HasOpenRequest(history)) return false;
        if (state.PendingTurnStartAt is { } startedAt &&
            DateTimeOffset.UtcNow - startedAt > PendingTurnStartTimeout)
        {
            state.PendingTurnStart = false;
            state.PendingTurnStartAt = null;
            return false;
        }

        return true;
    }

    private static bool IsStateBusyLocked(HostRuntimeState state, AppServerControlHistoryWindowResponse? history)
    {
        return IsHistoryBusy(history) || IsPendingTurnStartActive(state, history);
    }

    private static void ReconcilePendingTurnStartLocked(
        HostRuntimeState state,
        AppServerControlHistoryWindowResponse? previousHistory,
        AppServerControlHistoryWindowResponse? updatedHistory)
    {
        if (!state.PendingTurnStart || updatedHistory is null) return;
        if (IsHistoryBusy(updatedHistory) ||
            HasOpenRequest(updatedHistory) ||
            updatedHistory.Session.State is "error" or "failed" ||
            !string.IsNullOrWhiteSpace(updatedHistory.Session.LastError) ||
            (!string.IsNullOrWhiteSpace(updatedHistory.CurrentTurn.TurnId) &&
             !string.Equals(updatedHistory.CurrentTurn.TurnId, previousHistory?.CurrentTurn.TurnId, StringComparison.Ordinal)))
        {
            state.PendingTurnStart = false;
            state.PendingTurnStartAt = null;
        }
    }

    private static bool IsHistoryBusy(AppServerControlHistoryWindowResponse? history)
    {
        if (history is null) return false;
        if (HasOpenRequest(history)) return false;
        var turnState = history.CurrentTurn.State?.Trim().ToLowerInvariant();
        if (turnState is "running" or "in_progress" or "started" or "submitted")
        {
            return true;
        }

        var sessionState = history.Session.State?.Trim().ToLowerInvariant();
        return sessionState is "running" or "starting" or "connecting";
    }

    private static bool HasOpenRequest(AppServerControlHistoryWindowResponse? history)
    {
        return history?.Requests.Any(static request =>
            string.Equals(request.State, "open", StringComparison.OrdinalIgnoreCase)) == true;
    }

    private static TerminalNotificationMessage BuildIdleNotification(
        string sessionId,
        AppServerControlHistoryWindowResponse history)
    {
        var agentName = string.IsNullOrWhiteSpace(history.Session.AgentName)
            ? "Agent"
            : history.Session.AgentName.Trim();
        var body = !string.IsNullOrWhiteSpace(history.Session.LastError)
            ? history.Session.LastError.Trim()
            : string.Equals(history.CurrentTurn.State, "failed", StringComparison.OrdinalIgnoreCase)
                ? "Turn failed"
                : "Ready for next prompt";
        return new TerminalNotificationMessage
        {
            SessionId = sessionId,
            Protocol = "cli",
            Title = agentName,
            Body = body
        };
    }

    private static TerminalNotificationMessage BuildApprovalNotification(
        string sessionId,
        AppServerControlHistoryWindowResponse history,
        string? requestKindLabel)
    {
        var agentName = string.IsNullOrWhiteSpace(history.Session.AgentName)
            ? "Agent"
            : history.Session.AgentName.Trim();
        var body = !string.IsNullOrWhiteSpace(requestKindLabel)
            ? requestKindLabel.Trim()
            : "Approval required";
        return new TerminalNotificationMessage
        {
            SessionId = sessionId,
            Protocol = "cli",
            Title = agentName,
            Body = body
        };
    }

    internal AppServerControlResumePermission? GetProviderResumeStateForUpdate(string sessionId)
    {
        if (_states.TryGetValue(sessionId, out var state) && state.ProviderReady &&
            state.CachedHistoryWindow is { } history &&
            history.Session.SupportsSessionResume != false &&
            !string.IsNullOrWhiteSpace(history.Thread.ThreadId) && history.Thread.ThreadId != sessionId)
        {
            return new AppServerControlResumePermission(
                history.Thread.ThreadId,
                history.QuickSettings.PermissionMode,
                history.QuickSettings.Model,
                history.QuickSettings.Effort,
                history.QuickSettings.FastMode);
        }

        return _sessionControlState?.GetAppServerControlResumePermission(sessionId);
    }

    public bool TryGetCachedHistoryWindow(string sessionId, out AppServerControlHistoryWindowResponse historyWindow)
    {
        historyWindow = default!;
        if (!_states.TryGetValue(sessionId, out var state)
            || !state.ProviderReady
            || (state.ReaderTask is not null && state.ReaderTask.IsCompleted))
        {
            return false;
        }

        var cached = state.CachedHistoryWindow;
        if (cached is null) return false;
        historyWindow = CloneHistoryWindow(cached);
        return true;
    }

    public async Task<AppServerControlHistoryWindowResponse?> GetHistoryWindowAsync(
        string sessionId,
        int? startIndex = null,
        int? count = null,
        int? viewportWidth = null,
        bool updateCache = true,
        CancellationToken ct = default)
    {
        var state = GetRequiredState(sessionId);
        long generation;
        lock (state.HistoryCacheSync) generation = state.ConversationGeneration;

        _handoffHistoryPrefixes.TryGetValue(sessionId, out var prefix);
        var hasPrefix = prefix is { Count: > 0 };

        int? hostStartIndex = startIndex;
        int? hostCount = count;
        if (hasPrefix && startIndex is { } requestedStart)
        {
            var effectiveCount = Math.Max(1, count ?? 80);
            var requestedEnd = requestedStart + effectiveCount;
            if (requestedEnd <= prefix!.Count)
            {
                hostStartIndex = 0;
                hostCount = 1;
            }
            else if (requestedStart < prefix.Count)
            {
                hostStartIndex = 0;
                hostCount = requestedEnd - prefix.Count;
            }
            else
            {
                hostStartIndex = requestedStart - prefix.Count;
                hostCount = effectiveCount;
            }
        }

        var result = await ReadHostStateAsync(sessionId, "history.window.binary.get", new()
        {
            StartIndex = hostStartIndex, Count = hostCount, ViewportWidth = viewportWidth
        }, ct).ConfigureAwait(false);

        var window = result.HistoryWindow;
        if (hasPrefix && window is not null)
        {
            window = MergeHandoffPrefixIntoWindow(prefix!, window, startIndex, count);
        }

        if (updateCache && window is not null)
        {
            RegisterHistoryPaths(_pathAllowlist, sessionId, window.History);
            UpdateCachedHistoryWindow(state, window, generation);
        }
        // The response is owned by this read; only the runtime cache needs a copy.
        return window;
    }

    internal static AppServerControlHistoryWindowResponse MergeHandoffPrefixIntoWindow(
        IReadOnlyList<AppServerControlHistoryItem> prefix,
        AppServerControlHistoryWindowResponse hostWindow,
        int? startIndex,
        int? count)
    {
        if (prefix.Count == 0)
        {
            return hostWindow;
        }

        var prefixCount = prefix.Count;
        var hostTotal = Math.Max(0, hostWindow.HistoryCount);
        var total = prefixCount + hostTotal;
        var effectiveCount = Math.Max(1, count ?? Math.Max(80, hostWindow.History.Count));

        int requestedStart;
        int requestedEnd;
        if (startIndex is null)
        {
            requestedEnd = total;
            requestedStart = Math.Max(0, total - effectiveCount);
        }
        else
        {
            requestedStart = Math.Clamp(startIndex.Value, 0, total);
            requestedEnd = Math.Min(total, requestedStart + effectiveCount);
        }

        var combined = new List<AppServerControlHistoryItem>(Math.Max(0, requestedEnd - requestedStart));

        var prefixStart = Math.Min(requestedStart, prefixCount);
        var prefixEnd = Math.Min(requestedEnd, prefixCount);
        for (var i = prefixStart; i < prefixEnd; i++)
        {
            combined.Add(CloneHistoryEntry(prefix[i]));
        }

        if (requestedEnd > prefixCount && hostWindow.History.Count > 0)
        {
            var desiredHostStart = Math.Max(0, requestedStart - prefixCount);
            var desiredHostEnd = Math.Max(0, requestedEnd - prefixCount);
            for (var i = 0; i < hostWindow.History.Count; i++)
            {
                var hostIndex = hostWindow.HistoryWindowStart + i;
                if (hostIndex < desiredHostStart || hostIndex >= desiredHostEnd)
                {
                    continue;
                }

                var clonedHostItem = CloneHistoryEntry(hostWindow.History[i]);
                clonedHostItem.Order += prefixCount;
                combined.Add(clonedHostItem);
            }
        }

        var actualStart = combined.Count > 0 ? requestedStart : Math.Clamp(requestedStart, 0, total);
        var actualEnd = actualStart + combined.Count;

        return new AppServerControlHistoryWindowResponse
        {
            SessionId = hostWindow.SessionId,
            Provider = hostWindow.Provider,
            GeneratedAt = hostWindow.GeneratedAt,
            LatestSequence = hostWindow.LatestSequence,
            HistoryCount = total,
            HistoryWindowStart = actualStart,
            HistoryWindowEnd = actualEnd,
            HasOlderHistory = actualStart > 0,
            HasNewerHistory = actualEnd < total,
            Session = hostWindow.Session,
            Thread = hostWindow.Thread,
            CurrentTurn = hostWindow.CurrentTurn,
            QuickSettings = hostWindow.QuickSettings,
            Streams = hostWindow.Streams,
            History = combined,
            Items = hostWindow.Items,
            Requests = hostWindow.Requests,
            Notices = hostWindow.Notices
        };
    }

    internal static AppServerControlHistoryPatch OffsetPatchForHandoffPrefix(
        AppServerControlHistoryPatch patch,
        int prefixCount)
    {
        if (prefixCount <= 0)
        {
            return patch;
        }

        var cloned = CloneHistoryPatch(patch);
        cloned.HistoryCount = Math.Max(0, cloned.HistoryCount) + prefixCount;
        foreach (var entry in cloned.HistoryUpserts)
        {
            entry.Order += prefixCount;
        }
        return cloned;
    }

    public async Task<AppServerControlUsageSummary> ReadUsageAsync(string sessionId, CancellationToken ct = default)
    {
        try
        {
            var result = await ReadHostStateAsync(sessionId, "usage.read", null, ct).ConfigureAwait(false);
            if (result.Usage is not null)
            {
                EmitUsageFromRead(sessionId, result.Usage);
                return result.Usage;
            }
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("Unsupported ACP command", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("Update mtagenthost", StringComparison.OrdinalIgnoreCase))
        {
            // ACP providers such as Antigravity do not expose an account-quota RPC over ACP;
            // fall through to provider CLI / cached session usage cleanly instead of HTTP 409.
        }

        var state = GetRequiredState(sessionId);
        AppServerControlUsageSummary cached;
        string? profile;
        string? provider;
        string? agentName;
        string? threadId;
        string? currentModel;
        lock (state.HistoryCacheSync)
        {
            cached = state.CachedHistoryWindow?.Session.Usage?.Clone() ?? new AppServerControlUsageSummary();
            profile = state.Profile;
            provider = state.CachedHistoryWindow?.Provider;
            agentName = state.CachedHistoryWindow?.Session.AgentName;
            threadId = state.CachedHistoryWindow?.Thread.ThreadId;
            currentModel = state.CachedHistoryWindow?.QuickSettings.Model
                ?? state.CachedHistoryWindow?.CurrentTurn?.Model;
        }

        if (AntigravityUsageReader.IsAntigravitySession(profile, provider, agentName))
        {
            var settings = _settingsService.Load();
            if (await AntigravityUsageReader.TryReadIntoAsync(cached, settings, state.WorkingDirectory, ct).ConfigureAwait(false))
            {
                lock (state.HistoryCacheSync)
                {
                    if (state.CachedHistoryWindow?.Session is { } cachedSession)
                    {
                        cachedSession.Usage = cached.Clone();
                    }
                }
                EmitUsageFromRead(sessionId, cached);
                return cached;
            }
        }

        if (GrokUsageReader.IsGrokSession(profile, provider, agentName))
        {
            var settings = _settingsService.Load();
            if (await GrokUsageReader.TryReadIntoAsync(cached, settings, state.WorkingDirectory, threadId, currentModel, ct).ConfigureAwait(false))
            {
                lock (state.HistoryCacheSync)
                {
                    if (state.CachedHistoryWindow?.Session is { } cachedSession)
                    {
                        cachedSession.Usage = cached.Clone();
                    }
                }
                EmitUsageFromRead(sessionId, cached);
                return cached;
            }
        }

        cached.LimitsStatus ??= "unavailable";
        cached.LimitsCheckedAt ??= DateTimeOffset.UtcNow;
        return cached;
    }

    private void EmitUsageFromRead(string sessionId, AppServerControlUsageSummary usage)
    {
        if (!_states.TryGetValue(sessionId, out var state)) return;
        string? profile;
        string? threadId;
        string? model;
        string? cwd;
        lock (state.HistoryCacheSync)
        {
            profile = state.Profile ?? state.CachedHistoryWindow?.Provider;
            threadId = state.CachedHistoryWindow?.Thread?.ThreadId;
            model = state.CachedHistoryWindow?.QuickSettings?.Model ?? state.CachedHistoryWindow?.CurrentTurn?.Model;
            cwd = state.WorkingDirectory;
        }
        if (!string.IsNullOrWhiteSpace(profile))
        {
            UsageObserved?.Invoke(sessionId, profile, threadId, model, cwd, usage.Clone(), GetUsageCounterScope(state));
        }
    }

    // Claude counts tokens per provider process, other providers per conversation.
    private static string? GetUsageCounterScope(HostRuntimeState state) =>
        string.Equals(state.Profile, "claude", StringComparison.OrdinalIgnoreCase) && state.HostPid > 0
            ? $"{state.SessionId}:{state.HostPid.ToString(CultureInfo.InvariantCulture)}"
            : null;

    private async Task<AppServerControlHostCommandResultEnvelope> ReadHostStateAsync(
        string sessionId, string type, AppServerControlHostHistoryWindowRequest? historyWindow, CancellationToken ct)
    {
        var state = GetRequiredState(sessionId);
        var hostPid = state.HostPid;
        if (hostPid <= 0)
            throw new InvalidOperationException("Agent Controller host is not connected.");
        var endpoint = AppServerControlHostEndpoint.GetSessionEndpoint(_instanceIdentity.InstanceId, state.EffectiveEndpointSessionId, hostPid);
        using var connection = await HostTransportConnection.ConnectAsync(endpoint, 1000, ct).ConfigureAwait(false);
        var hello = JsonSerializer.Deserialize(await ReadLineWithTimeoutAsync(connection.Reader, ct).ConfigureAwait(false),
            AppServerControlHostJsonContext.Default.AppServerControlHostHello)
            ?? throw new InvalidOperationException("Agent Controller host hello was empty.");
        ValidateHello(hello);
        if (!hello.Capabilities.Contains(type == "usage.read" ? "usage.read" : "history.window.binary.read", StringComparer.Ordinal))
            throw new InvalidOperationException("Update mtagenthost to enable this independent session read.");
        var command = new AppServerControlHostCommandEnvelope
        {
            CommandId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture),
            SessionId = sessionId,
            Type = type,
            AttachRuntime = new AppServerControlAttachRuntimeRequest
            {
                InstanceId = _instanceIdentity.InstanceId,
                OwnerToken = _instanceIdentity.OwnerToken
            },
            HistoryWindow = historyWindow
        };
        var payload = JsonSerializer.Serialize(command, AppServerControlHostJsonContext.Default.AppServerControlHostCommandEnvelope);
        await connection.Writer.WriteLineAsync(payload.AsMemory(), ct).ConfigureAwait(false);
        await connection.Writer.FlushAsync(ct).ConfigureAwait(false);
        AppServerControlHostCommandResultEnvelope result;
        if (type == "history.window.binary.get")
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var header = new byte[4];
            await connection.Writer.BaseStream.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
            var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 4 or > 64 * 1024 * 1024) throw new InvalidDataException("Invalid native history frame length.");
            var bytes = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
            try
            {
                await connection.Writer.BaseStream.ReadExactlyAsync(bytes.AsMemory(0, length), timeout.Token).ConfigureAwait(false);
                result = NativeHistoryCodec.Decode(bytes.AsSpan(0, length), AppServerControlHostJsonContext.Default.AppServerControlHostCommandResultEnvelope);
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(bytes, clearArray: true); }
        }
        else result = JsonSerializer.Deserialize(await ReadLineWithTimeoutAsync(connection.Reader, ct).ConfigureAwait(false),
            AppServerControlHostJsonContext.Default.AppServerControlHostCommandResultEnvelope)
            ?? throw new InvalidOperationException("Agent Controller read response was empty.");
        if (result.CommandId != command.CommandId || result.SessionId != sessionId || result.Status != "accepted")
            throw new InvalidOperationException(result.Message ?? "Agent Controller read was rejected.");
        return result;
    }

    public AppServerControlHistoryPatchSubscription SubscribeHistoryPatches(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var state = GetRequiredState(sessionId);
        var channel = Channel.CreateUnbounded<AppServerControlHistoryPatch>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });
        var subscriber = new AppServerControlHistoryPatchSubscriber(channel.Writer);

        lock (state.HistorySubscribersSync)
        {
            state.HistoryPatchSubscribers.Add(subscriber);
        }

        var subscriptionState = new SubscriptionState(
            () =>
            {
                lock (state.HistorySubscribersSync)
                {
                    state.HistoryPatchSubscribers.Remove(subscriber);
                }

                channel.Writer.TryComplete();
            });
        var subscription = new AppServerControlHistoryPatchSubscription(channel.Reader, subscriptionState);

        if (cancellationToken.CanBeCanceled)
        {
            cancellationToken.Register(
                static stateObject =>
                {
                    if (stateObject is SubscriptionState stateToClose)
                    {
                        stateToClose.Close();
                    }
                },
                subscriptionState);
        }

        return subscription;
    }

    public void Forget(string sessionId)
    {
        if (_states.TryRemove(sessionId, out var state))
        {
            _ = DisposeOwnedStateAsync(state, terminateHost: true);
        }

        _ownershipRegistry.Remove(sessionId);
    }

    public async Task DetachAsync(string sessionId, CancellationToken ct = default)
    {
        if (!_states.TryRemove(sessionId, out var state))
        {
            return;
        }

        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisposeOwnedStateAsync(state, terminateHost: true).ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<int> TerminateAllOwnedHostsAsync(CancellationToken ct = default)
    {
        var terminated = 0;
        var sessionIds = _states.Keys
            .Concat(_ownershipRegistry.GetSessions().Select(static record => record.SessionId))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var sessionId in sessionIds)
        {
            ct.ThrowIfCancellationRequested();
            if (_states.TryRemove(sessionId, out var state))
            {
                await state.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await DisposeOwnedStateAsync(state, terminateHost: true).ConfigureAwait(false);
                    terminated++;
                }
                finally
                {
                    state.Gate.Release();
                }

                continue;
            }

            var record = _ownershipRegistry.GetSessions()
                .FirstOrDefault(candidate => string.Equals(candidate.SessionId, sessionId, StringComparison.Ordinal));
            if (record is null)
            {
                continue;
            }

            await TerminateOwnedHostAsync(sessionId, record.HostPid).ConfigureAwait(false);
            terminated++;
        }

        return terminated;
    }

    /// <summary>Ends agent hosts of this instance whose session no longer exists.</summary>
    public async Task<int> TerminateOrphanedHostsAsync(IReadOnlySet<string> sessionIds, CancellationToken ct = default)
    {
        // Endpoints are listed before the registry: a host launched meanwhile is recorded by the time its endpoint exists.
        var endpoints = AppServerControlHostEndpointDiscovery.GetExistingEndpoints(_instanceIdentity.InstanceId);
        var records = _ownershipRegistry.GetSessions();
        var terminalHosts = SessionEndpointDiscovery.GetExistingEndpoints(_instanceIdentity.InstanceId)
            .Select(static endpoint => endpoint.sessionId)
            .ToHashSet(StringComparer.Ordinal);
        bool IsLive(string sessionId) =>
            sessionIds.Contains(sessionId) || terminalHosts.Contains(sessionId) || _states.ContainsKey(sessionId);

        var terminated = 0;
        foreach (var (endpointSessionId, hostPid) in endpoints)
        {
            ct.ThrowIfCancellationRequested();
            if (IsLive(endpointSessionId) ||
                records.Any(record => record.HostPid == hostPid && IsLive(record.SessionId)))
            {
                continue;
            }

            if (IsAgentHostProcess(hostPid))
            {
                await TerminateHostProcessAsync(null, hostPid).ConfigureAwait(false);
                terminated++;
            }

            AppServerControlHostEndpointDiscovery.CleanupEndpoint(_instanceIdentity.InstanceId, endpointSessionId, hostPid);
        }

        foreach (var record in records.Where(record => !IsLive(record.SessionId)))
        {
            _ownershipRegistry.Remove(record.SessionId);
        }

        return terminated;
    }

    // A stale Unix socket can name a process id that now belongs to another program.
    private static bool IsAgentHostProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.ProcessName is "tlbx-agent" or "mtagenthost";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var state in _states.Values)
        {
            await DisposeOwnedStateAsync(state, terminateHost: !_preserveHostsOnDispose).ConfigureAwait(false);
        }

        _states.Clear();
    }

    internal static void RegisterHistoryPaths(
        SessionPathAllowlistService? allowlist,
        string sessionId,
        IEnumerable<AppServerControlHistoryItem> history)
    {
        if (allowlist is null) return;

        // Canonical host history is trusted IPC. Register its resolved artifacts
        // before publishing them, just as terminal output registers detected paths.
        // Use the owning IPC session, never a session ID supplied in the payload.
        foreach (var entry in history)
        {
            foreach (var reference in entry.FileMentions)
                if (reference.Exists && !string.IsNullOrWhiteSpace(reference.ResolvedPath))
                    allowlist.RegisterPath(sessionId, reference.ResolvedPath);
            foreach (var preview in entry.ImagePreviews)
                if (!string.IsNullOrWhiteSpace(preview.ResolvedPath))
                    allowlist.RegisterPath(sessionId, preview.ResolvedPath);
            foreach (var attachment in entry.Attachments)
                if (Path.IsPathFullyQualified(attachment.Path))
                    allowlist.RegisterPath(sessionId, attachment.Path);
        }
    }

    private async Task ReadLoopAsync(HostRuntimeState state)
    {
        try
        {
            while (state.Output is not null)
            {
                var line = await state.Output.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                if (root.TryGetProperty("patch", out _))
                {
                    var patchEnvelope = JsonSerializer.Deserialize(line, AppServerControlHostJsonContext.Default.AppServerControlHostHistoryPatchEnvelope);
                    if (patchEnvelope is null)
                    {
                        continue;
                    }

                    state.McpScopeIdentity = patchEnvelope.McpScopeIdentity;
                    RegisterHistoryPaths(_pathAllowlist, state.SessionId, patchEnvelope.Patch.HistoryUpserts);
                    ApplyHistoryPatchToState(state, patchEnvelope.Patch);
                    continue;
                }

                if (root.TryGetProperty("commandId", out var commandIdProperty))
                {
                    var commandId = commandIdProperty.GetString();
                    var result = JsonSerializer.Deserialize(line, AppServerControlHostJsonContext.Default.AppServerControlHostCommandResultEnvelope);
                    if (result is null || string.IsNullOrWhiteSpace(commandId))
                    {
                        continue;
                    }

                    state.McpScopeIdentity = result.McpScopeIdentity;
                    if (result.HistoryWindow is not null)
                        RegisterHistoryPaths(_pathAllowlist, state.SessionId, result.HistoryWindow.History);
                    if (!string.IsNullOrEmpty(result.McpProviderThreadId)) state.McpProviderThreadId = result.McpProviderThreadId;
                    if (state.PendingCommands.TryRemove(commandId, out var pending))
                    {
                        pending.TrySetResult(result);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            state.LastError = ex.Message;
            state.Status = HostRuntimeStatus.Error;
            Log.Warn(() => $"SessionAppServerControlHostRuntimeService read loop failed for {state.SessionId}: {ex.Message}");
        }
        finally
        {
            state.ProviderReady = false;
            lock (state.HistoryCacheSync)
            {
                state.PendingTurnStart = false;
                state.PendingTurnStartAt = null;
            }
            CompleteHistorySubscribers(state);
            StateChanged?.Invoke(state.SessionId);
        }
    }

    private async Task ReadErrorLoopAsync(HostRuntimeState state)
    {
        try
        {
            while (state.Error is not null)
            {
                var line = await state.Error.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    var sanitized = AppServerControlHistoryTextSanitizer.Sanitize(line);
                    if (string.IsNullOrWhiteSpace(sanitized))
                    {
                        continue;
                    }

                    state.LastError = sanitized;
                    Log.Info(() => $"mtagenthost[{state.SessionId}] {sanitized}");
                }
            }
        }
        catch (Exception ex)
        {
            state.LastError = ex.Message;
            Log.Warn(() => $"SessionAppServerControlHostRuntimeService stderr loop failed for {state.SessionId}: {ex.Message}");
        }
    }

    private async Task<AppServerControlHostCommandResultEnvelope> SendCommandAsync(
        HostRuntimeState state,
        Func<string, AppServerControlHostCommandEnvelope> createCommand,
        CancellationToken ct)
    {
        var commandId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        var pending = new TaskCompletionSource<AppServerControlHostCommandResultEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!state.PendingCommands.TryAdd(commandId, pending))
        {
            throw new InvalidOperationException("Failed to track App Server Controller host command.");
        }

        try
        {
            var command = createCommand(commandId);
            var payload = JsonSerializer.Serialize(command, AppServerControlHostJsonContext.Default.AppServerControlHostCommandEnvelope);
            await state.Input!.WriteLineAsync(payload.AsMemory(), ct).ConfigureAwait(false);
            await state.Input.FlushAsync(ct).ConfigureAwait(false);

            // Attach and settings may require multiple provider round trips. In particular,
            // an ACP cancel must settle before steering can submit its replacement prompt.
            var timeout = command.Type switch
            {
                "runtime.attach" => TimeSpan.FromSeconds(120),
                "runtime.configure" or "runtime.recover" => TimeSpan.FromSeconds(60),
                "turn.start" => TimeSpan.FromSeconds(60),
                "turn.steer" => TimeSpan.FromSeconds(90),
                "turn.interrupt" => TimeSpan.FromSeconds(20),
                _ => CommandTimeout
            };
            var result = await pending.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            if (!string.Equals(result.Status, "accepted", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(result.Message ?? $"App Server Controller host rejected command '{command.Type}'.");
            }

            return result;
        }
        finally
        {
            state.PendingCommands.TryRemove(commandId, out _);
        }
    }

    private static async Task<string> ReadLineWithTimeoutAsync(StreamReader reader, CancellationToken ct)
    {
        var line = await reader.ReadLineAsync(ct).AsTask().WaitAsync(CommandTimeout, ct).ConfigureAwait(false);
        return line ?? throw new EndOfStreamException("mtagenthost closed stdout before sending hello.");
    }

    private async Task<bool> TryConnectExistingHostAsync(
        HostRuntimeState state,
        string profile,
        string workingDirectory,
        CancellationToken ct)
    {
        var recorded = _ownershipRegistry.GetSessions()
            .FirstOrDefault(record => string.Equals(record.SessionId, state.SessionId, StringComparison.Ordinal));
        if (recorded is not null)
        {
            state.EndpointSessionId = recorded.EndpointSessionId;
            if (await TryConnectToHostAsync(state, recorded.HostPid, ct).ConfigureAwait(false))
            {
                state.Profile = string.IsNullOrWhiteSpace(recorded.Profile) ? profile : recorded.Profile;
                state.WorkingDirectory = string.IsNullOrWhiteSpace(recorded.WorkingDirectory) ? workingDirectory : recorded.WorkingDirectory;
                return true;
            }

            _ownershipRegistry.Remove(state.SessionId);
            AppServerControlHostEndpointDiscovery.CleanupEndpoint(_instanceIdentity.InstanceId, state.EffectiveEndpointSessionId, recorded.HostPid);
            state.EndpointSessionId = null;
        }

        var discoveredPid = AppServerControlHostEndpointDiscovery.FindEndpointPid(_instanceIdentity.InstanceId, state.SessionId);
        if (discoveredPid is int hostPid && await TryConnectToHostAsync(state, hostPid, ct).ConfigureAwait(false))
        {
            state.Profile = profile;
            state.WorkingDirectory = workingDirectory;
            return true;
        }

        return false;
    }

    private static readonly int[] SpawnHostConnectRetryDelaysMs = [10, 15, 20, 25, 40, 60, 100, 150, 250, 400];

    [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created", Justification = "The connected host transport is transferred into HostRuntimeState on success and disposed explicitly on failure paths.")]
    private async Task<bool> ConnectToSpawnedHostAsync(HostRuntimeState state, CancellationToken ct)
    {
        if (state.Process is null)
        {
            return false;
        }

        var launchedPid = state.Process.Id;
        for (var attempt = 0; attempt < SpawnHostConnectRetryDelaysMs.Length; attempt++)
        {
            if (state.Process.HasExited)
            {
                return false;
            }

            var connectTimeoutMs = attempt < 4 ? 40 : 125;
            if (await TryConnectToHostAsync(state, launchedPid, ct, connectTimeoutMs: connectTimeoutMs).ConfigureAwait(false))
            {
                return true;
            }

            var discoveredPid = AppServerControlHostEndpointDiscovery.FindEndpointPid(_instanceIdentity.InstanceId, state.SessionId);
            if (discoveredPid is int hostPid &&
                hostPid != launchedPid &&
                await TryConnectToHostAsync(state, hostPid, ct, connectTimeoutMs: connectTimeoutMs).ConfigureAwait(false))
            {
                return true;
            }

            await Task.Delay(SpawnHostConnectRetryDelaysMs[attempt], ct).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<bool> TryConnectToHostAsync(
        HostRuntimeState state,
        int hostPid,
        CancellationToken ct,
        int connectTimeoutMs = 1000)
    {
        await DisposeStreamsAsync(state).ConfigureAwait(false);

        var endpoint = AppServerControlHostEndpoint.GetSessionEndpoint(_instanceIdentity.InstanceId, state.EffectiveEndpointSessionId, hostPid);
        HostTransportConnection? connection = null;
        var attached = false;
        try
        {
#pragma warning disable IDISP001
            connection = await HostTransportConnection.ConnectAsync(endpoint, connectTimeoutMs, ct).ConfigureAwait(false);
#pragma warning restore IDISP001
            var helloLine = await ReadLineWithTimeoutAsync(connection.Reader, ct).ConfigureAwait(false);
            var hello = JsonSerializer.Deserialize(helloLine, AppServerControlHostJsonContext.Default.AppServerControlHostHello)
                        ?? throw new InvalidOperationException("App Server Controller host hello payload was empty.");
            ValidateHello(hello);
            if (_mcpServerFactory is not null && !hello.Capabilities.Contains("mcp.scope.prepare", StringComparer.Ordinal))
                throw new InvalidOperationException("TLBX_MCP_HOST_UPDATE_REQUIRED: The host does not support preparing MCP runtime scopes.");
            state.McpScopeIdentity = hello.McpScopeIdentity;

            state.AttachOwnedConnection(connection);
            attached = true;
            state.HostPid = hostPid;
            state.TransportKey = "mtagenthost-ipc";
            state.TransportLabel = "mtagenthost owned IPC";
            state.Status = HostRuntimeStatus.Starting;
            state.ReaderTask = Task.Run(() => ReadLoopAsync(state), CancellationToken.None);
            if (state.Error is not null)
            {
                state.ErrorTask = Task.Run(() => ReadErrorLoopAsync(state), CancellationToken.None);
            }

            return true;
        }
        catch
        {
            if (attached)
            {
                await DisposeStreamsAsync(state).ConfigureAwait(false);
            }
            else
            {
                connection?.Dispose();
            }

            return false;
        }
    }

    private static void ValidateHello(AppServerControlHostHello hello)
    {
        ArgumentNullException.ThrowIfNull(hello);
        EnsureProtocolVersion(hello.ProtocolVersion);
    }

    private async Task RefreshCachedHistoryWindowAsync(HostRuntimeState state, CancellationToken ct)
    {
        var result = await SendCommandAsync(
            state,
            commandId => new AppServerControlHostCommandEnvelope
            {
                CommandId = commandId,
                SessionId = state.SessionId,
                Type = "history.window.get",
                HistoryWindow = new AppServerControlHostHistoryWindowRequest()
            },
            ct).ConfigureAwait(false);

        if (result.HistoryWindow is not null)
        {
            UpdateCachedHistoryWindow(state, result.HistoryWindow);
            if (!string.IsNullOrWhiteSpace(state.Profile))
            {
                HistoryWindowCached?.Invoke(state.SessionId, state.Profile, state.WorkingDirectory ?? string.Empty, result.HistoryWindow);
            }
            return;
        }

        if (state.CachedHistoryWindow is null)
        {
            var placeholder = BuildPlaceholderHistoryWindow(state);
            state.CachedHistoryWindow = placeholder;
        }

        RefreshRuntimeStatusFromHistory(state);
    }

    private void ApplyHistoryPatchToState(HostRuntimeState state, AppServerControlHistoryPatch patch)
    {
        if (_handoffHistoryPrefixes.TryGetValue(state.SessionId, out var prefix) && prefix.Count > 0)
        {
            patch = OffsetPatchForHandoffPrefix(patch, prefix.Count);
        }

        var notifyActivity = false;
        var notifyStateChanged = false;
        TerminalNotificationMessage? notificationToSend = null;
        lock (state.HistoryCacheSync)
        {
            if (state.CachedHistoryWindow is not null &&
                patch.LatestSequence < state.CachedHistoryWindow.LatestSequence)
            {
                return;
            }

            var previousHistory = state.CachedHistoryWindow;
            var wasHistoryBusy = IsHistoryBusy(previousHistory);
            var wasBusy = IsStateBusyLocked(state, previousHistory);
            var hadOpenRequest = HasOpenRequest(previousHistory);
            var previousOpenRequestIds = previousHistory?.Requests
                .Where(static request => string.Equals(request.State, "open", StringComparison.OrdinalIgnoreCase))
                .Select(static request => request.RequestId)
                .ToHashSet(StringComparer.Ordinal);

            var previousActivity = previousHistory?.Session.LastActivityAt;
            var updatedHistory = ApplyCachedHistoryPatch(previousHistory, patch);
            state.CachedHistoryWindow = updatedHistory;
            ReconcilePendingTurnStartLocked(state, previousHistory, updatedHistory);

            var isHistoryBusy = IsHistoryBusy(updatedHistory);
            var isBusy = IsStateBusyLocked(state, updatedHistory);
            var hasOpenRequest = HasOpenRequest(updatedHistory);
            if (previousHistory?.Session.Swarm?.Revision != updatedHistory.Session.Swarm?.Revision)
                notifyStateChanged = true;
            if (wasBusy != isBusy || hadOpenRequest != hasOpenRequest)
            {
                notifyStateChanged = true;
                notifyActivity = true;
            }

            if (state.ProviderReady && updatedHistory is not null)
            {
                var newlyOpenedRequest = updatedHistory.Requests.FirstOrDefault(request =>
                    string.Equals(request.State, "open", StringComparison.OrdinalIgnoreCase) &&
                    (previousOpenRequestIds is null || !previousOpenRequestIds.Contains(request.RequestId)));
                if (newlyOpenedRequest is not null)
                {
                    notificationToSend = BuildApprovalNotification(state.SessionId, updatedHistory, newlyOpenedRequest.KindLabel);
                }
                else if (wasHistoryBusy && !isHistoryBusy && !hasOpenRequest)
                {
                    notificationToSend = BuildIdleNotification(state.SessionId, updatedHistory);
                }
                else if (!wasHistoryBusy && !isHistoryBusy && !hasOpenRequest &&
                         HasNewlyCompletedBackgroundReply(previousHistory, patch))
                {
                    notifyStateChanged = true;
                    notificationToSend = BuildIdleNotification(state.SessionId, updatedHistory);
                }
            }

            if (patch.Session.LastActivityAt is { } activityAt &&
                (previousActivity is null || activityAt > previousActivity) &&
                (state.LastActivityNotificationAt is not { } last || activityAt - last >= TimeSpan.FromMilliseconds(250)))
            {
                state.LastActivityNotificationAt = activityAt;
                notifyActivity = true;
            }
            RefreshRuntimeStatusFromHistory(state);
            if (state.CachedHistoryWindow?.Session.Usage is { } observedUsage && !string.IsNullOrWhiteSpace(state.Profile))
            {
                UsageObserved?.Invoke(
                    state.SessionId,
                    state.Profile,
                    state.CachedHistoryWindow.Thread?.ThreadId,
                    state.CachedHistoryWindow.QuickSettings?.Model ?? state.CachedHistoryWindow.CurrentTurn?.Model,
                    state.WorkingDirectory,
                    observedUsage.Clone(),
                    GetUsageCounterScope(state));
            }
        }
        if (notifyStateChanged)
        {
            StateChanged?.Invoke(state.SessionId);
            if (state.CachedHistoryWindow is { } updatedWindow && !string.IsNullOrWhiteSpace(state.Profile))
            {
                HistoryWindowCached?.Invoke(state.SessionId, state.Profile, state.WorkingDirectory ?? string.Empty, updatedWindow);
            }
        }
        if (notifyActivity) TextActivity?.Invoke(state.SessionId);
        if (notificationToSend is not null) NotificationRequested?.Invoke(notificationToSend);
        FanOutHistoryPatch(state, patch);
    }

    private static bool HasNewlyCompletedBackgroundReply(
        AppServerControlHistoryWindowResponse? previousHistory,
        AppServerControlHistoryPatch patch)
    {
        if (patch.HistoryUpserts.Count == 0) return false;
        foreach (var entry in patch.HistoryUpserts)
        {
            if (!string.Equals(entry.Kind, "assistant", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(entry.Status, "completed", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(entry.TurnId) ||
                !entry.TurnId.StartsWith("acp-background:", StringComparison.Ordinal))
            {
                continue;
            }

            var wasCompleted = previousHistory?.History.Any(prev =>
                string.Equals(prev.EntryId, entry.EntryId, StringComparison.Ordinal) &&
                string.Equals(prev.Status, "completed", StringComparison.OrdinalIgnoreCase)) == true;
            if (!wasCompleted)
            {
                return true;
            }
        }
        return false;
    }

    private void UpdateCachedHistoryWindow(HostRuntimeState state, AppServerControlHistoryWindowResponse historyWindow, long? expectedGeneration = null)
    {
        var notifyStateChanged = false;
        TerminalNotificationMessage? notificationToSend = null;
        AppServerControlHistoryWindowResponse? updatedWindow = null;
        lock (state.HistoryCacheSync)
        {
            if (expectedGeneration is { } generation && state.ConversationGeneration != generation)
                throw new InvalidOperationException("The conversation changed while loading history.");
            var previousHistory = state.CachedHistoryWindow;
            var wasHistoryBusy = IsHistoryBusy(previousHistory);
            var wasBusy = IsStateBusyLocked(state, previousHistory);
            var hadOpenRequest = HasOpenRequest(previousHistory);
            var accepted = AcceptCachedHistoryWindow(previousHistory, historyWindow);
            state.CachedHistoryWindow = accepted;
            ReconcilePendingTurnStartLocked(state, previousHistory, accepted);
            var isHistoryBusy = IsHistoryBusy(accepted);
            var isBusy = IsStateBusyLocked(state, accepted);
            var hasOpenRequest = HasOpenRequest(accepted);
            if (wasBusy != isBusy || hadOpenRequest != hasOpenRequest ||
                previousHistory?.Session.Swarm?.Revision != accepted.Session.Swarm?.Revision)
            {
                notifyStateChanged = true;
                updatedWindow = accepted;
            }
            if (state.ProviderReady && wasHistoryBusy && !isHistoryBusy && !hasOpenRequest)
            {
                notificationToSend = BuildIdleNotification(state.SessionId, accepted);
            }
            RefreshRuntimeStatusFromHistory(state);
            if (state.CachedHistoryWindow?.Session.Usage is { } observedUsage && !string.IsNullOrWhiteSpace(state.Profile))
            {
                UsageObserved?.Invoke(
                    state.SessionId,
                    state.Profile,
                    state.CachedHistoryWindow.Thread?.ThreadId,
                    state.CachedHistoryWindow.QuickSettings?.Model ?? state.CachedHistoryWindow.CurrentTurn?.Model,
                    state.WorkingDirectory,
                    observedUsage.Clone(),
                    GetUsageCounterScope(state));
            }
        }
        if (notifyStateChanged)
        {
            StateChanged?.Invoke(state.SessionId);
            if (updatedWindow is not null && !string.IsNullOrWhiteSpace(state.Profile))
            {
                HistoryWindowCached?.Invoke(state.SessionId, state.Profile, state.WorkingDirectory ?? string.Empty, updatedWindow);
            }
        }
        if (notificationToSend is not null) NotificationRequested?.Invoke(notificationToSend);
    }

    internal static AppServerControlHistoryWindowResponse AcceptCachedHistoryWindow(
        AppServerControlHistoryWindowResponse? current, AppServerControlHistoryWindowResponse incoming)
    {
        // A delayed window response must not resurrect a request closed by a newer live patch.
        return current is not null && current.LatestSequence > incoming.LatestSequence
            ? current
            : CloneHistoryWindow(incoming);
    }

    internal static AppServerControlHistoryWindowResponse ApplyCachedHistoryPatch(
        AppServerControlHistoryWindowResponse? current, AppServerControlHistoryPatch patch)
    {
        if (current is not null && patch.LatestSequence < current.LatestSequence) return current;
        var mergedSession = CloneSessionSummary(patch.Session);
        if (current is not null && current.Thread.ThreadId == patch.Thread.ThreadId)
            mergedSession.Swarm ??= current.Session.Swarm;
        if (mergedSession.AvailableCommandsOmitted && current is not null)
        {
            mergedSession.AvailableCommands = AppServerControlCommand.CloneMany(current.Session.AvailableCommands);
            mergedSession.AvailableCommandsOmitted = false;
        }

        var mergedQuickSettings = CloneQuickSettings(patch.QuickSettings);
        if (mergedQuickSettings.OptionsOmitted && current is not null)
        {
            mergedQuickSettings.ModelOptions = AppServerControlQuickSettings.CloneOptions(current.QuickSettings.ModelOptions);
            mergedQuickSettings.EffortOptions = AppServerControlQuickSettings.CloneOptions(current.QuickSettings.EffortOptions);
            mergedQuickSettings.ConfigOptions = AppServerControlQuickSettings.CloneConfigOptions(current.QuickSettings.ConfigOptions);
            mergedQuickSettings.OptionsOmitted = false;
        }

        var mergedStreams = patch.Streams.StreamsOmitted && current is not null
            ? CloneStreams(current.Streams)
            : CloneStreams(patch.Streams);
        mergedStreams.StreamsOmitted = false;

        var next = new AppServerControlHistoryWindowResponse
        {
            SessionId = patch.SessionId,
            Provider = string.IsNullOrWhiteSpace(patch.Provider) ? current?.Provider ?? string.Empty : patch.Provider,
            GeneratedAt = patch.GeneratedAt,
            LatestSequence = patch.LatestSequence,
            HistoryCount = Math.Max(0, patch.HistoryCount),
            HistoryWindowStart = current?.HistoryWindowStart ?? 0,
            Session = mergedSession,
            Thread = CloneThreadSummary(patch.Thread),
            CurrentTurn = CloneTurnSummary(patch.CurrentTurn),
            QuickSettings = mergedQuickSettings,
            Streams = mergedStreams,
            History = MergeCachedHistory(current, patch)
        };
        next.HistoryWindowStart = Math.Clamp(next.HistoryWindowStart, 0, next.HistoryCount);
        next.HistoryWindowEnd = next.HistoryWindowStart + next.History.Count;
        next.HasOlderHistory = next.HistoryWindowStart > 0;
        next.HasNewerHistory = next.HistoryWindowEnd < next.HistoryCount;
        next.Items = MergeItemSummaries(current?.Items ?? [], patch.ItemUpserts, patch.ItemRemovals, next);
        next.Requests = MergeRequestSummaries(current?.Requests ?? [], patch.RequestUpserts, patch.RequestRemovals, next);
        next.Notices = MergeNotices(current?.Notices ?? [], patch.NoticeUpserts);
        return next;
    }

    private static List<AppServerControlHistoryItem> MergeCachedHistory(
        AppServerControlHistoryWindowResponse? current, AppServerControlHistoryPatch patch)
    {
        if (current is null || current.History.Count == 0 || patch.HistoryCount < current.HistoryWindowEnd) return [];
        var removals = patch.HistoryRemovals.ToHashSet(StringComparer.Ordinal);
        var retainedIds = current.History.Select(entry => entry.EntryId).ToHashSet(StringComparer.Ordinal);
        var upserts = new Dictionary<string, AppServerControlHistoryItem>(StringComparer.Ordinal);
        foreach (var entry in patch.HistoryUpserts)
        {
            if (retainedIds.Contains(entry.EntryId)) upserts[entry.EntryId] = entry;
        }
        var textDeltas = new Dictionary<string, AppServerControlHistoryTextDelta>(StringComparer.Ordinal);
        foreach (var td in patch.HistoryTextDeltas)
        {
            if (retainedIds.Contains(td.EntryId)) textDeltas[td.EntryId] = td;
        }
        // Only the fetched kernel belongs to this cache. Off-window live history stays in the fanout.
        return current.History
            .Where(entry => !removals.Contains(entry.EntryId) || upserts.ContainsKey(entry.EntryId))
            .Select(entry =>
            {
                var cloned = CloneHistoryEntry(upserts.GetValueOrDefault(entry.EntryId) ?? entry);
                if (textDeltas.TryGetValue(cloned.EntryId, out var td) &&
                    cloned.Body.Length == td.ExpectedBaseLength)
                {
                    cloned.Body += td.AppendBody;
                    cloned.Status = td.Status;
                    cloned.Streaming = td.Streaming;
                    cloned.UpdatedAt = td.UpdatedAt;
                    if (!string.IsNullOrWhiteSpace(td.Title)) cloned.Title = td.Title;
                    if (!string.IsNullOrWhiteSpace(td.ItemType)) cloned.ItemType = td.ItemType;
                }
                return cloned;
            })
            .OrderBy(entry => entry.Order).ToList();
    }

    private static AppServerControlHistoryWindowResponse BuildPlaceholderHistoryWindow(HostRuntimeState state)
    {
        return new AppServerControlHistoryWindowResponse
        {
            SessionId = state.SessionId,
            Provider = state.Profile ?? AiCliProfileService.UnknownProfile,
            GeneratedAt = DateTimeOffset.UtcNow,
            LatestSequence = 1,
            HistoryCount = 0,
            HistoryWindowStart = 0,
            HistoryWindowEnd = 0,
            HasOlderHistory = false,
            HasNewerHistory = false,
            Session = new AppServerControlSessionSummary
            {
                State = ToStatusValue(state.Status),
                StateLabel = ToStatusLabel(state.Status),
                LastError = state.LastError,
            },
            Thread = new AppServerControlThreadSummary(),
            CurrentTurn = new AppServerControlTurnSummary(),
            QuickSettings = new AppServerControlQuickSettingsSummary(),
            Streams = new AppServerControlStreamsSummary(),
        };
    }

    private static void RefreshRuntimeStatusFromHistory(HostRuntimeState state)
    {
        var cachedHistory = state.CachedHistoryWindow;
        if (cachedHistory is null)
        {
            return;
        }

        state.LastError = cachedHistory.Session.LastError ?? state.LastError;
        state.Status = ResolveRuntimeStatus(cachedHistory);
        var providerThreadId = cachedHistory.Thread.ThreadId;
        if (!string.IsNullOrEmpty(providerThreadId)) state.McpProviderThreadId = providerThreadId;
    }

    private static HostRuntimeStatus ResolveRuntimeStatus(AppServerControlHistoryWindowResponse historyWindow)
    {
        if (!string.IsNullOrWhiteSpace(historyWindow.Session.LastError))
        {
            return HostRuntimeStatus.Error;
        }

        var turnState = historyWindow.CurrentTurn.State?.Trim().ToLowerInvariant();
        if (turnState is "running" or "in_progress" or "started" or "submitted")
        {
            return HostRuntimeStatus.Running;
        }

        var sessionState = historyWindow.Session.State?.Trim().ToLowerInvariant();
        return sessionState switch
        {
            "starting" => HostRuntimeStatus.Starting,
            "ready" or "completed" or "idle" => HostRuntimeStatus.Ready,
            "error" => HostRuntimeStatus.Error,
            "stopped" => HostRuntimeStatus.Stopped,
            _ => stateFromThreadOrFallback(sessionState)
        };

        static HostRuntimeStatus stateFromThreadOrFallback(string? value)
        {
            return value switch
            {
                "running" => HostRuntimeStatus.Running,
                _ => HostRuntimeStatus.Ready
            };
        }
    }

    private static void EnsureProtocolVersion(string? protocolVersion)
    {
        if (!string.Equals(protocolVersion, AppServerControlHostProtocol.CurrentVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Unsupported App Server Controller host protocol version '{protocolVersion ?? "(null)"}'. Expected '{AppServerControlHostProtocol.CurrentVersion}'.");
        }
    }

    private static void FanOutHistoryPatch(HostRuntimeState state, AppServerControlHistoryPatch patch)
    {
        List<AppServerControlHistoryPatchSubscriber>? stale = null;
        lock (state.HistorySubscribersSync)
        {
            foreach (var subscriber in state.HistoryPatchSubscribers)
            {
                if (subscriber.Writer.TryWrite(CloneHistoryPatch(patch)))
                {
                    continue;
                }

                stale ??= [];
                stale.Add(subscriber);
            }

            if (stale is not null)
            {
                foreach (var subscriber in stale)
                {
                    state.HistoryPatchSubscribers.Remove(subscriber);
                }
            }
        }
    }

    private static AppServerControlHistoryWindowResponse CloneHistoryWindow(AppServerControlHistoryWindowResponse source)
    {
        return new AppServerControlHistoryWindowResponse
        {
            SessionId = source.SessionId,
            Provider = source.Provider,
            GeneratedAt = source.GeneratedAt,
            LatestSequence = source.LatestSequence,
            HistoryCount = source.HistoryCount,
            HistoryWindowStart = source.HistoryWindowStart,
            HistoryWindowEnd = source.HistoryWindowEnd,
            HasOlderHistory = source.HasOlderHistory,
            HasNewerHistory = source.HasNewerHistory,
            Session = CloneSessionSummary(source.Session),
            Thread = CloneThreadSummary(source.Thread),
            CurrentTurn = CloneTurnSummary(source.CurrentTurn),
            QuickSettings = CloneQuickSettings(source.QuickSettings),
            Streams = CloneStreams(source.Streams),
            History = source.History.Select(CloneHistoryEntry).ToList(),
            Items = MergeItemSummaries([], source.Items, [], source),
            Requests = MergeRequestSummaries([], source.Requests, [], source),
            Notices = MergeNotices([], source.Notices)
        };
    }

    private static AppServerControlHistoryPatch CloneHistoryPatch(AppServerControlHistoryPatch source)
    {
        return new AppServerControlHistoryPatch
        {
            SessionId = source.SessionId,
            Provider = source.Provider,
            GeneratedAt = source.GeneratedAt,
            LatestSequence = source.LatestSequence,
            HistoryCount = source.HistoryCount,
            Session = CloneSessionSummary(source.Session),
            Thread = CloneThreadSummary(source.Thread),
            CurrentTurn = CloneTurnSummary(source.CurrentTurn),
            QuickSettings = CloneQuickSettings(source.QuickSettings),
            Streams = CloneStreams(source.Streams),
            HistoryUpserts = source.HistoryUpserts.Select(CloneHistoryEntry).ToList(),
            HistoryTextDeltas = source.HistoryTextDeltas.Select(static td => new AppServerControlHistoryTextDelta
            {
                EntryId = td.EntryId,
                Order = td.Order,
                Kind = td.Kind,
                TurnId = td.TurnId,
                ItemId = td.ItemId,
                Status = td.Status,
                ItemType = td.ItemType,
                Title = td.Title,
                ExpectedBaseLength = td.ExpectedBaseLength,
                AppendBody = td.AppendBody,
                Streaming = td.Streaming,
                UpdatedAt = td.UpdatedAt
            }).ToList(),
            HistoryRemovals = [.. source.HistoryRemovals],
            ItemUpserts = source.ItemUpserts.Select(CloneItemSummary).ToList(),
            ItemRemovals = [.. source.ItemRemovals],
            RequestUpserts = source.RequestUpserts.Select(CloneRequestSummary).ToList(),
            RequestRemovals = [.. source.RequestRemovals],
            NoticeUpserts = source.NoticeUpserts.Select(CloneNotice).ToList()
        };
    }

    private static AppServerControlHistoryItem CloneHistoryEntry(AppServerControlHistoryItem source)
    {
        return new AppServerControlHistoryItem
        {
            EntryId = source.EntryId,
            Order = source.Order,
            EstimatedHeightPx = source.EstimatedHeightPx,
            Kind = source.Kind,
            TurnId = source.TurnId,
            ItemId = source.ItemId,
            RequestId = source.RequestId,
            Status = source.Status,
            ItemType = source.ItemType,
            Title = source.Title,
            CommandText = source.CommandText,
            ToolPresentation = AppServerControlToolPresentationProtocol.Clone(source.ToolPresentation),
            Body = source.Body,
            Attachments = source.Attachments.Select(CloneAttachment).ToList(),
            FileMentions = source.FileMentions.Select(CloneInlineFileReference).ToList(),
            ImagePreviews = source.ImagePreviews.Select(CloneInlineImagePreview).ToList(),
            Questions = source.Questions.Select(CloneQuestion).ToList(),
            Answers = source.Answers.Select(CloneAnsweredQuestion).ToList(),
            Streaming = source.Streaming,
            CreatedAt = source.CreatedAt,
            UpdatedAt = source.UpdatedAt
        };
    }

    private static AppServerControlItemSummary CloneItemSummary(AppServerControlItemSummary source)
    {
        return new AppServerControlItemSummary
        {
            ItemId = source.ItemId,
            AliasItemIds = source.AliasItemIds.ToList(),
            TurnId = source.TurnId,
            ItemType = source.ItemType,
            Status = source.Status,
            Title = source.Title,
            Detail = source.Detail,
            Attachments = source.Attachments.Select(CloneAttachment).ToList(),
            UpdatedAt = source.UpdatedAt
        };
    }

    private static AppServerControlRequestSummary CloneRequestSummary(AppServerControlRequestSummary source)
    {
        return new AppServerControlRequestSummary
        {
            RequestId = source.RequestId,
            TurnId = source.TurnId,
            Kind = source.Kind,
            KindLabel = source.KindLabel,
            State = source.State,
            Detail = source.Detail,
            ApprovalPurpose = source.ApprovalPurpose,
            ApprovalTool = source.ApprovalTool,
            PermissionOptions = source.PermissionOptions,
            Decision = source.Decision,
            Questions = source.Questions.Select(CloneQuestion).ToList(),
            Answers = source.Answers.Select(CloneAnsweredQuestion).ToList(),
            UpdatedAt = source.UpdatedAt
        };
    }

    private static AppServerControlRuntimeNotice CloneNotice(AppServerControlRuntimeNotice source)
    {
        return new AppServerControlRuntimeNotice
        {
            EventId = source.EventId,
            Type = source.Type,
            Message = source.Message,
            Detail = source.Detail,
            CreatedAt = source.CreatedAt
        };
    }

    private static AppServerControlSessionSummary CloneSessionSummary(AppServerControlSessionSummary source)
    {
        return new AppServerControlSessionSummary
        {
            AgentName = source.AgentName,
            Usage = source.Usage?.Clone(),
            AvailableCommands = AppServerControlCommand.CloneMany(source.AvailableCommands),
            Swarm = source.Swarm,
            AvailableCommandsOmitted = source.AvailableCommandsOmitted,
            PromptSuggestion = source.PromptSuggestion,
            SupportsSessionList = source.SupportsSessionList,
            SupportsNativeMidTurnSteer = source.SupportsNativeMidTurnSteer,
            SupportsSessionResume = source.SupportsSessionResume,
            State = source.State,
            StateLabel = source.StateLabel,
            Reason = source.Reason,
            LastError = source.LastError,
            LastActivityAt = source.LastActivityAt,
            LastEventAt = source.LastEventAt
        };
    }

    private static AppServerControlThreadSummary CloneThreadSummary(AppServerControlThreadSummary source)
    {
        return new AppServerControlThreadSummary
        {
            ThreadId = source.ThreadId,
            Goal = source.Goal?.Clone(),
            State = source.State,
            StateLabel = source.StateLabel
        };
    }

    private static AppServerControlTurnSummary CloneTurnSummary(AppServerControlTurnSummary source)
    {
        return new AppServerControlTurnSummary
        {
            TurnId = source.TurnId,
            State = source.State,
            StateLabel = source.StateLabel,
            Model = source.Model,
            Effort = source.Effort,
            StartedAt = source.StartedAt,
            CompletedAt = source.CompletedAt
        };
    }

    private static AppServerControlQuickSettingsSummary CloneQuickSettings(AppServerControlQuickSettingsSummary source)
    {
        return new AppServerControlQuickSettingsSummary
        {
            Model = source.Model,
            Effort = source.Effort,
            PlanMode = source.PlanMode,
            PermissionMode = source.PermissionMode,
            FastMode = source.FastMode,
            ModelOptions = AppServerControlQuickSettings.CloneOptions(source.ModelOptions),
            EffortOptions = AppServerControlQuickSettings.CloneOptions(source.EffortOptions),
            AcknowledgedFields = [.. source.AcknowledgedFields],
            ConfigOptions = AppServerControlQuickSettings.CloneConfigOptions(source.ConfigOptions),
            OptionsOmitted = source.OptionsOmitted
        };
    }

    private static AppServerControlStreamsSummary CloneStreams(AppServerControlStreamsSummary source)
    {
        return new AppServerControlStreamsSummary
        {
            AssistantText = source.AssistantText,
            ReasoningText = source.ReasoningText,
            ReasoningSummaryText = source.ReasoningSummaryText,
            PlanText = source.PlanText,
            CommandOutput = source.CommandOutput,
            FileChangeOutput = source.FileChangeOutput,
            UnifiedDiff = source.UnifiedDiff,
            StreamsOmitted = source.StreamsOmitted
        };
    }

    private static AppServerControlAttachmentReference CloneAttachment(AppServerControlAttachmentReference source)
    {
        return new AppServerControlAttachmentReference
        {
            Kind = source.Kind,
            Path = source.Path,
            MimeType = source.MimeType,
            DisplayName = source.DisplayName
        };
    }

    private static AppServerControlInlineFileReference CloneInlineFileReference(AppServerControlInlineFileReference source)
    {
        return new AppServerControlInlineFileReference
        {
            Field = source.Field,
            DisplayText = source.DisplayText,
            Path = source.Path,
            PathKind = source.PathKind,
            ResolvedPath = source.ResolvedPath,
            Exists = source.Exists,
            IsDirectory = source.IsDirectory,
            MimeType = source.MimeType,
            Line = source.Line,
            Column = source.Column
        };
    }

    private static AppServerControlInlineImagePreview CloneInlineImagePreview(AppServerControlInlineImagePreview source)
    {
        return new AppServerControlInlineImagePreview
        {
            DisplayPath = source.DisplayPath,
            ResolvedPath = source.ResolvedPath,
            MimeType = source.MimeType
        };
    }

    private static AppServerControlQuestion CloneQuestion(AppServerControlQuestion source)
    {
        return new AppServerControlQuestion
        {
            Id = source.Id,
            Header = source.Header,
            Question = source.Question,
            MultiSelect = source.MultiSelect,
            AllowCustomAnswer = source.AllowCustomAnswer,
            IsSecret = source.IsSecret,
            Options = source.Options.Select(option => new AppServerControlQuestionOption
            {
                Label = option.Label,
                Value = option.Value,
                Description = option.Description
            }).ToList()
        };
    }

    private static AppServerControlAnsweredQuestion CloneAnsweredQuestion(AppServerControlAnsweredQuestion source)
    {
        return new AppServerControlAnsweredQuestion
        {
            QuestionId = source.QuestionId,
            Answers = [.. source.Answers]
        };
    }

    private static List<AppServerControlItemSummary> MergeItemSummaries(
        IReadOnlyList<AppServerControlItemSummary> current,
        IReadOnlyList<AppServerControlItemSummary> upserts,
        IReadOnlyList<string> removals,
        AppServerControlHistoryWindowResponse window)
    {
        var retainedIds = window.History.Where(entry => entry.ItemId is not null)
            .Select(entry => entry.ItemId!).ToHashSet(StringComparer.Ordinal);
        bool Retain(AppServerControlItemSummary item) => retainedIds.Contains(item.ItemId) ||
            item.AliasItemIds.Any(retainedIds.Contains) || IsCurrentActivityItem(window.CurrentTurn, item);
        var next = current.Where(Retain).ToDictionary(item => item.ItemId, StringComparer.Ordinal);
        foreach (var removal in removals)
        {
            next.Remove(removal);
        }

        foreach (var upsert in upserts)
        {
            if (Retain(upsert)) next[upsert.ItemId] = upsert;
            else next.Remove(upsert.ItemId);
        }

        return next.Values.OrderByDescending(item => item.UpdatedAt).Select(CloneItemSummary).ToList();
    }

    private static List<AppServerControlRequestSummary> MergeRequestSummaries(
        IReadOnlyList<AppServerControlRequestSummary> current,
        IReadOnlyList<AppServerControlRequestSummary> upserts,
        IReadOnlyList<string> removals,
        AppServerControlHistoryWindowResponse window)
    {
        var retainedIds = window.History.Where(entry => entry.RequestId is not null)
            .Select(entry => entry.RequestId!).ToHashSet(StringComparer.Ordinal);
        bool Retain(AppServerControlRequestSummary request) => retainedIds.Contains(request.RequestId) ||
            string.Equals(request.State, "open", StringComparison.OrdinalIgnoreCase);
        var next = current.Where(Retain).ToDictionary(request => request.RequestId, StringComparer.Ordinal);
        foreach (var removal in removals)
        {
            next.Remove(removal);
        }

        foreach (var upsert in upserts)
        {
            if (Retain(upsert)) next[upsert.RequestId] = upsert;
            else next.Remove(upsert.RequestId);
        }

        return next.Values.OrderByDescending(request => request.UpdatedAt).Select(CloneRequestSummary).ToList();
    }

    private static bool IsCurrentActivityItem(AppServerControlTurnSummary turn, AppServerControlItemSummary item)
    {
        if (turn.State.Trim().ToLowerInvariant() is "completed" or "resolved" or "failed" or "stopped" or "error" or "cancelled")
            return false;
        if (!string.IsNullOrWhiteSpace(turn.TurnId) && !string.IsNullOrWhiteSpace(item.TurnId) &&
            !string.Equals(turn.TurnId, item.TurnId, StringComparison.Ordinal)) return false;
        return item.Status.Trim().ToLowerInvariant() is "active" or "in progress" or "inprogress" or
            "in_progress" or "open" or "running" or "starting" or "started" or "streaming";
    }

    private static List<AppServerControlRuntimeNotice> MergeNotices(
        IReadOnlyList<AppServerControlRuntimeNotice> current,
        IReadOnlyList<AppServerControlRuntimeNotice> upserts)
    {
        var next = current.ToDictionary(notice => notice.EventId, StringComparer.Ordinal);
        foreach (var upsert in upserts)
        {
            next[upsert.EventId] = upsert;
        }

        return next.Values.OrderByDescending(notice => notice.CreatedAt).Take(64).Select(CloneNotice).ToList();
    }

    private static string NormalizeMode(string? mode)
    {
        return (mode ?? CodexMode).Trim().ToLowerInvariant() switch
        {
            SyntheticMode => SyntheticMode,
            CodexMode => CodexMode,
            _ => OffMode
        };
    }

    private static string ToStatusValue(HostRuntimeStatus status)
    {
        return status switch
        {
            HostRuntimeStatus.Starting => "starting",
            HostRuntimeStatus.Running => "running",
            HostRuntimeStatus.Error => "error",
            HostRuntimeStatus.Stopped => "stopped",
            HostRuntimeStatus.Ready => "ready",
            _ => "ready"
        };
    }

    private static string ToStatusLabel(HostRuntimeStatus status)
    {
        return status switch
        {
            HostRuntimeStatus.Starting => "Starting",
            HostRuntimeStatus.Running => "Running",
            HostRuntimeStatus.Error => "Error",
            HostRuntimeStatus.Stopped => "Stopped",
            HostRuntimeStatus.Ready => "Ready",
            _ => "Ready"
        };
    }

    private static string DescribeTransportLabel(string mode, string profile, SessionAgentAttachPoint? attachPoint)
    {
        if (attachPoint is null && string.Equals(mode, CodexMode, StringComparison.Ordinal))
        {
            return "mtagenthost owned IPC";
        }

        if (attachPoint is not null)
        {
            return attachPoint.TransportKind switch
            {
                SessionAgentAttachPoint.CodexAppServerWebSocketTransport => "Codex app-server websocket",
                _ => attachPoint.TransportKind
            };
        }

        return mode switch
        {
            SyntheticMode => "mtagenthost synthetic stdio",
            CodexMode => $"mtagenthost {profile} stdio",
            _ => "mtagenthost stdio"
        };
    }

    internal static void BuildLaunchEnvironment(
        MidTermSettings settings,
        string? executablePath,
        string? profileDirectory,
        MidTermInstanceIdentity? instanceIdentity,
        out Dictionary<string, string?> environmentOverrides,
        out List<string> pathPrependEntries)
    {
        environmentOverrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        pathPrependEntries = [];

        static void AddPathEntry(List<string> entries, string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return;
            }

            if (!entries.Exists(existing => string.Equals(existing, directory, StringComparison.OrdinalIgnoreCase)))
            {
                entries.Add(directory);
            }
        }

        var executableDirectory = Path.GetDirectoryName(executablePath);
        if (!string.IsNullOrWhiteSpace(executableDirectory))
        {
            AddPathEntry(pathPrependEntries, executableDirectory);
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var directory in AiCliCommandLocator.GetWellKnownWindowsCommandDirectories(
                         Environment.GetEnvironmentVariable("APPDATA"),
                         Environment.GetEnvironmentVariable("LOCALAPPDATA"),
                         Environment.GetEnvironmentVariable("USERPROFILE")))
            {
                AddPathEntry(pathPrependEntries, directory);
            }
        }

        if (!string.IsNullOrWhiteSpace(profileDirectory))
        {
            AppServerControlHostEnvironmentResolver.ApplyProfileEnvironment(
                environmentOverrides,
                profileDirectory,
                pathPrependEntries);
        }

        ApplyProviderSettings(environmentOverrides, settings);
        if (instanceIdentity is not null)
        {
            environmentOverrides["MIDTERM_INSTANCE_ID"] = instanceIdentity.InstanceId;
            environmentOverrides["MIDTERM_OWNER_TOKEN"] = instanceIdentity.OwnerToken;
        }
    }

    private static void ApplyProviderSettings(IDictionary<string, string?> environment, MidTermSettings settings)
    {
        environment["MIDTERM_APP_SERVER_CONTROL_CODEX_YOLO_DEFAULT"] = settings.CodexYoloDefault ? "true" : "false";
        environment["MIDTERM_APP_SERVER_CONTROL_CODEX_DEFAULT_MODEL"] = NormalizeOptionalValue(settings.CodexDefaultAppServerControlModel) ?? string.Empty;
        environment["MIDTERM_APP_SERVER_CONTROL_CODEX_ENVIRONMENT_VARIABLES"] = settings.CodexEnvironmentVariables ?? string.Empty;
    }

    private static string? NormalizeOptionalValue(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    internal static string? ResolveInstalledHostExecutablePath(string settingsDirectory, string? baseDirectory = null)
    {
        var executableNames = new[]
        {
            Ai.Tlbx.Ade.Common.Identity.TlbxRuntimeLayout.AgentHostBinaryName,
            Ai.Tlbx.Ade.Common.Identity.TlbxRuntimeLayout.LegacyAgentHostBinaryName
        };
        var baseDir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        foreach (var executableName in executableNames)
        {
            foreach (var candidate in EnumerateInstalledHostExecutableCandidates(baseDir, settingsDirectory, executableName))
            {
                var installedDll = Path.ChangeExtension(candidate, ".dll");
                var installedRuntimeConfig = Path.ChangeExtension(candidate, ".runtimeconfig.json");
                var hasFrameworkPayload = File.Exists(installedDll);
                var looksLikeBrokenAppHost = OperatingSystem.IsWindows() && File.Exists(installedRuntimeConfig) && !hasFrameworkPayload;
                if (File.Exists(candidate) && !looksLikeBrokenAppHost)
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static bool TryResolveLaunch(string profile, string mode, string settingsDirectory, out HostLaunch launch)
    {
        var configuredHostPath = ResolveConfiguredHostPath();
        if (!string.IsNullOrWhiteSpace(configuredHostPath))
        {
            if (string.Equals(Path.GetExtension(configuredHostPath), ".dll", StringComparison.OrdinalIgnoreCase))
            {
                var dotnetHost = ResolveDotNetHostPath();
                if (string.IsNullOrWhiteSpace(dotnetHost))
                {
                    launch = default;
                    return false;
                }

                launch = new HostLaunch(
                    dotnetHost,
                    string.Equals(mode, SyntheticMode, StringComparison.Ordinal)
                        ? [configuredHostPath, "--stdio", "--synthetic", profile]
                        : [configuredHostPath, "--stdio"]);
                return true;
            }

            launch = new HostLaunch(
                configuredHostPath,
                string.Equals(mode, SyntheticMode, StringComparison.Ordinal)
                    ? ["--stdio", "--synthetic", profile]
                    : ["--stdio"]);
            return true;
        }

        var baseDir = AppContext.BaseDirectory;
        var installedExecutable = ResolveInstalledHostExecutablePath(settingsDirectory, baseDir);
        if (!string.IsNullOrWhiteSpace(installedExecutable))
        {
            launch = new HostLaunch(
                installedExecutable,
                string.Equals(mode, SyntheticMode, StringComparison.Ordinal)
                    ? ["--stdio", "--synthetic", profile]
                    : ["--stdio"]);
            return true;
        }

        return TryResolveDevLaunch(profile, mode, baseDir, out launch);
    }

    internal static string? ResolveConfiguredHostPath()
    {
        var configured = Environment.GetEnvironmentVariable(AgentHostPathEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(configured))
        {
            return null;
        }

        var resolved = Path.GetFullPath(configured.Trim());
        if (!File.Exists(resolved))
        {
            throw new FileNotFoundException(
                $"Configured mtagenthost path does not exist: {resolved}",
                resolved);
        }

        return resolved;
    }

    private static IEnumerable<string> EnumerateInstalledHostExecutableCandidates(string baseDir, string settingsDirectory, string executableName)
    {
        var primaryPath = Path.Combine(baseDir, executableName);
        yield return primaryPath;

        if (!string.IsNullOrWhiteSpace(settingsDirectory))
        {
            var fallbackPath = UpdateService.GetAgentHostFallbackPath(settingsDirectory);
            if (!string.Equals(fallbackPath, primaryPath, StringComparison.Ordinal))
            {
                yield return fallbackPath;
            }
        }
    }

    internal static string? ResolveDevHostDllPath(string baseDir)
    {
        var repoRoot = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", ".."));
        var preferredConfiguration = baseDir.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : baseDir.Contains($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                ? "Debug"
                : null;
        var configurations = preferredConfiguration is null
            ? new[] { "Debug", "Release" }
            : new[] { preferredConfiguration, string.Equals(preferredConfiguration, "Release", StringComparison.Ordinal) ? "Debug" : "Release" };
        foreach (var configuration in configurations)
        {
            var devDllCandidates = new[]
            {
                Path.Combine(repoRoot, "Ai.Tlbx.Ade.AgentHost", "bin", configuration, "net11.0", "win-x64", "tlbx-agent.dll"),
                Path.Combine(repoRoot, "Ai.Tlbx.Ade.AgentHost", "bin", configuration, "net11.0", "win-x64", "mtagenthost.dll"),
                Path.Combine(repoRoot, "Ai.Tlbx.Ade.AgentHost", "bin", configuration, "net11.0", "win-x64", "Ai.Tlbx.Ade.AgentHost.dll"),
                Path.Combine(repoRoot, "Ai.Tlbx.Ade.AgentHost", "bin", configuration, "net11.0", "tlbx-agent.dll"),
                Path.Combine(repoRoot, "Ai.Tlbx.Ade.AgentHost", "bin", configuration, "net11.0", "mtagenthost.dll"),
                Path.Combine(repoRoot, "Ai.Tlbx.Ade.AgentHost", "bin", configuration, "net11.0", "Ai.Tlbx.Ade.AgentHost.dll")
            };
            var devDll = devDllCandidates.FirstOrDefault(File.Exists);
            if (!string.IsNullOrWhiteSpace(devDll))
            {
                return devDll;
            }
        }

        return null;
    }

    private static bool TryResolveDevLaunch(string profile, string mode, string baseDir, out HostLaunch launch)
    {
        var devDll = ResolveDevHostDllPath(baseDir);
        if (!string.IsNullOrWhiteSpace(devDll))
        {
            var dotnetHost = ResolveDotNetHostPath();
            if (string.IsNullOrWhiteSpace(dotnetHost))
            {
                launch = default;
                return false;
            }

            launch = new HostLaunch(
                dotnetHost,
                string.Equals(mode, SyntheticMode, StringComparison.Ordinal)
                    ? [devDll, "--stdio", "--synthetic", profile]
                    : [devDll, "--stdio"]);
            return true;
        }

        launch = default;
        return false;
    }

    private static bool IsTestBinaryBaseDirectory(string baseDir)
    {
        return baseDir.Contains("Ai.Tlbx.Ade.Server.UnitTests", StringComparison.OrdinalIgnoreCase) ||
               baseDir.Contains("Ai.Tlbx.Ade.Server.Tests", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveDotNetHostPath()
    {
        var hostPath = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrWhiteSpace(hostPath) && File.Exists(hostPath))
        {
            return hostPath;
        }

        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }

        return AiCliCommandLocator.FindExecutableInPath("dotnet");
    }

    private async Task<HostRuntimeState> AcquireReadyStateAsync(string sessionId, CancellationToken ct)
    {
        if (!_states.TryGetValue(sessionId, out var state))
        {
            throw new InvalidOperationException($"App Server Controller host runtime is not attached: missing state for {sessionId}.");
        }

        // Wait on the per-session gate before asserting ProviderReady so a turn sent
        // during an in-flight attach/init joins completion instead of failing with a race.
        await state.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureStateReady(sessionId, state);
            return state;
        }
        catch
        {
            state.Gate.Release();
            throw;
        }
    }

    private HostRuntimeState GetRequiredState(string sessionId)
    {
        if (!_states.TryGetValue(sessionId, out var state))
        {
            throw new InvalidOperationException($"App Server Controller host runtime is not attached: missing state for {sessionId}.");
        }

        EnsureStateReady(sessionId, state);
        return state;
    }

    private static void EnsureStateReady(string sessionId, HostRuntimeState state)
    {
        if (!state.ProviderReady)
        {
            throw new InvalidOperationException(state.LastAttachError ?? state.LastError ?? "Agent Controller native provider is still initializing.");
        }

        if (state.Input is null)
        {
            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"App Server Controller host runtime is not attached: state exists for {sessionId} but input is null (status={state.Status}, hostPid={state.HostPid}, hasConnection={(state.Connection is not null).ToString().ToLowerInvariant()}, hasProcess={(state.Process is not null).ToString().ToLowerInvariant()})."));
        }
    }

    private static async Task WaitForStreamCompletionAsync(Task task)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Preserve the previous best-effort shutdown wait, including faulted readers.
        }
    }

    private static async Task DisposeStreamsAsync(HostRuntimeState state)
    {
        foreach (var pending in state.PendingCommands.Values)
        {
            pending.TrySetException(new InvalidOperationException("App Server Controller host runtime connection is closing."));
        }

        state.PendingCommands.Clear();
        state.DisposeConnection();
        CompleteHistorySubscribers(state);

        if (state.ReaderTask is not null)
        {
            await WaitForStreamCompletionAsync(state.ReaderTask).ConfigureAwait(false);
            state.ReaderTask = null;
        }
    }

    private async Task DisposeOwnedStateAsync(HostRuntimeState state, bool terminateHost)
    {
        var hostPid = state.HostPid;
        var endpointSessionId = state.EffectiveEndpointSessionId;
        try
        {
            await DisposeStateAsync(state, terminateHost).ConfigureAwait(false);
        }
        finally
        {
            CleanupOwnedHostRegistration(state.SessionId, hostPid, endpointSessionId);
        }
    }

    private void CleanupOwnedHostRegistration(string sessionId, int hostPid, string? endpointSessionId = null)
    {
        _ownershipRegistry.Remove(sessionId);
        if (hostPid > 0)
        {
            AppServerControlHostEndpointDiscovery.CleanupEndpoint(
                _instanceIdentity.InstanceId,
                string.IsNullOrWhiteSpace(endpointSessionId) ? sessionId : endpointSessionId,
                hostPid);
        }
    }

    private async Task TerminateOwnedHostAsync(string sessionId, int hostPid)
    {
        try
        {
            await TerminateHostProcessAsync(null, hostPid).ConfigureAwait(false);
        }
        finally
        {
            CleanupOwnedHostRegistration(sessionId, hostPid);
        }
    }

    private static async Task DisposeStateAsync(HostRuntimeState state, bool terminateHost)
    {
        state.ProviderReady = false;
        foreach (var pending in state.PendingCommands.Values)
        {
            pending.TrySetException(new InvalidOperationException("App Server Controller host runtime is shutting down."));
        }

        state.PendingCommands.Clear();
        CompleteHistorySubscribers(state);
        lock (state.HistoryCacheSync)
        {
            state.ConversationGeneration++;
            state.CachedHistoryWindow = null;
        }

        try
        {
            if (terminateHost)
            {
                await TerminateHostProcessAsync(state.Process, state.HostPid).ConfigureAwait(false);
            }
        }
        catch
        {
        }

        state.DisposeConnection();
        state.DisposeOwnedLaunch();

        if (state.ReaderTask is not null)
        {
            await WaitForStreamCompletionAsync(state.ReaderTask).ConfigureAwait(false);
        }

        if (state.ErrorTask is not null)
        {
            await WaitForStreamCompletionAsync(state.ErrorTask).ConfigureAwait(false);
        }

        state.Status = HostRuntimeStatus.Stopped;
        state.HostPid = 0;
        state.EndpointSessionId = null;
        state.McpScopeIdentity = null;
        state.McpProviderThreadId = null;
    }

    private static void CompleteHistorySubscribers(HostRuntimeState state)
    {
        lock (state.HistorySubscribersSync)
        {
            foreach (var subscriber in state.HistoryPatchSubscribers)
            {
                subscriber.Writer.TryComplete();
            }

            state.HistoryPatchSubscribers.Clear();
        }
    }

    private static async Task TerminateHostProcessAsync(Process? launchedProcess, int hostPid)
    {
        if (launchedProcess is { HasExited: false } process)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            return;
        }

        if (hostPid <= 0)
        {
            return;
        }

        try
        {
            using var externalProcess = Process.GetProcessById(hostPid);
            if (externalProcess.HasExited)
            {
                return;
            }

            externalProcess.Kill(entireProcessTree: true);
            await externalProcess.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private sealed class HostRuntimeState
    {
        public HostRuntimeState(string sessionId)
        {
            SessionId = sessionId;
        }

        private volatile bool _providerReady;
        public bool ProviderReady { get => _providerReady; set => _providerReady = value; }
        public string SessionId { get; }
        public string? EndpointSessionId { get; set; }
        public string EffectiveEndpointSessionId => string.IsNullOrWhiteSpace(EndpointSessionId) ? SessionId : EndpointSessionId;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ConcurrentDictionary<string, TaskCompletionSource<AppServerControlHostCommandResultEnvelope>> PendingCommands { get; } = new(StringComparer.Ordinal);
        public string? Profile { get; set; }
        public string? WorkingDirectory { get; set; }
        public string TransportKey { get; set; } = string.Empty;
        public string TransportLabel { get; set; } = string.Empty;
        public string? LastError { get; set; }
        // Keep the last rejected attach reason while a queued retry is initializing.
        public string? LastAttachError { get; set; }
        public HostRuntimeStatus Status { get; set; }
        public int HostPid { get; set; }
        public string? McpScopeIdentity { get; set; }
        public string? McpProviderThreadId { get; set; }
        public HostTransportConnection? Connection { get; private set; }
        public Process? Process { get; private set; }
        public StreamWriter? Input { get; private set; }
        public StreamReader? Output { get; private set; }
        public StreamReader? Error { get; private set; }
        public Task? ReaderTask { get; set; }
        public Task? ErrorTask { get; set; }
        public Lock HistoryCacheSync { get; } = new();
        public long ConversationGeneration { get; set; }
        public AppServerControlHistoryWindowResponse? CachedHistoryWindow { get; set; }
        public bool PendingTurnStart { get; set; }
        public DateTimeOffset? PendingTurnStartAt { get; set; }
        public Lock HistorySubscribersSync { get; } = new();
        public DateTimeOffset? LastActivityNotificationAt { get; set; }
        public List<AppServerControlHistoryPatchSubscriber> HistoryPatchSubscribers { get; } = [];

        public void AttachOwnedConnection(HostTransportConnection connection)
        {
            DisposeConnection();
            Connection = connection;
            Input = connection.Writer;
            Output = connection.Reader;
        }

        public void AttachOwnedLaunch(Process process, StreamReader error)
        {
            DisposeOwnedLaunch();
            Process = process;
            Error = error;
        }

        public void DisposeConnection()
        {
            ProviderReady = false;
            var connection = Connection;
            Connection = null;
            Input = null;
            Output = null;
            try { connection?.Dispose(); } catch { }
        }

        public void DisposeOwnedLaunch()
        {
            var error = Error;
            var process = Process;
            Error = null;
            Process = null;
            try { error?.Dispose(); } catch { }
            try { process?.Dispose(); } catch { }
        }
    }

    private sealed class AppServerControlHistoryPatchSubscriber(ChannelWriter<AppServerControlHistoryPatch> writer)
    {
        public ChannelWriter<AppServerControlHistoryPatch> Writer { get; } = writer;
    }

    private sealed class HostTransportConnection : IDisposable
    {
        private readonly IDisposable _handle;

        private HostTransportConnection(IDisposable handle, Stream stream)
        {
            _handle = handle;
            Reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
            Writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 1024, leaveOpen: true) { AutoFlush = true };
        }

        public StreamReader Reader { get; }
        public StreamWriter Writer { get; }

        [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created", Justification = "Ownership of the created pipe or socket transport is transferred into HostTransportConnection.")]
        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Socket ownership is transferred to NetworkStream with ownsSocket: true and disposed on failure.")]
        public static async Task<HostTransportConnection> ConnectAsync(string endpoint, int timeoutMs, CancellationToken ct)
        {
            if (OperatingSystem.IsWindows())
            {
                var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut, PipeOptions.Asynchronous);
                await pipe.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
                return new HostTransportConnection(pipe, pipe);
            }

            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeoutMs);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), timeoutCts.Token).ConfigureAwait(false);
                var stream = new NetworkStream(socket, ownsSocket: true);
                return new HostTransportConnection(stream, stream);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try { Writer.Dispose(); } catch { }
            try { Reader.Dispose(); } catch { }
            try { _handle.Dispose(); } catch { }
        }
    }

    private static IReadOnlyList<string> BuildIpcLaunchArguments(
        IReadOnlyList<string> args,
        string sessionId,
        string instanceId,
        string ownerToken)
    {
        var updated = new List<string>(args.Count + 7);
        foreach (var arg in args)
        {
            if (string.Equals(arg, "--stdio", StringComparison.Ordinal))
            {
                updated.Add("--ipc");
            }
            else
            {
                updated.Add(arg);
            }
        }

        updated.Add("--session-id");
        updated.Add(sessionId);
        updated.Add("--instance-id");
        updated.Add(instanceId);
        updated.Add("--owner-token");
        updated.Add(ownerToken);
        return updated;
    }

    private readonly record struct HostLaunch(string FileName, IReadOnlyList<string> Arguments);

    private enum HostRuntimeStatus
    {
        None,
        Starting,
        Ready,
        Running,
        Error,
        Stopped
    }
}

public sealed class AppServerControlHistoryPatchSubscription : IDisposable
{
    private readonly SubscriptionState _state;
    private int _disposed;

    internal AppServerControlHistoryPatchSubscription(ChannelReader<AppServerControlHistoryPatch> reader, SubscriptionState state)
    {
        Reader = reader;
        _state = state;
    }

    public ChannelReader<AppServerControlHistoryPatch> Reader { get; }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _state.Close();
    }
}

internal sealed class SubscriptionState
{
    private readonly Action _dispose;
    private int _disposed;

    public SubscriptionState(Action dispose)
    {
        _dispose = dispose;
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _dispose();
        }
    }
}
