using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Security.Principal;
using System.Text;
using Ai.Tlbx.Ade.Common.Identity;

namespace Ai.Tlbx.Ade.Supervisor;

public sealed record SetupRequest(
    string SourceDirectory,
    string Version,
    bool? ForceSystemMode,
    int Port,
    bool OpenBrowser,
    bool MigrateLegacy,
    string? InstallRootOverride = null,
    string? SettingsDirectoryOverride = null)
{
    internal bool KeepServiceManager { get; init; }
}

/// <summary>
/// Cross-platform compiled C# self-installer (tlbx setup / tlbx uninstall).
/// Replaces the 6,000-line PowerShell/Bash installers with one deterministic implementation.
/// </summary>
public static class SetupInstaller
{
    public const string DefaultServiceName = "tlbx";
    private static readonly HttpClient SharedHealthClient = CreateHealthClient();

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Owned by static singleton HttpClient for process lifetime.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "IDISP014:Use a single instance of HttpClient", Justification = "Factory invoked once to initialize static singleton SharedHealthClient.")]
    private static HttpClient CreateHealthClient()
    {
        var handler = new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            MaxResponseHeadersLength = 16,
            ServerCertificateCustomValidationCallback = static (_, _, _, _) => true
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
    }

    public static bool IsElevated()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        return string.Equals(Environment.UserName, "root", StringComparison.Ordinal) ||
               Environment.GetEnvironmentVariable("EUID") == "0";
    }

    public static string GetDefaultInstallRoot(bool isSystemMode)
    {
        if (OperatingSystem.IsWindows())
        {
            return isSystemMode
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), TlbxProductIdentity.ProductName)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), TlbxProductIdentity.ProductName);
        }

        if (OperatingSystem.IsMacOS())
        {
            return isSystemMode
                ? "/usr/local/lib/tlbx"
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "tlbx");
        }

        return isSystemMode
            ? "/opt/tlbx"
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "tlbx");
    }

    public static string GetDefaultSettingsDirectory(bool isSystemMode)
    {
        if (OperatingSystem.IsWindows())
        {
            return isSystemMode
                ? TlbxProductIdentity.GetWindowsServiceSettingsDirectory()
                : TlbxProductIdentity.GetUserSettingsDirectory();
        }

        return isSystemMode
            ? TlbxProductIdentity.UnixServiceSettingsDirectory
            : TlbxProductIdentity.GetUserSettingsDirectory();
    }

    public static async Task<int> RunSetupAsync(SetupRequest request, Action<string> log)
    {
        if (Console.IsOutputRedirected) Console.OutputEncoding = new UTF8Encoding(false);
        var elevated = IsElevated();
        var isSystemMode = request.ForceSystemMode ?? elevated;
        if (isSystemMode && !elevated)
        {
            log("System service mode requires administrator/root privileges. Use --user for a per-user install.");
            return 1;
        }

        var installRoot = request.InstallRootOverride ?? GetDefaultInstallRoot(isSystemMode);
        var settingsDir = request.SettingsDirectoryOverride ?? GetDefaultSettingsDirectory(isSystemMode);
        var version = TlbxRuntimeLayout.IsValidVersionToken(request.Version) ? request.Version.Trim() : "0.0.0";

        var setupLogPath = Path.Combine(settingsDir, "setup.log");
        void LogBoth(string message)
        {
            log(message);
            AppendSetupLog(setupLogPath, message);
        }

        try
        {
            Directory.CreateDirectory(installRoot);
            Directory.CreateDirectory(settingsDir);
            return await RunSetupCoreAsync(request, installRoot, settingsDir, version, isSystemMode, LogBoth).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogBoth($"SETUP FAILED: {ex}");
            return 1;
        }
    }

    private static async Task<int> RunSetupCoreAsync(
        SetupRequest request,
        string installRoot,
        string settingsDir,
        string version,
        bool isSystemMode,
        Action<string> log)
    {
        log($"Installing tlbx {version} ({(isSystemMode ? "system service" : "user mode")})");
        log($"  Install root: {installRoot}");
        log($"  Settings dir: {settingsDir}");
        log($"  Source dir:   {request.SourceDirectory}");

        var port = request.Port.ToString(CultureInfo.InvariantCulture);
        var urls = new[] { $"https://127.0.0.1:{port}", $"http://127.0.0.1:{port}" };
        if (!PortAvailable(request.Port))
        {
            if (await ProbeTlbxAsync(urls).ConfigureAwait(false) is null)
            {
                throw new IOException($"Port {port} is in use or reserved. Stop the other application or select another port.");
            }
            var legacySettings = !isSystemMode ? TlbxProductIdentity.GetLegacyUserSettingsDirectory()
                : OperatingSystem.IsWindows() ? TlbxProductIdentity.GetLegacyWindowsServiceSettingsDirectory()
                : TlbxProductIdentity.LegacyUnixServiceSettingsDirectory;
            if (!File.Exists(Path.Combine(installRoot, TlbxRuntimeLayout.SupervisorBinaryName)) &&
                !(request.MigrateLegacy && Directory.Exists(legacySettings)))
            {
                throw new IOException($"Another tlbx instance is using port {port}. Check installation scope or choose another port.");
            }
            log($"Existing tlbx/MidTerm listener on port {port}. Checking installation scope.");
        }

        // Stage before stopping any service. A missing or quarantined file, low disk
        // space or a read-only install root must leave the running version alone.
        var sourceDir = Path.GetFullPath(request.SourceDirectory);
        var sourceSupervisor = Path.Combine(sourceDir, TlbxRuntimeLayout.SupervisorBinaryName);
        var targetSupervisor = Path.Combine(installRoot, TlbxRuntimeLayout.SupervisorBinaryName);
        var versionDir = TlbxRuntimeLayout.GetVersionDirectory(installRoot, version);
        var stagingDir = Path.Combine(TlbxRuntimeLayout.GetVersionsDirectory(installRoot), $".staging-{Guid.NewGuid():N}");
        var tmpSup = $"{targetSupervisor}.new.{Guid.NewGuid():N}";
        try
        {
            Directory.CreateDirectory(stagingDir);
            foreach (var binary in new[] { TlbxRuntimeLayout.ServerBinaryName, TlbxRuntimeLayout.AgentHostBinaryName, TlbxRuntimeLayout.PtyHostBinaryName })
            {
                if (!File.Exists(Path.Combine(sourceDir, binary)))
                    throw new FileNotFoundException($"Missing {binary}. Check quarantine and download the complete package.");
            }
            CopyVersionFiles(sourceDir, stagingDir, log);
            RetryFileOperation(() => File.Copy(sourceSupervisor, tmpSup, overwrite: true), log);
            if (!OperatingSystem.IsWindows()) Require("chmod", ["+x", tmpSup]);

            if (!request.KeepServiceManager)
            {
                if (OperatingSystem.IsLinux() && !isSystemMode && request.MigrateLegacy)
                    LegacyMigration.CheckForConflictingSystemUnit();
                StopExistingRuntime(installRoot, isSystemMode, log);
            }
            if (request.MigrateLegacy)
            {
                LegacyMigration.MigrateAndCleanup(settingsDir, isSystemMode, log, preserveOriginals: true);
            }
            if (!PortAvailable(request.Port))
                throw new IOException($"Port {port} is still occupied by another instance. Stop it or select another port.");

            var oldDir = $"{versionDir}.old-{Guid.NewGuid():N}";
            if (Directory.Exists(versionDir)) RetryFileOperation(() => Directory.Move(versionDir, oldDir), log);
            try
            {
                RetryFileOperation(() => Directory.Move(stagingDir, versionDir), log);
                RetryFileOperation(() => File.Move(tmpSup, targetSupervisor, overwrite: true), log);
            }
            catch
            {
                if (Directory.Exists(versionDir)) Directory.Move(versionDir, stagingDir);
                if (Directory.Exists(oldDir)) Directory.Move(oldDir, versionDir);
                throw;
            }
            TryRemoveStaging(oldDir, log);
        }
        finally
        {
            TryRemoveStaging(stagingDir, log);
            TlbxRuntimeLayout.TryDeleteFile(tmpSup);
        }

        // Atomically point current.txt (saving previous.txt if updating).
        var currentPath = TlbxRuntimeLayout.GetCurrentPointerPath(installRoot);
        var previous = TlbxRuntimeLayout.ReadVersionPointer(currentPath);
        if (previous is not null && !string.Equals(previous, version, StringComparison.OrdinalIgnoreCase))
        {
            TlbxRuntimeLayout.AtomicWriteVersionPointer(TlbxRuntimeLayout.GetPreviousPointerPath(installRoot), previous);
        }
        TlbxRuntimeLayout.AtomicWriteVersionPointer(currentPath, version);

        // An unprivileged process launched by a system unit cannot retire that unit.
        // Its caller starts the supervisor under the original service instead.
        if (request.KeepServiceManager) return 0;

        // Register PATH / CLI shim, desktop launcher / tray, and OS service or user autostart.
        RegisterCliLink(installRoot, targetSupervisor, isSystemMode, log);
        DesktopIntegration.InstallDesktopIntegration(targetSupervisor, isSystemMode, log);
        RegisterAndStartRuntime(installRoot, targetSupervisor, settingsDir, isSystemMode, request.Port, log);

        log($"Checking tlbx readiness on port {port}...");
        var url = await WaitForHealthAsync(urls, TimeSpan.FromSeconds(45)).ConfigureAwait(false);
        if (url is null)
        {
            log($"Setup could not verify tlbx on port {port}. Check service logs, port conflicts and antivirus quarantine.");
            return 1;
        }
        log($"tlbx is running at {url}");
        SupervisorEngine.PruneOldVersions(installRoot, version, previousVersion: null, log);
        if (request.OpenBrowser)
        {
            TryOpenBrowser(url);
        }

        return 0;
    }

    public static int RunUninstall(bool purge, Action<string> log)
    {
        var isSystemMode = IsElevated();
        var installRoot = GetDefaultInstallRoot(isSystemMode);
        var settingsDir = GetDefaultSettingsDirectory(isSystemMode);

        StopAndRemoveService(isSystemMode, log);
        DesktopIntegration.RemoveDesktopIntegration(isSystemMode);

        if (Directory.Exists(installRoot))
        {
            try
            {
                Directory.Delete(installRoot, recursive: true);
                log($"Removed '{installRoot}'.");
            }
            catch (Exception ex)
            {
                log($"Could not fully remove '{installRoot}': {ex.Message}");
            }
        }

        if (purge && Directory.Exists(settingsDir))
        {
            try
            {
                Directory.Delete(settingsDir, recursive: true);
                log($"Purged settings '{settingsDir}'.");
            }
            catch (Exception ex)
            {
                log($"Could not fully purge '{settingsDir}': {ex.Message}");
            }
        }

        log("tlbx uninstalled.");
        return 0;
    }

    private static void CopyVersionFiles(string sourceDir, string destDir, Action<string> log)
    {
        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            // Supervisor lives at installRoot, not inside versions/<ver>/.
            // Skip legacy v11 bridge shims (mt/mthost/mtagenthost/mttmux) so versions/<ver>/ stays clean.
            if (string.Equals(rel, TlbxRuntimeLayout.SupervisorBinaryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rel, TlbxRuntimeLayout.LegacyServerBinaryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rel, TlbxRuntimeLayout.LegacyPtyHostBinaryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rel, TlbxRuntimeLayout.LegacyAgentHostBinaryName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(rel, TlbxRuntimeLayout.LegacyTmuxShimBinaryName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var dest = Path.Combine(destDir, rel);
            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                Directory.CreateDirectory(parent);
            }
            RetryFileOperation(() => File.Copy(file, dest, overwrite: true), log);
            if (!OperatingSystem.IsWindows() &&
                (rel.StartsWith("tlbx-", StringComparison.Ordinal) || rel.StartsWith("mt", StringComparison.Ordinal)))
            {
                Require("chmod", ["+x", dest]);
            }
        }
    }

    private static void RegisterCliLink(string installRoot, string supervisorPath, bool isSystemMode, Action<string> log)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var target = isSystemMode ? EnvironmentVariableTarget.Machine : EnvironmentVariableTarget.User;
                var currentPath = Environment.GetEnvironmentVariable("Path", target) ?? string.Empty;
                var parts = currentPath.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (!parts.Any(p => PathsEqual(p, installRoot)))
                {
                    var updated = string.IsNullOrEmpty(currentPath) ? installRoot : $"{currentPath};{installRoot}";
                    Environment.SetEnvironmentVariable("Path", updated, target);
                    log($"Added '{installRoot}' to {(isSystemMode ? "System" : "User")} PATH.");
                }
            }
            catch (Exception ex)
            {
                log($"PATH update skipped: {ex.Message}");
            }
            return;
        }

        var linkDir = isSystemMode
            ? "/usr/local/bin"
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");
        try
        {
            Directory.CreateDirectory(linkDir);
            var linkPath = Path.Combine(linkDir, TlbxRuntimeLayout.SupervisorBaseName);
            if (File.Exists(linkPath) && new FileInfo(linkPath).LinkTarget is null)
            {
                log($"Keeping existing file '{linkPath}'. Use '{supervisorPath}' directly.");
                return;
            }
            TlbxRuntimeLayout.TryDeleteFile(linkPath);
            File.CreateSymbolicLink(linkPath, supervisorPath);
            log($"Linked CLI '{linkPath}' -> '{supervisorPath}'.");
        }
        catch (Exception ex)
        {
            log($"CLI symlink skipped: {ex.Message}");
        }
    }

    private static void RegisterAndStartRuntime(
        string installRoot,
        string supervisorPath,
        string settingsDir,
        bool isSystemMode,
        int port,
        Action<string> log)
    {
        if (OperatingSystem.IsWindows())
        {
            if (isSystemMode)
            {
                var binPath = string.Create(CultureInfo.InvariantCulture,
                    $"\"{supervisorPath}\" --service --settings-dir \"{settingsDir}\" --port {port}");
                if (RunQuiet("sc.exe", ["query", DefaultServiceName]) == 0)
                {
                    Require("sc.exe", ["config", DefaultServiceName, "binPath=", binPath, "start=", "auto"]);
                }
                else
                {
                    Require("sc.exe", ["create", DefaultServiceName, "binPath=", binPath, "start=", "auto", "DisplayName=", "tlbx"]);
                }
                RunQuiet("sc.exe", ["description", DefaultServiceName, "tlbx browser-first terminal and AI coding workspace"]);
                RunQuiet("sc.exe", ["failure", DefaultServiceName, "reset=", "86400", "actions=", "restart/1000/restart/5000/restart/30000"]);
                RunQuiet("sc.exe", ["failureflag", DefaultServiceName, "1"]);
                Require("sc.exe", ["start", DefaultServiceName]);
                log($"Started Windows service '{DefaultServiceName}'.");
            }
            else
            {
                // User-mode autostart via HKCU Run + immediate detached start (zero UAC!).
                var cmd = string.Create(CultureInfo.InvariantCulture,
                    $"\"{supervisorPath}\" --settings-dir \"{settingsDir}\" --port {port}");
                Require("reg.exe", ["add", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "/v", "tlbx", "/t", "REG_SZ", "/d", cmd, "/f"]);
                StartDetached(supervisorPath, ["--settings-dir", settingsDir, "--port", port.ToString(CultureInfo.InvariantCulture)], installRoot);
                log("Registered per-user autostart and started tlbx.");
            }
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            var unitContent = string.Create(CultureInfo.InvariantCulture, $"""
                [Unit]
                Description=tlbx browser-first terminal and AI coding workspace
                After=network-online.target
                Wants=network-online.target

                [Service]
                Type=simple
                ExecStart="{UnitPath(supervisorPath)}" --settings-dir "{UnitPath(settingsDir)}" --port {port} {(isSystemMode ? "--service-mode" : "--user-mode")}
                Restart=always
                RestartSec=2

                [Install]
                WantedBy={(isSystemMode ? "multi-user.target" : "default.target")}
                """);
            if (isSystemMode)
            {
                File.WriteAllText("/etc/systemd/system/tlbx.service", unitContent, new UTF8Encoding(false));
                Require("systemctl", ["daemon-reload"]);
                Require("systemctl", ["enable", "--now", "tlbx.service"]);
                log("Enabled and started systemd service 'tlbx.service'.");
            }
            else
            {
                var userUnitDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "systemd", "user");
                Directory.CreateDirectory(userUnitDir);
                File.WriteAllText(Path.Combine(userUnitDir, "tlbx.service"), unitContent, new UTF8Encoding(false));
                if (RunQuiet("systemctl", ["--user", "daemon-reload"]) != 0 ||
                    RunQuiet("systemctl", ["--user", "enable", "--now", "tlbx.service"]) != 0)
                {
                    log("User systemd unavailable. Starting directly for this session only.");
                    StartDetached(supervisorPath, ["--settings-dir", settingsDir, "--port", port.ToString(CultureInfo.InvariantCulture)], installRoot);
                }
                log("Started per-user tlbx supervisor.");
            }
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            var label = isSystemMode ? "ai.tlbx.daemon" : "ai.tlbx.agent";
            var plistDir = isSystemMode
                ? "/Library/LaunchDaemons"
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents");
            Directory.CreateDirectory(plistDir);
            var plistPath = Path.Combine(plistDir, $"{label}.plist");
            var plist = string.Create(CultureInfo.InvariantCulture, $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0">
                <dict>
                  <key>Label</key><string>{label}</string>
                  <key>ProgramArguments</key>
                  <array>
                    <string>{SecurityElement.Escape(supervisorPath)}</string>
                    <string>--settings-dir</string>
                    <string>{SecurityElement.Escape(settingsDir)}</string>
                    <string>{(isSystemMode ? "--service-mode" : "--user-mode")}</string>
                    <string>--port</string>
                    <string>{port}</string>
                  </array>
                  <key>RunAtLoad</key><true/>
                  <key>KeepAlive</key><true/>
                </dict>
                </plist>
                """);
            File.WriteAllText(plistPath, plist, new UTF8Encoding(false));
            Require("launchctl", ["load", "-w", plistPath]);
            log($"Loaded launchd service '{label}'.");
        }
    }

    private static void StopAndRemoveService(bool isSystemMode, Action<string> log)
    {
        if (OperatingSystem.IsWindows())
        {
            if (isSystemMode)
            {
                RunQuiet("sc.exe", ["stop", DefaultServiceName]);
                Thread.Sleep(1500);
                RunQuiet("sc.exe", ["delete", DefaultServiceName]);
            }
            RunQuiet("reg.exe", ["delete", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "/v", "tlbx", "/f"]);
            log("Stopped and unregistered tlbx service/autostart.");
        }
        else if (OperatingSystem.IsLinux())
        {
            if (isSystemMode)
            {
                RunQuiet("systemctl", ["disable", "--now", "tlbx.service"]);
                TlbxRuntimeLayout.TryDeleteFile("/etc/systemd/system/tlbx.service");
                RunQuiet("systemctl", ["daemon-reload"]);
            }
            else
            {
                RunQuiet("systemctl", ["--user", "disable", "--now", "tlbx.service"]);
                var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "systemd", "user", "tlbx.service");
                TlbxRuntimeLayout.TryDeleteFile(p);
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var plist = isSystemMode
                ? "/Library/LaunchDaemons/ai.tlbx.daemon.plist"
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", "ai.tlbx.agent.plist");
            if (File.Exists(plist))
            {
                RunQuiet("launchctl", ["unload", "-w", plist]);
                TlbxRuntimeLayout.TryDeleteFile(plist);
            }
        }
    }

    private static void StartDetached(string fileName, string[] args, string workingDirectory)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        using var _ = Process.Start(psi);
    }

    private static void StopRunningBinariesInRoot(string installRoot, Action<string> log)
    {
        var currentPid = Environment.ProcessId;
        var rootPrefix = Path.GetFullPath(installRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var procName in new[] { TlbxRuntimeLayout.SupervisorBaseName, TlbxRuntimeLayout.ServerBaseName })
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(procName))
                {
                    using (proc)
                    {
                        if (proc.Id == currentPid) continue;
                        try
                        {
                            var path = proc.MainModule?.FileName;
                            if (!string.IsNullOrWhiteSpace(path) &&
                                path.StartsWith(rootPrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                            {
                                log(string.Create(CultureInfo.InvariantCulture, $"Stopping existing {procName} process (PID {proc.Id}) before binary update..."));
                                proc.Kill(entireProcessTree: false);
                                proc.WaitForExit(3000);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static string UnitPath(string path) => path
        .Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
        .Replace("%", "%%", StringComparison.Ordinal).Replace("$", "$$", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal);

    private static void TryRemoveStaging(string path, Action<string> log)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) { log($"Cleanup skipped for {path}: {ex.Message}"); }
    }

    private static void RetryFileOperation(Action operation, Action<string> log)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { operation(); return; }
            catch (Exception ex) when (attempt < 6 && ex is IOException or UnauthorizedAccessException && ex is not FileNotFoundException)
            {
                log($"Waiting for file locks ({attempt.ToString(CultureInfo.InvariantCulture)}/5): {ex.Message}");
                Thread.Sleep(attempt * 500);
            }
        }
    }

    private static void StopExistingRuntime(string root, bool system, Action<string> log)
    {
        if (OperatingSystem.IsWindows() && system)
        {
            log("Waiting for the tlbx service to stop...");
            var timer = Stopwatch.StartNew();
            while (true)
            {
                // sc query prints a locale-independent numeric STATE before the localized label.
                var result = RunQuiet("sc.exe", ["query", DefaultServiceName], out var output);
                if (result == 1060) break; // ERROR_SERVICE_DOES_NOT_EXIST
                if (result != 0) throw new IOException($"Cannot query tlbx service: {output}");
                var state = output.Split('\n').Where(line => line.Contains(':', StringComparison.Ordinal))
                    .Skip(2).FirstOrDefault()?.Split(':').Last().Trim().Split(' ')[0];
                if (state == "1") break;
                if (state is not ("2" or "3" or "4" or "5" or "6" or "7"))
                    throw new IOException($"Unexpected service status: {output}");
                if (timer.Elapsed > TimeSpan.FromSeconds(45))
                    throw new IOException($"Service did not stop. Check sc.exe query tlbx and Event Viewer. {output}");
                if (state is "4" or "7")
                {
                    var stop = RunQuiet("sc.exe", ["stop", DefaultServiceName], out var error);
                    if (stop is not (0 or 1061 or 1062)) throw new IOException($"Cannot stop tlbx: {error}");
                }
                Thread.Sleep(500);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            if (system && !Directory.Exists("/run/systemd/system"))
                throw new IOException("Systemd is unavailable. Use --user or enable systemd.");
            var unit = system ? "/etc/systemd/system/tlbx.service" :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config/systemd/user/tlbx.service");
            if (File.Exists(unit))
            {
                if (system) Require("systemctl", ["stop", "tlbx.service"]);
                else RunQuiet("systemctl", ["--user", "stop", "tlbx.service"]);
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var plist = system ? "/Library/LaunchDaemons/ai.tlbx.daemon.plist" :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/LaunchAgents/ai.tlbx.agent.plist");
            if (File.Exists(plist)) RunQuiet("launchctl", ["unload", plist]);
        }
        StopRunningBinariesInRoot(root, log);
    }

    private static bool PortAvailable(int port)
    {
        using var listener = TcpListener.Create(port);
        try
        {
            if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
            listener.Start();
            return true;
        }
        catch (SocketException) { return false; }
    }

    private static async Task<string?> ProbeTlbxAsync(string[] urls)
    {
        foreach (var url in urls)
        {
            try
            {
                using var response = await SharedHealthClient.GetAsync($"{url}/api/version", HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                // Authenticated installs reject anonymous requests. A generic 200 (including a captive portal) is not readiness.
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.ServiceUnavailable &&
                    response.Headers.TryGetValues("X-MidTerm-Auth-Required", out var values) && values.Contains("true", StringComparer.OrdinalIgnoreCase))
                    return url;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        }
        return null;
    }

    private static async Task<string?> WaitForHealthAsync(string[] urls, TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < timeout)
        {
            var url = await ProbeTlbxAsync(urls).ConfigureAwait(false);
            if (url is not null) return url;
            await Task.Delay(400).ConfigureAwait(false);
        }
        return null;
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var _ = Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS())
            {
                using var _ = Process.Start("open", url);
            }
            else
            {
                using var _ = Process.Start("xdg-open", url);
            }
        }
        catch
        {
        }
    }

    private static void AppendSetupLog(string logPath, string message)
    {
        var line = string.Create(CultureInfo.InvariantCulture, $"[{DateTimeOffset.UtcNow:O}] {message}{Environment.NewLine}");
        try
        {
            File.AppendAllText(logPath, line, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Console output is retained by the bootstrapper. Do not write to a shared temp filename.
        }
    }

    private static bool PathsEqual(string a, string b)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            comparison);
    }

    private static void Require(string fileName, string[] args)
    {
        var code = RunQuiet(fileName, args, out var output);
        if (code != 0) throw new IOException($"{fileName} {args[0]} failed ({code.ToString(CultureInfo.InvariantCulture)}): {output}");
    }

    private static int RunQuiet(string fileName, string[] args) => RunQuiet(fileName, args, out _);

    internal static int RunQuiet(string fileName, string[] args, out string output)
    {
        output = string.Empty;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, fileName) : fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
            using var proc = Process.Start(psi);
            if (proc is null) return -1;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(30_000))
            {
                proc.Kill();
                output = "Timed out after 30 seconds";
                return -1;
            }
            if (Task.WaitAll([stdout, stderr], 2000))
                output = (stdout.Result + stderr.Result).Trim();
            return proc.ExitCode;
        }
        catch (Exception ex)
        {
            output = ex.Message;
            return -1;
        }
    }
}
