using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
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
    string? SettingsDirectoryOverride = null);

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
        var elevated = IsElevated();
        var isSystemMode = request.ForceSystemMode ?? elevated;
        if (isSystemMode && !elevated)
        {
            log("System service mode requires administrator/root privileges; falling back to per-user mode.");
            isSystemMode = false;
        }

        var installRoot = request.InstallRootOverride ?? GetDefaultInstallRoot(isSystemMode);
        var settingsDir = request.SettingsDirectoryOverride ?? GetDefaultSettingsDirectory(isSystemMode);
        var version = TlbxRuntimeLayout.IsValidVersionToken(request.Version) ? request.Version.Trim() : "0.0.0";

        Directory.CreateDirectory(installRoot);
        Directory.CreateDirectory(settingsDir);

        var setupLogPath = Path.Combine(settingsDir, "setup.log");
        void LogBoth(string message)
        {
            log(message);
            AppendSetupLog(setupLogPath, message);
        }

        try
        {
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

        // 1. Migrate & clean legacy MidTerm installations safely before starting.
        if (request.MigrateLegacy)
        {
            var report = LegacyMigration.MigrateAndCleanup(settingsDir, isSystemMode, log);
            if (report.CopiedFiles > 0 || report.RemovedLegacyPaths > 0)
            {
                log(string.Create(CultureInfo.InvariantCulture,
                    $"Legacy cleanup complete: migrated {report.CopiedFiles} file(s), removed {report.RemovedLegacyPaths} legacy item(s)."));
            }
        }

        // 2. Stop any existing tlbx service/server processes rooted in installRoot before replacing files
        if (OperatingSystem.IsWindows())
        {
            if (isSystemMode && RunQuiet("sc.exe", ["query", DefaultServiceName]) == 0)
            {
                log($"Stopping existing Windows service '{DefaultServiceName}' before updating binaries...");
                RunQuiet("sc.exe", ["stop", DefaultServiceName]);
                Thread.Sleep(1500);
            }
            StopRunningBinariesInRoot(installRoot, log);
            if (isSystemMode)
            {
                var userRoot = GetDefaultInstallRoot(isSystemMode: false);
                if (!PathsEqual(userRoot, installRoot) && Directory.Exists(userRoot))
                {
                    StopRunningBinariesInRoot(userRoot, log);
                }
            }
        }

        // 3. Stage versioned runtime binaries into <installRoot>/versions/<version>/
        var versionDir = TlbxRuntimeLayout.GetVersionDirectory(installRoot, version);
        var stagingDir = Path.Combine(TlbxRuntimeLayout.GetVersionsDirectory(installRoot), $".staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        var sanitizedSource = request.SourceDirectory.Trim().Trim('"');
        var sourceDir = Path.GetFullPath(sanitizedSource);
        CopyVersionFiles(sourceDir, stagingDir);

        if (Directory.Exists(versionDir))
        {
            var oldDir = $"{versionDir}.old-{Guid.NewGuid():N}";
            Directory.Move(versionDir, oldDir);
            Directory.Move(stagingDir, versionDir);
            try { Directory.Delete(oldDir, recursive: true); } catch { }
        }
        else
        {
            Directory.Move(stagingDir, versionDir);
        }

        // 4. Install/update the supervisor binary (<installRoot>/tlbx(.exe))
        var targetSupervisor = Path.Combine(installRoot, TlbxRuntimeLayout.SupervisorBinaryName);
        var sourceSupervisor = Path.Combine(sourceDir, TlbxRuntimeLayout.SupervisorBinaryName);
        if (!File.Exists(sourceSupervisor))
        {
            sourceSupervisor = Environment.ProcessPath ?? string.Empty;
        }
        if (File.Exists(sourceSupervisor) && !PathsEqual(sourceSupervisor, targetSupervisor))
        {
            var tmpSup = $"{targetSupervisor}.new.{Guid.NewGuid():N}";
            File.Copy(sourceSupervisor, tmpSup, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                RunQuiet("chmod", ["+x", tmpSup]);
            }
            File.Move(tmpSup, targetSupervisor, overwrite: true);
        }

        // 4. Atomically point current.txt (saving previous.txt if updating).
        var currentPath = TlbxRuntimeLayout.GetCurrentPointerPath(installRoot);
        var previous = TlbxRuntimeLayout.ReadVersionPointer(currentPath);
        if (previous is not null && !string.Equals(previous, version, StringComparison.OrdinalIgnoreCase))
        {
            TlbxRuntimeLayout.AtomicWriteVersionPointer(TlbxRuntimeLayout.GetPreviousPointerPath(installRoot), previous);
        }
        TlbxRuntimeLayout.AtomicWriteVersionPointer(currentPath, version);

        // 5. Register PATH / CLI shim, desktop launcher / tray, and OS service or user autostart.
        RegisterCliLink(installRoot, targetSupervisor, isSystemMode, log);
        DesktopIntegration.InstallDesktopIntegration(targetSupervisor, isSystemMode, log);
        RegisterAndStartRuntime(installRoot, targetSupervisor, settingsDir, isSystemMode, request.Port, log);

        // 6. Wait briefly for HTTP/HTTPS readiness and open browser.
        var httpsUrl = string.Create(CultureInfo.InvariantCulture, $"https://127.0.0.1:{request.Port}");
        var httpUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{request.Port}");
        var readyUrl = await WaitForHealthAsync([httpsUrl, httpUrl], TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        var url = readyUrl ?? httpsUrl;
        log(readyUrl is not null
            ? $"tlbx is running at {url}"
            : $"tlbx installed. Start or check status at {url}");

        if (request.OpenBrowser && readyUrl is not null)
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

    private static void CopyVersionFiles(string sourceDir, string destDir)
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
            File.Copy(file, dest, overwrite: true);
            if (!OperatingSystem.IsWindows() &&
                (rel.StartsWith("tlbx-", StringComparison.Ordinal) || rel.StartsWith("mt", StringComparison.Ordinal)))
            {
                RunQuiet("chmod", ["+x", dest]);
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
                    RunQuiet("sc.exe", ["stop", DefaultServiceName]);
                    Thread.Sleep(1500);
                    RunQuiet("sc.exe", ["config", DefaultServiceName, "binPath=", binPath, "start=", "auto"]);
                }
                else
                {
                    RunQuiet("sc.exe", ["create", DefaultServiceName, "binPath=", binPath, "start=", "auto", "DisplayName=", "tlbx"]);
                }
                RunQuiet("sc.exe", ["description", DefaultServiceName, "tlbx browser-first terminal and AI coding workspace"]);
                RunQuiet("sc.exe", ["failure", DefaultServiceName, "reset=", "86400", "actions=", "restart/1000/restart/5000/restart/30000"]);
                RunQuiet("sc.exe", ["failureflag", DefaultServiceName, "1"]);
                RunQuiet("sc.exe", ["start", DefaultServiceName]);
                log($"Started Windows service '{DefaultServiceName}'.");
            }
            else
            {
                // User-mode autostart via HKCU Run + immediate detached start (zero UAC!).
                var cmd = string.Create(CultureInfo.InvariantCulture,
                    $"\"{supervisorPath}\" --settings-dir \"{settingsDir}\" --port {port}");
                RunQuiet("reg.exe", ["add", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "/v", "tlbx", "/t", "REG_SZ", "/d", cmd, "/f"]);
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
                ExecStart="{supervisorPath}" --settings-dir "{settingsDir}" --port {port}
                Restart=always
                RestartSec=2

                [Install]
                WantedBy={(isSystemMode ? "multi-user.target" : "default.target")}
                """);
            if (isSystemMode)
            {
                File.WriteAllText("/etc/systemd/system/tlbx.service", unitContent, new UTF8Encoding(false));
                RunQuiet("systemctl", ["daemon-reload"]);
                RunQuiet("systemctl", ["enable", "--now", "tlbx.service"]);
                log("Enabled and started systemd service 'tlbx.service'.");
            }
            else
            {
                var userUnitDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "systemd", "user");
                Directory.CreateDirectory(userUnitDir);
                File.WriteAllText(Path.Combine(userUnitDir, "tlbx.service"), unitContent, new UTF8Encoding(false));
                RunQuiet("systemctl", ["--user", "daemon-reload"]);
                if (RunQuiet("systemctl", ["--user", "enable", "--now", "tlbx.service"]) != 0)
                {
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
                    <string>{supervisorPath}</string>
                    <string>--settings-dir</string>
                    <string>{settingsDir}</string>
                    <string>--port</string>
                    <string>{port}</string>
                  </array>
                  <key>RunAtLoad</key><true/>
                  <key>KeepAlive</key><true/>
                </dict>
                </plist>
                """);
            File.WriteAllText(plistPath, plist, new UTF8Encoding(false));
            RunQuiet("launchctl", ["unload", "-w", plistPath]);
            RunQuiet("launchctl", ["load", "-w", plistPath]);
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
                                path.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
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

    private static async Task<string?> WaitForHealthAsync(string[] baseUrls, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            foreach (var baseUrl in baseUrls)
            {
                try
                {
                    using var resp = await SharedHealthClient.GetAsync($"{baseUrl}/api/version").ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode)
                    {
                        return baseUrl;
                    }
                }
                catch
                {
                }
            }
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
        catch
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "tlbx-setup.log"), line, new UTF8Encoding(false));
            }
            catch
            {
            }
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

    private static int RunQuiet(string fileName, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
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
            proc.WaitForExit(15_000);
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }
}
