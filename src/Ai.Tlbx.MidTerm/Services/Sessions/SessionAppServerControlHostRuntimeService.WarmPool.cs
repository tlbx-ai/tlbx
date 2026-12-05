using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Ai.Tlbx.MidTerm.Common.Ipc;
using Ai.Tlbx.MidTerm.Common.Logging;
using Ai.Tlbx.MidTerm.Common.Protocol;
using Ai.Tlbx.MidTerm.Settings;

namespace Ai.Tlbx.MidTerm.Services.Sessions;

public sealed partial class SessionAppServerControlHostRuntimeService
{
    private const string WarmPoolProfilesFileName = "acp-warm-pool.json";
    private const int MaxWarmPoolProfiles = 4;

    private readonly ConcurrentDictionary<string, WarmStandbyHost> _warmHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _warmRefillsInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _warmProfilesSync = new();
    private List<string>? _warmPoolUsedProfiles;

    private sealed class WarmStandbyHost : IDisposable
    {
        public WarmStandbyHost(
            string profile,
            string standbySessionId,
            Process process,
            StreamReader error,
            HostTransportConnection connection,
            int hostPid,
            string? mcpScopeIdentity)
        {
            Profile = profile;
            StandbySessionId = standbySessionId;
            Process = process;
            Error = error;
            Connection = connection;
            HostPid = hostPid;
            McpScopeIdentity = mcpScopeIdentity;
        }

        public string Profile { get; }
        public string StandbySessionId { get; }
        public Process Process { get; }
        public StreamReader Error { get; }
        public HostTransportConnection Connection { get; }
        public int HostPid { get; }
        public string? McpScopeIdentity { get; }

        public bool IsAlive()
        {
            try
            {
                return !Process.HasExited;
            }
            catch
            {
                return false;
            }
        }

        [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected", Justification = "WarmStandbyHost owns the transferred process, stderr reader, and IPC connection until claimed or drained.")]
        public void Dispose()
        {
            try { Connection.Dispose(); } catch { }
            try { Error.Dispose(); } catch { }
            try
            {
                if (!Process.HasExited)
                {
                    Process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
            try { Process.Dispose(); } catch { }
        }
    }

    internal IReadOnlyList<string> GetWarmPoolUsedProfiles()
    {
        lock (_warmProfilesSync)
        {
            EnsureWarmProfilesLoadedLocked();
            return [.. _warmPoolUsedProfiles!];
        }
    }

    internal void RecordWarmPoolProfileUsed(string profile)
    {
        var normalized = NormalizeWarmProfile(profile);
        if (normalized is null)
        {
            return;
        }

        List<string> snapshot;
        lock (_warmProfilesSync)
        {
            EnsureWarmProfilesLoadedLocked();
            _warmPoolUsedProfiles!.RemoveAll(p => string.Equals(p, normalized, StringComparison.OrdinalIgnoreCase));
            _warmPoolUsedProfiles.Insert(0, normalized);
            if (_warmPoolUsedProfiles.Count > MaxWarmPoolProfiles)
            {
                _warmPoolUsedProfiles.RemoveRange(MaxWarmPoolProfiles, _warmPoolUsedProfiles.Count - MaxWarmPoolProfiles);
            }
            snapshot = [.. _warmPoolUsedProfiles];
        }

        PersistWarmProfilesBestEffort(snapshot);
    }

    private static string? NormalizeWarmProfile(string? profile)
    {
        if (string.IsNullOrWhiteSpace(profile))
        {
            return null;
        }

        var trimmed = profile.Trim().ToLowerInvariant();
        return trimmed is "unknown" or "shell" or "terminal" or "off" ? null : trimmed;
    }

    private void EnsureWarmProfilesLoadedLocked()
    {
        if (_warmPoolUsedProfiles is not null)
        {
            return;
        }

        _warmPoolUsedProfiles = [];
        try
        {
            var path = Path.Combine(_settingsService.SettingsDirectory, WarmPoolProfilesFileName);
            if (!File.Exists(path))
            {
                return;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            using var enumerator = doc.RootElement.EnumerateArray();
            while (enumerator.MoveNext())
            {
                var el = enumerator.Current;
                var p = NormalizeWarmProfile(el.ValueKind == JsonValueKind.String ? el.GetString() : null);
                if (p is not null && !_warmPoolUsedProfiles.Contains(p, StringComparer.OrdinalIgnoreCase))
                {
                    _warmPoolUsedProfiles.Add(p);
                    if (_warmPoolUsedProfiles.Count >= MaxWarmPoolProfiles)
                    {
                        break;
                    }
                }
            }
        }
        catch
        {
        }
    }

    private void PersistWarmProfilesBestEffort(List<string> profiles)
    {
        try
        {
            var dir = _settingsService.SettingsDirectory;
            if (string.IsNullOrWhiteSpace(dir))
            {
                return;
            }

            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, WarmPoolProfilesFileName);
            var sb = new System.Text.StringBuilder();
            sb.Append('[');
            for (var i = 0; i < profiles.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(profiles[i]).Append('"');
            }
            sb.Append(']');
            File.WriteAllText(path, sb.ToString());
        }
        catch
        {
        }
    }

    [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP016:Don't use disposed instance", Justification = "warm is only disposed in the early-return dead branch; live ownership transfers to HostRuntimeState.")]
    private bool TryClaimWarmHost(string profile, HostRuntimeState state)
    {
        var normalized = NormalizeWarmProfile(profile);
        if (normalized is null || !_warmHosts.TryRemove(normalized, out var warm))
        {
            return false;
        }

        if (!warm.IsAlive())
        {
            warm.Dispose();
            return false;
        }

        state.AttachOwnedLaunch(warm.Process, warm.Error);
        state.AttachOwnedConnection(warm.Connection);
        state.EndpointSessionId = warm.StandbySessionId;
        state.HostPid = warm.HostPid;
        state.McpScopeIdentity = warm.McpScopeIdentity;
        state.TransportKey = "mtagenthost-ipc";
        state.TransportLabel = "mtagenthost owned IPC (warm)";
        state.Status = HostRuntimeStatus.Starting;
        state.ReaderTask = Task.Run(() => ReadLoopAsync(state), CancellationToken.None);
        if (state.Error is not null)
        {
            state.ErrorTask = Task.Run(() => ReadErrorLoopAsync(state), CancellationToken.None);
        }

        Log.Info(() => string.Create(CultureInfo.InvariantCulture, $"Claimed warm standby tlbx-agent (pid={warm.HostPid}) for {normalized} session {state.SessionId}"));
        return true;
    }

    private void ScheduleWarmPoolRefill(
        string profile,
        MidTermSettings settings,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        IReadOnlyList<string>? pathPrependEntries)
    {
        if (!settings.AgentWarmPoolEnabled || string.Equals(_mode, OffMode, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var normalized = NormalizeWarmProfile(profile);
        if (normalized is null || _warmHosts.ContainsKey(normalized))
        {
            return;
        }

        // Only pre-warm profiles that the user has actually launched as an ACP session.
        if (!GetWarmPoolUsedProfiles().Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        if (!_warmRefillsInFlight.TryAdd(normalized, 0))
        {
            return;
        }

        var envCopy = environmentOverrides is not null
            ? new Dictionary<string, string?>(environmentOverrides, StringComparer.Ordinal)
            : null;
        var pathCopy = pathPrependEntries is not null ? pathPrependEntries.ToArray() : null;
        var runAsUser = settings.RunAsUser;
        var runAsUserSid = settings.RunAsUserSid;

        _ = Task.Run(async () =>
        {
            try
            {
                await SpawnWarmStandbyHostAsync(normalized, envCopy, pathCopy, runAsUser, runAsUserSid).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Info(() => $"Warm pool refill skipped for {normalized}: {ex.Message}");
            }
            finally
            {
                _warmRefillsInFlight.TryRemove(normalized, out _);
            }
        }, CancellationToken.None);
    }

    [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created", Justification = "Ownership of Process, StreamReader, and HostTransportConnection transfers into WarmStandbyHost on success and is disposed on all failure paths.")]
    [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP003:Dispose previous before re-assigning", Justification = "Connection is null on failure before retry and explicitly disposed in finally when not transferred.")]
    [SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP007:Don't dispose injected", Justification = "Detached IPC process and error stream ownership transfers to this method.")]
    private async Task SpawnWarmStandbyHostAsync(
        string normalizedProfile,
        IReadOnlyDictionary<string, string?>? environmentOverrides,
        IReadOnlyList<string>? pathPrependEntries,
        string? runAsUser,
        string? runAsUserSid)
    {
        var currentSettings = _settingsService.Load();
        if (!currentSettings.AgentWarmPoolEnabled || _warmHosts.ContainsKey(normalizedProfile))
        {
            return;
        }

        if (!TryResolveLaunch(normalizedProfile, _mode, _settingsService.SettingsDirectory, out var launch))
        {
            return;
        }

        var standbySessionId = "warm-" + Guid.NewGuid().ToString("N");
        TtyHostSpawner.RedirectedProcessHandle? launchedProcess = null;
        Process? process = null;
        StreamReader? errorReader = null;
        HostTransportConnection? connection = null;
        var stored = false;

        try
        {
            if (!_launcher(
                    launch.FileName,
                    BuildIpcLaunchArguments(launch.Arguments, standbySessionId, _instanceIdentity.InstanceId, _instanceIdentity.OwnerToken),
                    AppContext.BaseDirectory,
                    environmentOverrides,
                    pathPrependEntries,
                    runAsUser,
                    runAsUserSid,
                    out launchedProcess,
                    out _) || launchedProcess is null)
            {
                return;
            }

            var detached = launchedProcess.DetachForIpc();
            process = detached.Process;
            errorReader = detached.Error;
            launchedProcess.Dispose();
            launchedProcess = null;

            var pid = process.Id;
            var endpoint = AppServerControlHostEndpoint.GetSessionEndpoint(_instanceIdentity.InstanceId, standbySessionId, pid);
            for (var attempt = 0; attempt < SpawnHostConnectRetryDelaysMs.Length; attempt++)
            {
                if (process.HasExited)
                {
                    return;
                }

                try
                {
                    connection = await HostTransportConnection.ConnectAsync(endpoint, attempt < 4 ? 40 : 125, CancellationToken.None).ConfigureAwait(false);
                    break;
                }
                catch
                {
                    connection = null;
                    await Task.Delay(SpawnHostConnectRetryDelaysMs[attempt]).ConfigureAwait(false);
                }
            }

            if (connection is null)
            {
                return;
            }

            var helloLine = await ReadLineWithTimeoutAsync(connection.Reader, CancellationToken.None).ConfigureAwait(false);
            var hello = JsonSerializer.Deserialize(helloLine, AppServerControlHostJsonContext.Default.AppServerControlHostHello);
            if (hello is null)
            {
                return;
            }

            ValidateHello(hello);
            if (_mcpServerFactory is not null && !hello.Capabilities.Contains("mcp.scope.prepare", StringComparer.Ordinal))
            {
                return;
            }

            // Re-check setting before storing in case the user toggled warm pool off while booting.
            if (!_settingsService.Load().AgentWarmPoolEnabled)
            {
                return;
            }

            var warm = new WarmStandbyHost(
                normalizedProfile,
                standbySessionId,
                process,
                errorReader,
                connection,
                pid,
                hello.McpScopeIdentity);

            if (_warmHosts.TryAdd(normalizedProfile, warm))
            {
                stored = true;
                Log.Info(() => string.Create(CultureInfo.InvariantCulture, $"Pre-warmed standby tlbx-agent (pid={pid}) for {normalizedProfile}"));
            }
            else
            {
                warm.Dispose();
                stored = true;
            }
        }
        finally
        {
            launchedProcess?.Dispose();
            if (!stored)
            {
                try { connection?.Dispose(); } catch { }
                try { errorReader?.Dispose(); } catch { }
                if (process is not null)
                {
                    try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
                    try { process.Dispose(); } catch { }
                }
            }
        }
    }

    public Task DrainWarmPoolAsync()
    {
        foreach (var key in _warmHosts.Keys.ToArray())
        {
            if (_warmHosts.TryRemove(key, out var warm))
            {
                warm.Dispose();
            }
        }

        return Task.CompletedTask;
    }
}
