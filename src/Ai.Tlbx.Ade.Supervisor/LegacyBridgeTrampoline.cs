using System.Diagnostics;
using System.Globalization;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Identity;
using Ai.Tlbx.Ade.Server.Services.Updates;

namespace Ai.Tlbx.Ade.Supervisor;

/// <summary>
/// Seamless v11 -> v12 upgrade trampoline.
/// When a v11 installation runs its legacy updater against a v12 release archive,
/// the v11 updater replaces mt(.exe) with this supervisor binary and restarts the old service.
/// Detecting that it was launched as legacy "mt", this trampoline satisfies v11 preflight checks
/// (--version, --preflight-startup) and migrates from a single locked workspace.
/// Linux uses the existing service manager. Windows and macOS launch a separate helper.
/// </summary>
public static partial class LegacyBridgeTrampoline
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

        if (OperatingSystem.IsLinux())
            return await RunLinuxAsync(currentDir, args).ConfigureAwait(false);

        // Setup must be able to stop the old service and remove the old executable.
        try
        {
            SpawnDetachedMigrationBridge(currentDir, ReadPort(args));
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"Cannot launch migration helper: {ex.Message}");
            await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            return 1;
        }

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

    public static async Task<int> RunBridgeMigrationAsync(string? legacyDir, int port = 2000, bool keepServiceManager = false)
    {
        var source = legacyDir ?? Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var root = SetupInstaller.GetDefaultInstallRoot(SetupInstaller.IsElevated());
        return await WithMigrationStageAsync(root, stage => MigrateAsync(legacyDir, source, stage, port, keepServiceManager))
            .ConfigureAwait(false);
    }

    internal static async Task<int> WithMigrationStageAsync(string root, Func<string, Task<int>> migrate)
    {
        Directory.CreateDirectory(root);
        using var lease = new FileStream(Path.Combine(root, ".bridge.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        // Reclaim interrupted attempts only inside the private, locked installation.
        var stage = Path.Combine(root, ".tlbx-bridge-staging");
        RemoveStage(stage);
        try
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(stage);
            else Directory.CreateDirectory(stage, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return await migrate(stage).ConfigureAwait(false);
        }
        finally
        {
            RemoveStage(stage);
        }
    }

    private static void RemoveStage(string stage)
    {
        if (new DirectoryInfo(stage).LinkTarget is not null)
            throw new IOException("Refusing to use a linked migration staging directory.");
        if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
    }

    private static async Task<int> MigrateAsync(string? legacyDir, string source, string workDir, int port, bool keepServiceManager)
    {
        var logPath = OperatingSystem.IsLinux() ? null : Path.Combine(Path.GetDirectoryName(workDir)!, "bridge-migration.log");
        if (logPath is not null && File.Exists(logPath) && new FileInfo(logPath).Length > 1024 * 1024)
            File.Move(logPath, logPath + ".previous", overwrite: true);

        void Log(string msg)
        {
            try
            {
                var line = string.Create(CultureInfo.InvariantCulture, $"[{DateTimeOffset.UtcNow:O}] {msg}{Environment.NewLine}");
                if (logPath is null) Console.Error.Write(line);
                else File.AppendAllText(logPath, line);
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

            var version = ReadManifestField(source, "web");
            var rawChannel = ReadManifestField(source, "channel");
            var platform = ReadManifestField(source, "platform") ?? DetectCurrentRid();

            if (!TlbxRuntimeLayout.IsValidVersionToken(version) || version is null || !string.Equals(platform, DetectCurrentRid(), StringComparison.Ordinal))
            {
                Log("ERROR: Missing or invalid version or platform in version.json.");
                return 1;
            }

            var downloadUrl = BuildArchiveDownloadUrl(version, rawChannel, platform);
            var archiveExt = platform.StartsWith("win-", StringComparison.OrdinalIgnoreCase) ? ".zip" : ".tar.gz";
            var archivePath = Path.Combine(workDir, $"mt-{platform}{archiveExt}");
            var payloadDir = Path.Combine(workDir, "payload");
            Directory.CreateDirectory(payloadDir);

            Log($"Downloading {downloadUrl}...");
            using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5)))
            await using (var file = File.Create(archivePath))
            {
                await DownloadArchiveAsync(SharedDownloadClient, downloadUrl, version, file, Log, timeout.Token).ConfigureAwait(false);
            }

            Log($"Extracting {archivePath} to {payloadDir}...");
            if (archiveExt == ".zip")
                ZipFile.ExtractToDirectory(archivePath, payloadDir);
            else
                ExtractTar(archivePath, payloadDir);
            File.Delete(archivePath);

            var manifest = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(payloadDir, "version.json")),
                VersionManifestContext.Default.VersionManifest);
            var expectedChannel = version.Contains("-dev", StringComparison.OrdinalIgnoreCase) ? "dev" : "stable";
            string[] required = [TlbxRuntimeLayout.SupervisorBinaryName, TlbxRuntimeLayout.ServerBinaryName,
                TlbxRuntimeLayout.AgentHostBinaryName, TlbxRuntimeLayout.PtyHostBinaryName];
            if (manifest?.Checksums is null || !required.All(manifest.Checksums.ContainsKey) ||
                (OperatingSystem.IsWindows() && !manifest.Checksums.ContainsKey(TlbxRuntimeLayout.TmuxShimBinaryName)) ||
                !UpdateVerification.VerifyUpdate(payloadDir, manifest, platform, version, expectedChannel))
                throw new InvalidDataException("Migration package signature, platform, version or checksums are invalid.");

            foreach (var entry in Directory.EnumerateFiles(payloadDir, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetRelativePath(payloadDir, entry).Replace('\\', '/');
                if (!UpdateVerification.IsKnownArchiveExtra(platform, name) && !manifest.Checksums.ContainsKey(name))
                    throw new InvalidDataException($"Unexpected unsigned file in the migration package: {name}");
            }

            var request = new SetupRequest(payloadDir, version, null, port, OpenBrowser: false, MigrateLegacy: true)
                { KeepServiceManager = keepServiceManager };
            var result = await SetupInstaller.RunSetupAsync(request, Log).ConfigureAwait(false);
            if (result == 0 && !keepServiceManager && !string.IsNullOrWhiteSpace(legacyDir) && Directory.Exists(legacyDir))
                CleanupLegacyBinariesInDirectory(legacyDir, Log);
            return result;
        }
        catch (Exception ex)
        {
            Log($"ERROR: Bridge migration failed: {ex}");
            return 1;
        }
    }

    internal static async Task DownloadArchiveAsync(HttpClient client, string url,
        string version, Stream destination, Action<string> log, CancellationToken ct)
    {
        using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            if (response.StatusCode is not (System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone))
            {
                response.EnsureSuccessStatusCode();
                await response.Content.CopyToAsync(destination, ct).ConfigureAwait(false);
                return;
            }
        }

        // An older dev archive can expire on the distribution mirror before a host migrates.
        // Never follow "latest" here. Verification binds the original release and RID.
        var tag = version.Trim().TrimStart('v', 'V');
        var fallback = $"https://github.com/tlbx-ai/tlbx/releases/download/v{tag}/{Path.GetFileName(url)}";
        log($"Archive expired on mirror. Trying {fallback}");
        using var release = await client.GetAsync(fallback, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        release.EnsureSuccessStatusCode();
        await release.Content.CopyToAsync(destination, ct).ConfigureAwait(false);
    }

    private static void ExtractTar(string archive, string directory)
    {
        using var file = File.OpenRead(archive);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        while (tar.GetNextEntry() is { } entry)
        {
            if (entry.EntryType == TarEntryType.Directory) continue;
            var name = entry.Name.StartsWith("./", StringComparison.Ordinal) ? entry.Name[2..] : entry.Name;
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                string.IsNullOrEmpty(name) || name != Path.GetFileName(name) || name is "." or "..")
                throw new InvalidDataException("Unexpected migration archive entry.");
            entry.ExtractToFile(Path.Combine(directory, name), overwrite: false);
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

    private static void SpawnDetachedMigrationBridge(string currentDir, int port)
    {
        var root = SetupInstaller.GetDefaultInstallRoot(SetupInstaller.IsElevated());
        Directory.CreateDirectory(root);
        // Windows locks an executing image. Reuse one helper location across retries.
        var helper = Path.Combine(root, OperatingSystem.IsWindows() ? "tlbx-bridge.exe" : "tlbx-bridge");
        var pending = helper + ".new";
        using (var launch = new FileStream(Path.Combine(root, ".bridge.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                File.Copy(Environment.ProcessPath!, pending, overwrite: true);
                File.Move(pending, helper, overwrite: true);
            }
            finally
            {
                TlbxRuntimeLayout.TryDeleteFile(pending);
            }
        }
        var psi = new ProcessStartInfo
        {
            FileName = helper,
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { MigrateFlag, "--legacy-dir", currentDir, "--port", port.ToString(CultureInfo.InvariantCulture) }
        };
        using var child = Process.Start(psi) ?? throw new IOException("Cannot start migration helper.");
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
            return RuntimeInformation.ProcessArchitecture == Architecture.X86 ? "win-x86" : "win-x64";
        }

        if (OperatingSystem.IsMacOS())
        {
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
        }

        return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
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
