using System.Diagnostics;
using System.Globalization;
using System.Text;
using Ai.Tlbx.Ade.Common.Identity;

namespace Ai.Tlbx.Ade.Supervisor;

public sealed record MigrationReport(
    bool MigratedSettings,
    int CopiedFiles,
    int RemovedLegacyPaths,
    List<string> Actions);

/// <summary>
/// Safely migrates user data from legacy MidTerm layouts into the clean tlbx layout
/// (copy + verify first, delete old clutter/logs/services afterward).
/// </summary>
public static class LegacyMigration
{
    private static readonly string[] PreservedFileNames =
    [
        "settings.json",
        "secrets.bin",
        "secrets.json",
        "history.json",
        "conversation-index.json",
        "connect.keys.v2",
        "bookmarks.json",
        "layout.json",
        "spaces.json",
        "tlbx.pem",
        "midterm.pem",
        "tlbx.dpapi",
        "midterm.dpapi"
    ];

    private static readonly string[] PreservedDirectoryNames =
    [
        "keys",
        "boards",
        "certificates",
        "backgrounds",
        "action-graphs"
    ];

    public static MigrationReport MigrateAndCleanup(
        string targetSettingsDir,
        bool isSystemMode,
        Action<string> log,
        IReadOnlyList<string>? explicitLegacySettingsDirs = null,
        IReadOnlyList<string>? explicitLegacyInstallDirs = null,
        string? tempDirectory = null,
        bool preserveOriginals = false)
    {
        var actions = new List<string>();
        var copiedFiles = 0;
        var removedPaths = 0;
        var migratedSettings = false;

        Directory.CreateDirectory(targetSettingsDir);

        var legacySettingsDirs = explicitLegacySettingsDirs ?? GetDefaultLegacySettingsDirectories(isSystemMode);
        var legacyInstallDirs = explicitLegacyInstallDirs ?? GetDefaultLegacyInstallDirectories(isSystemMode);

        // 1. Stop legacy services before touching files (only when using real system defaults).
        if (explicitLegacyInstallDirs is null && explicitLegacySettingsDirs is null)
        {
            StopAndRemoveLegacyServices(isSystemMode, actions, log);
        }

        // 2. Copy & verify preserved state from legacy settings dirs into targetSettingsDir.
        foreach (var legacyDir in legacySettingsDirs)
        {
            if (string.IsNullOrWhiteSpace(legacyDir) ||
                !Directory.Exists(legacyDir) ||
                PathsEqual(legacyDir, targetSettingsDir))
            {
                continue;
            }

            log($"Migrating preserved state from '{legacyDir}' to '{targetSettingsDir}'...");
            var copiedFromDir = 0;

            foreach (var fileName in PreservedFileNames)
            {
                var src = Path.Combine(legacyDir, fileName);
                if (!File.Exists(src))
                {
                    continue;
                }

                var destName = string.Equals(fileName, TlbxProductIdentity.LegacyCertificateFileName, StringComparison.OrdinalIgnoreCase)
                    ? TlbxProductIdentity.CertificateFileName
                    : string.Equals(fileName, "midterm.dpapi", StringComparison.OrdinalIgnoreCase)
                        ? "tlbx.dpapi"
                        : fileName;
                var dest = Path.Combine(targetSettingsDir, destName);
                if (File.Exists(dest))
                {
                    continue;
                }

                File.Copy(src, dest, overwrite: false);
                if (new FileInfo(dest).Length != new FileInfo(src).Length)
                {
                    throw new IOException($"Migration verification failed for '{src}' -> '{dest}'.");
                }

                copiedFiles++;
                copiedFromDir++;
                migratedSettings = true;
                actions.Add($"migrated file: {src} -> {dest}");
            }

            foreach (var dirName in PreservedDirectoryNames)
            {
                var srcDir = Path.Combine(legacyDir, dirName);
                if (!Directory.Exists(srcDir))
                {
                    continue;
                }

                var destDir = Path.Combine(targetSettingsDir, dirName);
                var count = CopyDirectoryMissingFiles(srcDir, destDir);
                if (count > 0)
                {
                    copiedFiles += count;
                    copiedFromDir += count;
                    migratedSettings = true;
                    actions.Add(string.Create(CultureInfo.InvariantCulture, $"migrated dir: {srcDir} -> {destDir} ({count} files)"));
                }
            }

            // Only delete the legacy settings directory after verification succeeded.
            if (!preserveOriginals && TryDeleteDirectory(legacyDir))
            {
                removedPaths++;
                actions.Add($"removed legacy settings dir: {legacyDir}");
                log(string.Create(CultureInfo.InvariantCulture, $"Cleaned up legacy settings directory '{legacyDir}' (migrated {copiedFromDir} files)."));
            }
        }

        // Setup copies only selected files. Conflicting files, vault keys and unrecognized
        // state must survive even if the new version fails to start.
        if (preserveOriginals) return new MigrationReport(migratedSettings, copiedFiles, removedPaths, actions);

        // 3. Remove legacy binary directories (C:\Program Files\MidTerm, /opt/midterm, etc.).
        foreach (var legacyInstallDir in legacyInstallDirs)
        {
            if (string.IsNullOrWhiteSpace(legacyInstallDir) || !Directory.Exists(legacyInstallDir))
            {
                continue;
            }

            if (TryDeleteDirectory(legacyInstallDir))
            {
                removedPaths++;
                actions.Add($"removed legacy install dir: {legacyInstallDir}");
                log($"Removed legacy install directory '{legacyInstallDir}'.");
            }
        }

        // 4. Clean legacy clutter files in temp and targetSettingsDir (mt-update-*.ps1, *.bak, *.mcp-*.old, old update.log).
        removedPaths += CleanTempUpdateScripts(tempDirectory ?? Path.GetTempPath(), actions);
        removedPaths += CleanClutterFiles(targetSettingsDir, actions);

        WriteMigrationLog(targetSettingsDir, actions);
        return new MigrationReport(migratedSettings, copiedFiles, removedPaths, actions);
    }

    private static IReadOnlyList<string> GetDefaultLegacySettingsDirectories(bool isSystemMode)
    {
        if (OperatingSystem.IsWindows())
        {
            var list = new List<string>();
            if (isSystemMode)
            {
                list.Add(TlbxProductIdentity.GetLegacyWindowsServiceSettingsDirectory());
                return list;
            }
            list.Add(TlbxProductIdentity.GetLegacyUserSettingsDirectory());
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appData))
            {
                list.Add(Path.Combine(appData, TlbxProductIdentity.LegacyProductName));
            }
            return list;
        }

        var unix = new List<string>();
        if (isSystemMode)
        {
            unix.Add(TlbxProductIdentity.LegacyUnixServiceSettingsDirectory);
            unix.Add("/var/lib/midterm");
            return unix;
        }
        unix.Add(TlbxProductIdentity.GetLegacyUserSettingsDirectory());
        return unix;
    }

    private static IReadOnlyList<string> GetDefaultLegacyInstallDirectories(bool isSystemMode)
    {
        if (OperatingSystem.IsWindows())
        {
            var list = new List<string>();
            if (isSystemMode)
            {
                var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrWhiteSpace(pf))
                {
                    list.Add(Path.Combine(pf, TlbxProductIdentity.LegacyProductName));
                }
            }
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                list.Add(Path.Combine(localAppData, TlbxProductIdentity.LegacyProductName));
            }
            return list;
        }

        var unix = new List<string>();
        if (isSystemMode)
        {
            unix.Add("/opt/midterm");
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            unix.Add(Path.Combine(home, ".local", "share", "midterm"));
        }
        return unix;
    }

    internal static readonly string[] LegacyUnits = ["MidTerm.service", "midterm.service", "MidTermHost.service", "midterm-host.service"];

    internal static void CheckForConflictingSystemUnit()
    {
        foreach (var unit in LegacyUnits)
        {
            if (!File.Exists(Path.Combine("/etc/systemd/system", unit))) continue;
            if (SetupInstaller.RunQuiet("systemctl", ["show", unit, "-p", "User", "--value"], out var owner) != 0 ||
                !string.Equals(owner, Environment.UserName, StringComparison.Ordinal)) continue;
            if (SetupInstaller.RunQuiet("systemctl", ["is-active", "--quiet", unit], out _) == 0 ||
                SetupInstaller.RunQuiet("systemctl", ["is-enabled", "--quiet", unit], out _) == 0)
                throw new IOException($"The system unit {unit} runs as {owner}. Stop it before user setup: sudo systemctl disable --now {unit}");
        }
    }

    private static void StopAndRemoveLegacyServices(bool isSystemMode, List<string> actions, Action<string> log)
    {
        if (OperatingSystem.IsWindows() && isSystemMode)
        {
            foreach (var name in new[] { "MidTerm", "MidTermHost" })
            {
                if (RunQuiet("sc.exe", ["query", name]) == 0)
                {
                    log($"Stopping and removing legacy Windows service '{name}'...");
                    RunQuiet("sc.exe", ["stop", name]);
                    Thread.Sleep(2000);
                    RunQuiet("sc.exe", ["delete", name]);
                    actions.Add($"removed legacy service: {name}");
                }
            }
            StopLegacyWindowsProcesses(actions, log);
        }
        else if (OperatingSystem.IsLinux())
        {
            var unitRoot = isSystemMode ? "/etc/systemd/system" :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config/systemd/user");
            foreach (var unit in LegacyUnits)
            {
                var unitPath = Path.Combine(unitRoot, unit);
                if (!File.Exists(unitPath)) continue;
                string[] scope = isSystemMode ? [] : ["--user"];
                if (SetupInstaller.RunQuiet("systemctl", [.. scope, "--no-ask-password", "disable", "--now", unit], out var error) != 0)
                    throw new IOException($"Could not disable {unit}: {error}");
                // Keep the disabled unit file for recovery if the new service cannot start.
                actions.Add($"disabled legacy systemd unit: {unit}");
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var plistDirs = isSystemMode
                ? new[] { "/Library/LaunchDaemons" }
                : new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents") };
            foreach (var dir in plistDirs)
            {
                var plist = Path.Combine(dir, "ai.tlbx.midterm.plist");
                if (File.Exists(plist))
                {
                    RunQuiet("launchctl", ["unload", "-w", plist]);
                    TlbxRuntimeLayout.TryDeleteFile(plist);
                    actions.Add($"removed legacy launchd plist: {plist}");
                }
            }
        }
    }

    private static void StopLegacyWindowsProcesses(List<string> actions, Action<string> log)
    {
        var legacyInstallPrefix = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), TlbxProductIdentity.LegacyProductName);
        foreach (var procName in new[] { "mt", "mthost", "mtagenthost" })
        {
            try
            {
                foreach (var proc in Process.GetProcessesByName(procName))
                {
                    using (proc)
                    {
                        try
                        {
                            var path = proc.MainModule?.FileName;
                            if (!string.IsNullOrWhiteSpace(path) &&
                                path.StartsWith(legacyInstallPrefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            {
                                log(string.Create(CultureInfo.InvariantCulture, $"Stopping lingering legacy process {procName} (PID {proc.Id})..."));
                                proc.Kill(entireProcessTree: true);
                                proc.WaitForExit(3000);
                                actions.Add(string.Create(CultureInfo.InvariantCulture, $"stopped legacy process: {procName} ({proc.Id})"));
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

    private static int CopyDirectoryMissingFiles(string sourceDir, string destDir)
    {
        var copied = 0;
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(sourceDir, file);
            var fileName = Path.GetFileName(rel);
            if (string.Equals(fileName, "midterm.dpapi", StringComparison.OrdinalIgnoreCase))
            {
                var relDir = Path.GetDirectoryName(rel);
                rel = string.IsNullOrEmpty(relDir) ? "tlbx.dpapi" : Path.Combine(relDir, "tlbx.dpapi");
            }
            else if (string.Equals(fileName, "midterm.key.enc", StringComparison.OrdinalIgnoreCase))
            {
                var relDir = Path.GetDirectoryName(rel);
                rel = string.IsNullOrEmpty(relDir) ? "tlbx.key.enc" : Path.Combine(relDir, "tlbx.key.enc");
            }
            var dest = Path.Combine(destDir, rel);
            var parent = Path.GetDirectoryName(dest);
            if (!string.IsNullOrWhiteSpace(parent))
            {
                Directory.CreateDirectory(parent);
            }
            if (File.Exists(dest))
            {
                continue;
            }
            File.Copy(file, dest, overwrite: false);
            copied++;
        }
        return copied;
    }

    private static int CleanTempUpdateScripts(string tempDir, List<string> actions)
    {
        var removed = 0;
        if (!Directory.Exists(tempDir))
        {
            return 0;
        }

        foreach (var pattern in new[] { "mt-update-*.ps1", "mt-update-*.sh", "midterm-update-*.ps1", "midterm-update-*.sh" })
        {
            try
            {
                foreach (var file in Directory.GetFiles(tempDir, pattern))
                {
                    TlbxRuntimeLayout.TryDeleteFile(file);
                    if (!File.Exists(file))
                    {
                        removed++;
                        actions.Add($"removed temp update script: {file}");
                    }
                }
            }
            catch
            {
            }
        }
        foreach (var dirPattern in new[] { "mt-update-*", "midterm-update-*", "mt-preflight-*" })
        {
            try
            {
                foreach (var dir in Directory.GetDirectories(tempDir, dirPattern))
                {
                    if (TryDeleteDirectory(dir))
                    {
                        removed++;
                        actions.Add($"removed temp update dir: {dir}");
                    }
                }
            }
            catch
            {
            }
        }
        return removed;
    }

    private static int CleanClutterFiles(string directory, List<string> actions)
    {
        var removed = 0;
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        foreach (var pattern in new[] { "*.bak", "*.mcp-*.old", "update.log.old" })
        {
            try
            {
                foreach (var file in Directory.GetFiles(directory, pattern))
                {
                    TlbxRuntimeLayout.TryDeleteFile(file);
                    if (!File.Exists(file))
                    {
                        removed++;
                        actions.Add($"removed clutter: {file}");
                    }
                }
            }
            catch
            {
            }
        }
        return removed;
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            return !Directory.Exists(path);
        }
        catch
        {
            return false;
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
            proc.WaitForExit(10_000);
            return proc.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    private static void WriteMigrationLog(string settingsDir, List<string> actions)
    {
        if (actions.Count == 0)
        {
            return;
        }
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"[{DateTimeOffset.UtcNow:O}] tlbx migration & cleanup:"));
            foreach (var action in actions)
            {
                sb.AppendLine("  - " + action);
            }
            File.AppendAllText(Path.Combine(settingsDir, "migration.log"), sb.ToString(), new UTF8Encoding(false));
        }
        catch
        {
        }
    }
}
