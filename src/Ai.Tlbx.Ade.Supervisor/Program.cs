using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Identity;
using Ai.Tlbx.Ade.Supervisor;

var installRoot = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;

if (args.Length > 0 && string.Equals(args[0], LegacyBridgeTrampoline.MigrateFlag, StringComparison.OrdinalIgnoreCase))
{
    var legacyDir = ExtractOptionValue(args, "--legacy-dir");
    return await LegacyBridgeTrampoline.RunBridgeMigrationAsync(legacyDir, LegacyBridgeTrampoline.ReadPort(args)).ConfigureAwait(false);
}

if (LegacyBridgeTrampoline.IsInvokedAsLegacyMt())
{
    return await LegacyBridgeTrampoline.HandleLegacyMtInvocationAsync(args).ConfigureAwait(false);
}

if (args.Length > 0)
{
    var cmd = args[0];
    if (string.Equals(cmd, "setup", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(cmd, "install", StringComparison.OrdinalIgnoreCase))
    {
        if (HasHelpFlag(args[1..]))
        {
            PrintHelp();
            return 0;
        }
        return await RunSetupCommandAsync(installRoot, args[1..]).ConfigureAwait(false);
    }

    if (string.Equals(cmd, "uninstall", StringComparison.OrdinalIgnoreCase))
    {
        if (HasHelpFlag(args[1..]))
        {
            Console.WriteLine("""
                Usage: tlbx uninstall [--purge]

                Stops and removes the tlbx service/autostart and installed binaries.
                  --purge    Also delete settings, certificates, and saved history.
                """);
            return 0;
        }
        var purge = args.Any(a => string.Equals(a, "--purge", StringComparison.OrdinalIgnoreCase));
        return SetupInstaller.RunUninstall(purge, Console.WriteLine);
    }

    if (string.Equals(cmd, "open", StringComparison.OrdinalIgnoreCase))
    {
        return await DesktopIntegration.RunOpenAsync(installRoot, Console.WriteLine).ConfigureAwait(false);
    }

    if (string.Equals(cmd, "tray", StringComparison.OrdinalIgnoreCase))
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsTrayHost.Run(installRoot);
        }
        Console.Error.WriteLine("`tlbx tray` is only supported on Windows (macOS uses tlbx.app in the Menu Bar).");
        return 1;
    }

    if (string.Equals(cmd, "status", StringComparison.OrdinalIgnoreCase))
    {
        var (ver, bin) = SupervisorEngine.ResolveActiveTarget(installRoot);
        Console.WriteLine($"installRoot: {installRoot}");
        Console.WriteLine($"activeVersion: {ver ?? "(flat)"}");
        Console.WriteLine($"serverBinary: {bin ?? "(missing)"}");
        return bin is null ? 1 : 0;
    }

    if (string.Equals(cmd, "--help", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(cmd, "-h", StringComparison.OrdinalIgnoreCase))
    {
        PrintHelp();
        return 0;
    }

    // Subcommands like `tlbx mcp`, `tlbx --version`, `tlbx --preflight-startup` pass straight through to tlbx-server.
    if (!string.Equals(cmd, "run", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(cmd, "--service", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(cmd, "--settings-dir", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(cmd, "--port", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(cmd, "--bind", StringComparison.OrdinalIgnoreCase))
    {
        return await ForwardCliToServerAsync(installRoot, args).ConfigureAwait(false);
    }
}

var isServiceFlag = args.Any(a => string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase));
var settingsDir = ExtractOptionValue(args, "--settings-dir")
    ?? SetupInstaller.GetDefaultSettingsDirectory(isServiceFlag || SetupInstaller.IsElevated());
var forwarded = args.Where(a =>
    !string.Equals(a, "run", StringComparison.OrdinalIgnoreCase) &&
    !string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase)).ToArray();

var engine = new SupervisorEngine(SupervisorOptions.CreateDefault(installRoot, settingsDir, forwarded, isServiceMode: isServiceFlag));

if (OperatingSystem.IsWindows() && isServiceFlag)
{
    var serviceName = Environment.GetEnvironmentVariable("TLBX_SERVICE_NAME") ?? SetupInstaller.DefaultServiceName;
    if (WindowsServiceHost.TryRunAsService(serviceName, ct => engine.RunAsync(ct)))
    {
        return 0;
    }
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    try { cts.Cancel(); } catch { }
};

return await engine.RunAsync(cts.Token).ConfigureAwait(false);

static async Task<int> RunSetupCommandAsync(string defaultSourceDir, string[] setupArgs)
{
    bool? forceSystem = null;
    if (setupArgs.Any(a => string.Equals(a, "--system", StringComparison.OrdinalIgnoreCase))) forceSystem = true;
    if (setupArgs.Any(a => string.Equals(a, "--user", StringComparison.OrdinalIgnoreCase))) forceSystem = false;

    var sourceDir = ExtractOptionValue(setupArgs, "--from-dir")
        ?? ExtractOptionValue(setupArgs, "--source")
        ?? defaultSourceDir;
    var installRootOverride = ExtractOptionValue(setupArgs, "--install-dir");
    var settingsDirOverride = ExtractOptionValue(setupArgs, "--settings-dir");
    var portStr = ExtractOptionValue(setupArgs, "--port");
    var port = int.TryParse(portStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) && p is > 0 and <= 65535 ? p : 2000;
    var openBrowser = !setupArgs.Any(a => string.Equals(a, "--no-browser", StringComparison.OrdinalIgnoreCase));
    var migrate = !setupArgs.Any(a => string.Equals(a, "--no-migrate", StringComparison.OrdinalIgnoreCase));
    var version = ExtractOptionValue(setupArgs, "--version") ?? ReadVersionFromSource(sourceDir) ?? "0.0.0";

    var req = new SetupRequest(
        SourceDirectory: sourceDir,
        Version: version,
        ForceSystemMode: forceSystem,
        Port: port,
        OpenBrowser: openBrowser,
        MigrateLegacy: migrate,
        InstallRootOverride: installRootOverride,
        SettingsDirectoryOverride: settingsDirOverride);

    return await SetupInstaller.RunSetupAsync(req, Console.WriteLine).ConfigureAwait(false);
}

static async Task<int> ForwardCliToServerAsync(string installRoot, string[] cliArgs)
{
    var (_, binaryPath) = SupervisorEngine.ResolveActiveTarget(installRoot);
    if (binaryPath is null)
    {
        Console.Error.WriteLine($"tlbx-server not found under '{installRoot}'. Run 'tlbx setup' first.");
        return 1;
    }

    var psi = new ProcessStartInfo
    {
        FileName = binaryPath,
        UseShellExecute = false
    };
    foreach (var arg in cliArgs)
    {
        psi.ArgumentList.Add(arg);
    }

    using var proc = Process.Start(psi);
    if (proc is null)
    {
        return 1;
    }
    await proc.WaitForExitAsync().ConfigureAwait(false);
    return proc.ExitCode;
}

static bool HasHelpFlag(string[] subArgs) =>
    subArgs.Any(a =>
        string.Equals(a, "--help", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(a, "-h", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(a, "/?", StringComparison.OrdinalIgnoreCase));

static string? ExtractOptionValue(string[] allArgs, string name)
{
    for (var i = 0; i < allArgs.Length - 1; i++)
    {
        if (string.Equals(allArgs[i], name, StringComparison.OrdinalIgnoreCase))
        {
            return allArgs[i + 1];
        }
    }
    return null;
}

static string? ReadVersionFromSource(string sourceDir)
{
    try
    {
        var vj = Path.Combine(sourceDir, "version.json");
        if (!File.Exists(vj)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(vj));
        if (doc.RootElement.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.String)
        {
            return web.GetString();
        }
    }
    catch
    {
    }
    return null;
}

static void PrintHelp()
{
    Console.WriteLine("""
        tlbx - browser-first terminal and AI coding workspace

        Usage:
          tlbx                         Run supervisor (manages versions/ and auto-rollback)
          tlbx open                    Open tlbx in the default browser (starts service if needed)
          tlbx tray                    Run lightweight Windows system tray icon
          tlbx setup [options]         Install/migrate tlbx and register service or user autostart
          tlbx uninstall [--purge]     Stop and remove tlbx
          tlbx status                  Show active version and paths
          tlbx mcp                     Run native MCP stdio adapter

        Setup options:
          --system | --user            Force system service or per-user autostart
          --port <port>                HTTP port (default: 2000)
          --no-browser                 Do not open browser after setup
          --no-migrate                 Skip legacy MidTerm migration/cleanup
        """);
}
