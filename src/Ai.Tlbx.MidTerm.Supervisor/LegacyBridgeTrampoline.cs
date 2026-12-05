using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Ai.Tlbx.MidTerm.Common.Identity;

namespace Ai.Tlbx.MidTerm.Supervisor;

/// <summary>
/// Seamless v11 -> v12 upgrade trampoline.
/// When a v11 installation runs its legacy updater against a v12 release archive,
/// the v11 updater replaces mt(.exe) with this supervisor binary and restarts the old service.
/// Detecting that it was launched as legacy "mt", this trampoline satisfies v11 preflight checks
/// (--version, --preflight-startup) and on normal startup spawns a detached temp copy that
/// downloads the full v12 package and runs `tlbx setup --no-browser` to migrate in-place.
/// </summary>
public static class LegacyBridgeTrampoline
{
    public const string MigrateFlag = "--legacy-bridge-migrate";
    private const string BuildsOrigin = "https://builds.tlbx.ai";
    private static readonly HttpClient SharedDownloadClient = new() { Timeout = TimeSpan.FromMinutes(5) };

    public static bool IsInvokedAsLegacyMt(string? processPath = null)
    {
        var path = processPath ?? Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var stem = Path.GetFileNameWithoutExtension(path);
        return string.Equals(stem, TlbxRuntimeLayout.LegacyServerBaseName, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<int> HandleLegacyMtInvocationAsync(string[] args)
    {
        var currentDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var version = ReadManifestField(currentDir, "web") ?? "12.0.0-dev";

        if (args.Any(a => string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase) ||
                          string.Equals(a, "-v", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine(version);
            return 0;
        }

        if (args.Any(a => string.Equals(a, "--preflight-startup", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine($"PREFLIGHT_OK: {version}");
            return 0;
        }

        // Normal startup by the legacy v11 service or user: launch detached bridge from temp so
        // `tlbx setup` can stop the legacy service and clean up the old install directory cleanly.
        SpawnDetachedMigrationBridge(currentDir);

        if (OperatingSystem.IsWindows())
        {
            var serviceName = Environment.GetEnvironmentVariable("TLBX_SERVICE_NAME") ?? SetupInstaller.DefaultServiceName;
            // If started by Windows SCM (either under "tlbx" or legacy "MidTerm"), report Running
            // so SCM does not error 1053, then exit immediately when `tlbx setup` sends Stop.
            if (WindowsServiceHost.TryRunAsService(serviceName, WaitUntilCancelledAsync))
            {
                return 0;
            }
        }

        // On Unix (systemd/launchd) or interactive foreground, stay alive briefly so the service
        // manager doesn't thrash-restart us while the detached bridge runs `tlbx setup`.
        await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
        return 0;
    }

    public static async Task<int> RunBridgeMigrationAsync(string? legacyDir)
    {
        var workDir = Path.GetDirectoryName(Environment.ProcessPath) ?? Path.GetTempPath();
        var logPath = Path.Combine(Path.GetTempPath(), "tlbx-v11-bridge-migration.log");

        void Log(string msg)
        {
            try
            {
                var line = string.Create(CultureInfo.InvariantCulture, $"[{DateTimeOffset.UtcNow:O}] {msg}{Environment.NewLine}");
                File.AppendAllText(logPath, line);
            }
            catch
            {
            }
        }

        try
        {
            Log($"Starting v11->v12 bridge migration (legacyDir='{legacyDir ?? "(none)"}', workDir='{workDir}').");
            // Give the parent legacy mt process a moment to register with SCM / settle.
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);

            var version = ReadManifestField(workDir, "web")
                ?? (legacyDir is not null ? ReadManifestField(legacyDir, "web") : null);
            var rawChannel = ReadManifestField(workDir, "channel")
                ?? (legacyDir is not null ? ReadManifestField(legacyDir, "channel") : null);
            var platform = ReadManifestField(workDir, "platform")
                ?? (legacyDir is not null ? ReadManifestField(legacyDir, "platform") : null)
                ?? DetectCurrentRid();

            if (string.IsNullOrWhiteSpace(version))
            {
                Log("ERROR: Could not determine target v12 version from version.json.");
                return 1;
            }

            var downloadUrl = BuildArchiveDownloadUrl(version, rawChannel, platform);
            var archiveExt = platform.StartsWith("win-", StringComparison.OrdinalIgnoreCase) ? ".zip" : ".tar.gz";
            var archivePath = Path.Combine(workDir, $"mt-{platform}{archiveExt}");
            var payloadDir = Path.Combine(workDir, "payload");
            Directory.CreateDirectory(payloadDir);

            Log($"Downloading {downloadUrl}...");
            using (var response = await SharedDownloadClient.GetAsync(downloadUrl).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using var file = File.Create(archivePath);
                await stream.CopyToAsync(file).ConfigureAwait(false);
            }

            Log($"Extracting {archivePath} to {payloadDir}...");
            if (archiveExt == ".zip")
            {
                ZipFile.ExtractToDirectory(archivePath, payloadDir, overwriteFiles: true);
            }
            else
            {
                using var tar = Process.Start(new ProcessStartInfo
                {
                    FileName = "tar",
                    ArgumentList = { "-xzf", archivePath, "-C", payloadDir },
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (tar is not null)
                {
                    await tar.WaitForExitAsync().ConfigureAwait(false);
                }
            }

            var supervisorBin = Path.Combine(payloadDir, TlbxRuntimeLayout.SupervisorBinaryName);
            if (!File.Exists(supervisorBin))
            {
                Log($"ERROR: Extracted archive does not contain {supervisorBin}.");
                return 1;
            }

            if (!OperatingSystem.IsWindows())
            {
                using var chmod = Process.Start(new ProcessStartInfo
                {
                    FileName = "chmod",
                    ArgumentList = { "+x", supervisorBin },
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (chmod is not null)
                {
                    await chmod.WaitForExitAsync().ConfigureAwait(false);
                }
            }

            Log($"Executing '{supervisorBin} setup --from-dir \"{payloadDir}\" --no-browser'...");
            var psi = new ProcessStartInfo
            {
                FileName = supervisorBin,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("setup");
            psi.ArgumentList.Add("--from-dir");
            psi.ArgumentList.Add(payloadDir);
            psi.ArgumentList.Add("--no-browser");

            using var setupProc = Process.Start(psi);
            if (setupProc is null)
            {
                Log("ERROR: Failed to launch tlbx setup.");
                return 1;
            }

            var stdout = await setupProc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            var stderr = await setupProc.StandardError.ReadToEndAsync().ConfigureAwait(false);
            await setupProc.WaitForExitAsync().ConfigureAwait(false);
            Log(string.Create(CultureInfo.InvariantCulture, $"tlbx setup exited with code {setupProc.ExitCode}."));
            if (!string.IsNullOrWhiteSpace(stdout)) Log("STDOUT: " + stdout.Trim());
            if (!string.IsNullOrWhiteSpace(stderr)) Log("STDERR: " + stderr.Trim());

            if (setupProc.ExitCode == 0 && !string.IsNullOrWhiteSpace(legacyDir) && Directory.Exists(legacyDir))
            {
                CleanupLegacyBinariesInDirectory(legacyDir, Log);
            }

            return setupProc.ExitCode;
        }
        catch (Exception ex)
        {
            Log($"ERROR: Bridge migration failed: {ex}");
            return 1;
        }
    }

    public static string BuildArchiveDownloadUrl(string version, string? rawChannel, string platform)
    {
        var normalizedVersion = version.Trim().TrimStart('v', 'V');
        var channel = string.Equals(rawChannel, "dev", StringComparison.OrdinalIgnoreCase) ||
                      normalizedVersion.Contains("-dev", StringComparison.OrdinalIgnoreCase)
            ? "dev"
            : "main";
        var ext = platform.StartsWith("win-", StringComparison.OrdinalIgnoreCase) ? "zip" : "tar.gz";
        return $"{BuildsOrigin}/{channel}/{normalizedVersion}/{platform}/mt-{platform}.{ext}";
    }

    private static void SpawnDetachedMigrationBridge(string currentDir)
    {
        var selfPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(selfPath) || !File.Exists(selfPath))
        {
            return;
        }

        var bridgeDir = Path.Combine(Path.GetTempPath(), $"tlbx-bridge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(bridgeDir);
        var bridgeExe = Path.Combine(bridgeDir, OperatingSystem.IsWindows() ? "tlbx-bridge.exe" : "tlbx-bridge");
        File.Copy(selfPath, bridgeExe, overwrite: true);

        var manifestSrc = Path.Combine(currentDir, "version.json");
        if (File.Exists(manifestSrc))
        {
            File.Copy(manifestSrc, Path.Combine(bridgeDir, "version.json"), overwrite: true);
        }

        if (!OperatingSystem.IsWindows())
        {
            using var chmod = Process.Start(new ProcessStartInfo
            {
                FileName = "chmod",
                ArgumentList = { "+x", bridgeExe },
                UseShellExecute = false,
                CreateNoWindow = true
            });
            chmod?.WaitForExit(3000);
        }

        var psi = new ProcessStartInfo
        {
            FileName = bridgeExe,
            WorkingDirectory = bridgeDir,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(MigrateFlag);
        psi.ArgumentList.Add("--legacy-dir");
        psi.ArgumentList.Add(currentDir);

        using var _ = Process.Start(psi);
    }

    private static void CleanupLegacyBinariesInDirectory(string dir, Action<string> log)
    {
        var legacyNames = new[]
        {
            TlbxRuntimeLayout.LegacyServerBinaryName,
            TlbxRuntimeLayout.LegacyPtyHostBinaryName,
            TlbxRuntimeLayout.LegacyAgentHostBinaryName,
            TlbxRuntimeLayout.LegacyTmuxShimBinaryName
        };

        foreach (var name in legacyNames)
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path))
            {
                continue;
            }

            TlbxRuntimeLayout.TryDeleteFile(path);
            if (!File.Exists(path))
            {
                log($"Removed legacy binary: {path}");
            }
        }
    }

    private static string? ReadManifestField(string dir, string propertyName)
    {
        try
        {
            var path = Path.Combine(dir, "version.json");
            if (!File.Exists(path))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch
        {
        }

        return null;
    }

    private static string DetectCurrentRid()
    {
        if (OperatingSystem.IsWindows())
        {
            return RuntimeInformation.OSArchitecture == Architecture.X86 ? "win-x86" : "win-x64";
        }

        if (OperatingSystem.IsMacOS())
        {
            return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
        }

        return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
    }

    private static async Task<int> WaitUntilCancelledAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        return 0;
    }
}
