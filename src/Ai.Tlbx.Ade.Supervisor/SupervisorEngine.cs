using System.Diagnostics;
using System.Globalization;
using System.Text;
using Ai.Tlbx.Ade.Common.Identity;

namespace Ai.Tlbx.Ade.Supervisor;

public sealed record SupervisorOptions(
    string InstallRoot,
    string SettingsDirectory,
    string[] ForwardedArgs,
    TimeSpan RollbackWindow,
    TimeSpan CrashBackoffInitial,
    TimeSpan CrashBackoffMax,
    bool IsServiceMode = false)
{
    public static SupervisorOptions CreateDefault(
        string installRoot,
        string settingsDirectory,
        string[] forwardedArgs,
        bool isServiceMode = false) =>
        new(
            InstallRoot: installRoot,
            SettingsDirectory: settingsDirectory,
            ForwardedArgs: forwardedArgs,
            RollbackWindow: TimeSpan.FromSeconds(15),
            CrashBackoffInitial: TimeSpan.FromSeconds(1),
            CrashBackoffMax: TimeSpan.FromSeconds(15),
            IsServiceMode: isServiceMode);
}

public sealed class SupervisorEngine
{
    private readonly SupervisorOptions _options;
    private readonly Action<string> _log;
    private readonly Func<string, string?, string[], CancellationToken, Task<int>> _runChildAsync;
    private readonly TimeProvider _timeProvider;

    public SupervisorEngine(
        SupervisorOptions options,
        Action<string>? log = null,
        Func<string, string?, string[], CancellationToken, Task<int>>? runChildAsync = null,
        TimeProvider? timeProvider = null)
    {
        _options = options;
        _log = log ?? (line => WriteSupervisorLog(options.SettingsDirectory, line));
        _runChildAsync = runChildAsync ?? RunChildProcessAsync;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public static (string? Version, string? BinaryPath) ResolveActiveTarget(string installRoot)
    {
        var current = TlbxRuntimeLayout.ReadVersionPointer(TlbxRuntimeLayout.GetCurrentPointerPath(installRoot));
        if (current is not null)
        {
            var bin = TlbxRuntimeLayout.ResolveServerBinaryInVersion(installRoot, current);
            if (bin is not null)
            {
                return (current, bin);
            }
        }

        // Fallback: pick newest directory in versions/ that contains a server binary.
        var versionsDir = TlbxRuntimeLayout.GetVersionsDirectory(installRoot);
        if (Directory.Exists(versionsDir))
        {
            foreach (var dir in Directory.GetDirectories(versionsDir)
                         .OrderByDescending(Directory.GetLastWriteTimeUtc))
            {
                var ver = Path.GetFileName(dir);
                var bin = TlbxRuntimeLayout.ResolveServerBinaryInVersion(installRoot, ver);
                if (bin is not null)
                {
                    TlbxRuntimeLayout.AtomicWriteVersionPointer(TlbxRuntimeLayout.GetCurrentPointerPath(installRoot), ver);
                    return (ver, bin);
                }
            }
        }

        // Flat layout fallback (dev/portable).
        var flat = TlbxRuntimeLayout.ResolveBinaryInDirectory(
            installRoot,
            TlbxRuntimeLayout.ServerBaseName,
            TlbxRuntimeLayout.LegacyServerBaseName);
        return (null, flat);
    }

    /// <summary>
    /// Promotes pending.txt to current.txt if valid, saving the previous version to previous.txt.
    /// Returns the previous version when a switch occurred.
    /// </summary>
    public static string? PromotePendingVersionIfValid(string installRoot, Action<string> log)
    {
        var pendingPath = TlbxRuntimeLayout.GetPendingPointerPath(installRoot);
        var pending = TlbxRuntimeLayout.ReadVersionPointer(pendingPath);
        if (pending is null)
        {
            return null;
        }

        var pendingBinary = TlbxRuntimeLayout.ResolveServerBinaryInVersion(installRoot, pending);
        if (pendingBinary is null)
        {
            log($"Ignoring pending version '{pending}': server binary not found.");
            TlbxRuntimeLayout.TryDeleteFile(pendingPath);
            return null;
        }

        var currentPath = TlbxRuntimeLayout.GetCurrentPointerPath(installRoot);
        var previous = TlbxRuntimeLayout.ReadVersionPointer(currentPath);
        if (previous is not null && !string.Equals(previous, pending, StringComparison.OrdinalIgnoreCase))
        {
            TlbxRuntimeLayout.AtomicWriteVersionPointer(TlbxRuntimeLayout.GetPreviousPointerPath(installRoot), previous);
        }

        TlbxRuntimeLayout.AtomicWriteVersionPointer(currentPath, pending);
        TlbxRuntimeLayout.TryDeleteFile(pendingPath);
        log($"Promoted pending version '{pending}' (previous='{previous ?? "none"}').");
        return previous;
    }

    public static void PruneOldVersions(string installRoot, string? activeVersion, string? previousVersion, Action<string> log)
    {
        TlbxRuntimeLayout.PruneOldVersions(installRoot, activeVersion, previousVersion, log);
    }

    public async Task<int> RunAsync(CancellationToken ct)
    {
        string? switchedFromVersion = null;
        var consecutiveCrashes = 0;

        while (!ct.IsCancellationRequested)
        {
            var promotedFrom = PromotePendingVersionIfValid(_options.InstallRoot, _log);
            if (promotedFrom is not null)
            {
                switchedFromVersion = promotedFrom;
                consecutiveCrashes = 0;
            }

            var (activeVersion, binaryPath) = ResolveActiveTarget(_options.InstallRoot);
            if (binaryPath is null)
            {
                _log($"No server binary found under '{_options.InstallRoot}'.");
                return 1;
            }

            var startedAt = _timeProvider.GetUtcNow();
            _log($"Starting server binary '{binaryPath}' (version={activeVersion ?? "flat"}).");

            using var childCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Task? rollbackPruneTask = null;
            var prunedAfterRollbackWindow = 0;
            if (switchedFromVersion is not null && activeVersion is not null)
            {
                var versionToKeep = activeVersion;
                rollbackPruneTask = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(_options.RollbackWindow, _timeProvider, childCts.Token).ConfigureAwait(false);
                        if (!childCts.IsCancellationRequested &&
                            Interlocked.Exchange(ref prunedAfterRollbackWindow, 1) == 0)
                        {
                            PruneOldVersions(_options.InstallRoot, versionToKeep, previousVersion: null, _log);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }, CancellationToken.None);
            }

            int exitCode;
            try
            {
                exitCode = await _runChildAsync(binaryPath, activeVersion, _options.ForwardedArgs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _log("Supervisor cancellation requested; stopping cleanly.");
                return 0;
            }
            catch (Exception ex)
            {
                _log($"Failed to run server binary '{binaryPath}': {ex.Message}");
                exitCode = -1;
            }
            finally
            {
                childCts.Cancel();
                if (rollbackPruneTask is not null)
                {
                    await rollbackPruneTask.ConfigureAwait(false);
                }
            }

            if (Volatile.Read(ref prunedAfterRollbackWindow) != 0)
            {
                switchedFromVersion = null;
            }

            if (ct.IsCancellationRequested)
            {
                return 0;
            }

            var runtime = _timeProvider.GetUtcNow() - startedAt;
            _log(string.Create(CultureInfo.InvariantCulture,
                $"Server exited with code {exitCode} after {runtime.TotalSeconds:F1}s (version={activeVersion ?? "flat"})."));

            if (runtime >= _options.RollbackWindow && activeVersion is not null)
            {
                if (Interlocked.Exchange(ref prunedAfterRollbackWindow, 1) == 0)
                {
                    PruneOldVersions(_options.InstallRoot, activeVersion, previousVersion: null, _log);
                }
                switchedFromVersion = null;
            }

            if (exitCode == TlbxRuntimeLayout.RestartForUpdateExitCode)
            {
                _log("Update restart requested (exit code 42); switching immediately.");
                consecutiveCrashes = 0;
                continue;
            }

            if (exitCode == TlbxRuntimeLayout.RestartRequestedExitCode)
            {
                _log("Restart requested (exit code 43); restarting immediately.");
                consecutiveCrashes = 0;
                continue;
            }

            if (exitCode == 0)
            {
                _log("Server exited cleanly (exit code 0).");
                return 0;
            }

            // Automatic rollback if a freshly switched version crashes quickly.
            if (switchedFromVersion is not null && runtime < _options.RollbackWindow)
            {
                var rollbackBinary = TlbxRuntimeLayout.ResolveServerBinaryInVersion(_options.InstallRoot, switchedFromVersion);
                if (rollbackBinary is not null)
                {
                    _log(string.Create(CultureInfo.InvariantCulture,
                        $"New version '{activeVersion}' failed within {runtime.TotalSeconds:F1}s; rolling back to '{switchedFromVersion}'."));
                    TlbxRuntimeLayout.AtomicWriteVersionPointer(
                        TlbxRuntimeLayout.GetCurrentPointerPath(_options.InstallRoot),
                        switchedFromVersion);
                    WriteRollbackResult(_options.SettingsDirectory, activeVersion ?? "unknown", switchedFromVersion, exitCode);
                    switchedFromVersion = null;
                    consecutiveCrashes = 0;
                    continue;
                }
            }

            if (runtime >= _options.RollbackWindow)
            {
                consecutiveCrashes = 0;
            }

            consecutiveCrashes++;
            var backoffSeconds = Math.Min(
                _options.CrashBackoffMax.TotalSeconds,
                _options.CrashBackoffInitial.TotalSeconds * Math.Pow(2, Math.Min(consecutiveCrashes - 1, 5)));
            _log(string.Create(CultureInfo.InvariantCulture, $"Restarting server in {backoffSeconds:F1}s..."));
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), _timeProvider, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
        }

        return 0;
    }

    private async Task<int> RunChildProcessAsync(
        string binaryPath,
        string? activeVersion,
        string[] forwardedArgs,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = binaryPath,
            WorkingDirectory = Path.GetDirectoryName(binaryPath) ?? _options.InstallRoot,
            UseShellExecute = false,
            CreateNoWindow = false
        };

        foreach (var arg in forwardedArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment[TlbxRuntimeLayout.SupervisorPidEnvVar] = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
        psi.Environment[TlbxRuntimeLayout.InstallRootEnvVar] = _options.InstallRoot;
        psi.Environment["TLBX_SERVICE_NAME"] = Environment.GetEnvironmentVariable("TLBX_SERVICE_NAME") ?? SetupInstaller.DefaultServiceName;
        if (_options.IsServiceMode)
        {
            psi.Environment["TLBX_SERVICE_MODE"] = "true";
        }
        if (!string.IsNullOrWhiteSpace(activeVersion))
        {
            psi.Environment[TlbxRuntimeLayout.ManagedVersionEnvVar] = activeVersion;
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Could not start '{binaryPath}'.");

        using var registration = ct.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: false);
                }
            }
            catch
            {
            }
        });

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        return process.ExitCode;
    }

    private static void WriteSupervisorLog(string settingsDir, string message)
    {
        var line = string.Create(CultureInfo.InvariantCulture, $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [SUPERVISOR] {message}");
        Console.Error.WriteLine(line);
        try
        {
            Directory.CreateDirectory(settingsDir);
            File.AppendAllText(Path.Combine(settingsDir, "supervisor.log"), line + Environment.NewLine, new UTF8Encoding(false));
        }
        catch
        {
        }
    }

    private static void WriteRollbackResult(string settingsDir, string failedVersion, string restoredVersion, int exitCode)
    {
        try
        {
            Directory.CreateDirectory(settingsDir);
            var resultPath = Path.Combine(settingsDir, "update-result.json");
            var logPath = Path.Combine(settingsDir, "supervisor.log");
            var json = string.Create(CultureInfo.InvariantCulture,
                $$"""{"success":false,"message":"Rolled back failed update {{EscapeJson(failedVersion)}} to {{EscapeJson(restoredVersion)}} (exit={{exitCode}}).","details":"Automatic supervisor rollback","timestamp":"{{DateTimeOffset.UtcNow:O}}","logFile":"{{EscapeJson(logPath)}}","rollbackAttempted":true}""");
            var tmp = resultPath + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, resultPath, overwrite: true);
        }
        catch
        {
        }
    }

    private static string EscapeJson(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
}
