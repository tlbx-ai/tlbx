using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.MidTerm.Common.Identity;

namespace Ai.Tlbx.MidTerm.Supervisor;

/// <summary>
/// Cross-platform desktop launcher integration (`tlbx open`, Start Menu / .desktop entries, and Windows tray autostart).
/// </summary>
public static partial class DesktopIntegration
{
    private const string TrayRunValueName = "tlbx Tray";

    private static readonly HttpClient ProbeClient = CreateProbeClient();

    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "Owned by the static singleton HttpClient for the process lifetime.")]
    [SuppressMessage("Usage", "IDISP014:Use a single instance of HttpClient", Justification = "Factory invoked once to initialize the static singleton ProbeClient.")]
    private static HttpClient CreateProbeClient()
    {
        var handler = new HttpClientHandler
        {
            // Local self-signed TLS cert check is for reachability only.
            ServerCertificateCustomValidationCallback = static (_, _, _, _) => true
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(1200) };
    }

    public static async Task<int> RunOpenAsync(string installRoot, Action<string> log)
    {
        DetachConsoleIfWindows();

        var url = await ResolveReachableUrlAsync().ConfigureAwait(false);
        if (url is null)
        {
            // Try starting the service or user daemon before opening.
            TryStartServiceOrDaemon(installRoot);
            var candidate = ResolveConfiguredUrl();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(6);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (await IsReachableAsync(candidate).ConfigureAwait(false))
                {
                    url = candidate;
                    break;
                }
                await Task.Delay(300).ConfigureAwait(false);
            }
            url ??= candidate;
        }

        log($"Opening {url}");
        OpenBrowserUrl(url);
        return 0;
    }

    public static string ResolveConfiguredUrl()
    {
        var settingsPath = FindActiveSettingsFile();
        var port = 2000;
        var useHttps = true;

        if (settingsPath is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(settingsPath));
                var root = doc.RootElement;
                if (TryGetPropertyCaseInsensitive(root, "port", out var portEl) &&
                    portEl.ValueKind == JsonValueKind.Number &&
                    portEl.TryGetInt32(out var configuredPort) &&
                    configuredPort is > 0 and <= 65535)
                {
                    port = configuredPort;
                }

                if (TryGetPropertyCaseInsensitive(root, "httpsEnabled", out var httpsEl) &&
                    httpsEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    useHttps = httpsEl.GetBoolean();
                }
                else if (TryGetPropertyCaseInsensitive(root, "useHttps", out var useHttpsEl) &&
                         useHttpsEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    useHttps = useHttpsEl.GetBoolean();
                }
            }
            catch
            {
            }
        }

        var scheme = useHttps ? "https" : "http";
        return string.Create(CultureInfo.InvariantCulture, $"{scheme}://localhost:{port}");
    }

    public static async Task<string?> ResolveReachableUrlAsync()
    {
        var primary = ResolveConfiguredUrl();
        if (await IsReachableAsync(primary).ConfigureAwait(false))
        {
            return primary;
        }

        var alternate = primary.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? string.Concat("http://", primary.AsSpan("https://".Length))
            : string.Concat("https://", primary.AsSpan("http://".Length));

        return await IsReachableAsync(alternate).ConfigureAwait(false) ? alternate : null;
    }

    public static async Task<(bool Running, string? Version, string Url)> ProbeStatusAsync()
    {
        var url = ResolveConfiguredUrl();
        var result = await TryFetchVersionAsync(url).ConfigureAwait(false);
        if (result is not null)
        {
            return (true, result, url);
        }

        var alternate = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? string.Concat("http://", url.AsSpan("https://".Length))
            : string.Concat("https://", url.AsSpan("http://".Length));
        var altResult = await TryFetchVersionAsync(alternate).ConfigureAwait(false);
        if (altResult is not null)
        {
            return (true, altResult, alternate);
        }

        return (false, null, url);
    }

    public static void InstallDesktopIntegration(string tlbxBinaryPath, bool isSystemMode, Action<string> log)
    {
        if (OperatingSystem.IsWindows())
        {
            TryCreateWindowsStartMenuShortcut(tlbxBinaryPath, isSystemMode, log);
            TryRegisterWindowsTrayAutostart(tlbxBinaryPath, isSystemMode, log);
        }
        else if (OperatingSystem.IsLinux())
        {
            TryCreateLinuxDesktopEntry(tlbxBinaryPath, isSystemMode, log);
        }
    }

    public static void RemoveDesktopIntegration(bool isSystemMode)
    {
        if (OperatingSystem.IsWindows())
        {
            var startMenuDirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.Programs)
            };
            foreach (var dir in startMenuDirs)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                TlbxRuntimeLayout.TryDeleteFile(Path.Combine(dir, "tlbx.lnk"));
            }

            RunQuiet("reg.exe", ["delete", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "/v", TrayRunValueName, "/f"]);
            if (isSystemMode)
            {
                RunQuiet("reg.exe", ["delete", @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run", "/v", TrayRunValueName, "/f"]);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            var userDesktop = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "share", "applications", "tlbx.desktop");
            TlbxRuntimeLayout.TryDeleteFile(userDesktop);
            if (isSystemMode)
            {
                TlbxRuntimeLayout.TryDeleteFile("/usr/local/share/applications/tlbx.desktop");
            }
        }
    }

    public static void OpenBrowserUrl(string url)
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

    public static void TryRestartServiceOrDaemon(string installRoot)
    {
        if (OperatingSystem.IsWindows())
        {
            if (RunQuiet("sc.exe", ["query", SetupInstaller.DefaultServiceName]) == 0)
            {
                RunQuiet("sc.exe", ["stop", SetupInstaller.DefaultServiceName]);
                Thread.Sleep(600);
                RunQuiet("sc.exe", ["start", SetupInstaller.DefaultServiceName]);
                return;
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            if (RunQuiet("systemctl", ["is-enabled", "tlbx.service"]) == 0)
            {
                RunQuiet("systemctl", ["restart", "tlbx.service"]);
                return;
            }
            if (RunQuiet("systemctl", ["--user", "is-enabled", "tlbx.service"]) == 0)
            {
                RunQuiet("systemctl", ["--user", "restart", "tlbx.service"]);
                return;
            }
        }

        TryStartServiceOrDaemon(installRoot);
    }

    public static void TryStartServiceOrDaemon(string installRoot)
    {
        if (OperatingSystem.IsWindows())
        {
            if (RunQuiet("sc.exe", ["start", SetupInstaller.DefaultServiceName]) == 0)
            {
                return;
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            if (RunQuiet("systemctl", ["start", "tlbx.service"]) == 0 ||
                RunQuiet("systemctl", ["--user", "start", "tlbx.service"]) == 0)
            {
                return;
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var agentPlist = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "LaunchAgents", "ai.tlbx.agent.plist");
            if (File.Exists(agentPlist))
            {
                RunQuiet("launchctl", ["load", "-w", agentPlist]);
                return;
            }
        }

        var tlbxPath = Path.Combine(installRoot, TlbxRuntimeLayout.SupervisorBinaryName);
        if (File.Exists(tlbxPath))
        {
            try
            {
                using var _ = Process.Start(new ProcessStartInfo
                {
                    FileName = tlbxPath,
                    Arguments = "run",
                    WorkingDirectory = installRoot,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
            catch
            {
            }
        }
    }

    public static void DetachConsoleIfWindows()
    {
        if (OperatingSystem.IsWindows())
        {
            try { _ = FreeConsole(); } catch { }
        }
    }

    private static void TryCreateWindowsStartMenuShortcut(string tlbxBinaryPath, bool isSystemMode, Action<string> log)
    {
        try
        {
            var programsDir = isSystemMode
                ? Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
                : Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if (string.IsNullOrWhiteSpace(programsDir))
            {
                return;
            }

            Directory.CreateDirectory(programsDir);
            var lnkPath = Path.Combine(programsDir, "tlbx.lnk");
            var escapedLnk = lnkPath.Replace("'", "''", StringComparison.Ordinal);
            var escapedExe = tlbxBinaryPath.Replace("'", "''", StringComparison.Ordinal);
            var escapedDir = (Path.GetDirectoryName(tlbxBinaryPath) ?? string.Empty).Replace("'", "''", StringComparison.Ordinal);
            var psScript =
                $"$ws = New-Object -ComObject WScript.Shell; " +
                $"$s = $ws.CreateShortcut('{escapedLnk}'); " +
                $"$s.TargetPath = '{escapedExe}'; " +
                $"$s.Arguments = 'open'; " +
                $"$s.WorkingDirectory = '{escapedDir}'; " +
                $"$s.IconLocation = '{escapedExe},0'; " +
                $"$s.WindowStyle = 7; " +
                $"$s.Description = 'Open tlbx browser control station'; " +
                $"$s.Save()";

            if (RunQuiet("powershell.exe", ["-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-Command", psScript]) == 0)
            {
                log($"  Start Menu shortcut: {lnkPath}");
            }
        }
        catch
        {
        }
    }

    private static void TryRegisterWindowsTrayAutostart(string tlbxBinaryPath, bool isSystemMode, Action<string> log)
    {
        try
        {
            // Machine-wide Run key ensures every logged-in user gets the lightweight tray icon in system installs;
            // per-user installs use HKCU.
            var runKey = isSystemMode
                ? @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run"
                : @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
            var cmd = $"\"{tlbxBinaryPath}\" tray";
            if (RunQuiet("reg.exe", ["add", runKey, "/v", TrayRunValueName, "/t", "REG_SZ", "/d", cmd, "/f"]) == 0)
            {
                log("  Windows System Tray autostart registered.");
            }

            // Launch tray immediately if running in an interactive desktop session (not Session 0 SYSTEM).
            if (Environment.UserInteractive && !string.Equals(Environment.UserName, "SYSTEM", StringComparison.OrdinalIgnoreCase))
            {
                using var _ = Process.Start(new ProcessStartInfo
                {
                    FileName = tlbxBinaryPath,
                    Arguments = "tray",
                    WorkingDirectory = Path.GetDirectoryName(tlbxBinaryPath) ?? AppContext.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
        }
        catch
        {
        }
    }

    private static void TryCreateLinuxDesktopEntry(string tlbxBinaryPath, bool isSystemMode, Action<string> log)
    {
        try
        {
            var appsDir = isSystemMode
                ? "/usr/local/share/applications"
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "applications");
            Directory.CreateDirectory(appsDir);
            var desktopPath = Path.Combine(appsDir, "tlbx.desktop");
            var content = string.Create(CultureInfo.InvariantCulture,
                $"[Desktop Entry]\nType=Application\nName=tlbx\nComment=Browser control station for terminals and AI agents\nExec=\"{tlbxBinaryPath}\" open\nTerminal=false\nCategories=Development;System;\n");
            File.WriteAllText(desktopPath, content, new UTF8Encoding(false));
            log($"  Desktop launcher: {desktopPath}");
        }
        catch
        {
        }
    }

    private static string? FindActiveSettingsFile()
    {
        var candidates = OperatingSystem.IsWindows()
            ? new[]
            {
                Path.Combine(TlbxProductIdentity.GetWindowsServiceSettingsDirectory(), "settings.json"),
                Path.Combine(TlbxProductIdentity.GetUserSettingsDirectory(), "settings.json")
            }
            : new[]
            {
                Path.Combine(TlbxProductIdentity.GetUserSettingsDirectory(), "settings.json"),
                Path.Combine(TlbxProductIdentity.UnixServiceSettingsDirectory, "settings.json")
            };

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private static async Task<bool> IsReachableAsync(string baseUrl) =>
        await TryFetchVersionAsync(baseUrl).ConfigureAwait(false) is not null;

    private static async Task<string?> TryFetchVersionAsync(string baseUrl)
    {
        try
        {
            using var resp = await ProbeClient.GetAsync($"{baseUrl}/api/version").ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (TryGetPropertyCaseInsensitive(doc.RootElement, "version", out var v) && v.ValueKind == JsonValueKind.String)
            {
                return v.GetString();
            }
            return "running";
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            using var enumerator = element.EnumerateObject();
            while (enumerator.MoveNext())
            {
                var prop = enumerator.Current;
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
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

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();
}
