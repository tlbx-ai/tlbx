using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Services.Updates;
using Ai.Tlbx.Ade.Server.Settings;
using Ai.Tlbx.Ade.Server.Startup;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed partial class SystemHealthService : IDisposable
{
    private static readonly TimeSpan VersionProbeCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RegistryCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ProcessProbeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RegistryHttpTimeout = TimeSpan.FromSeconds(3);

    private static readonly Dictionary<string, (string PackageName, string UpdateCommand)> NpmPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        [AiCliProfileService.CodexProfile] = ("@openai/codex", "npm install -g @openai/codex@latest"),
        [AiCliProfileService.ClaudeProfile] = ("@anthropic-ai/claude-code", "claude update"),
        ["gemini"] = ("@google/gemini-cli", "npm install -g @google/gemini-cli@latest"),
        ["copilot"] = ("@github/copilot", "npm install -g @github/copilot@latest"),
    };

    private readonly SettingsService _settingsService;
    private readonly AcpAgentCatalogService _acpAgentCatalog;
    private readonly UpdateService _updateService;
    private readonly TtyHostSessionManager _sessionManager;
    private readonly AuthService _authService;
    private readonly HttpClient _httpClient = new() { Timeout = RegistryHttpTimeout };
    private readonly ConcurrentDictionary<string, (string? Version, DateTimeOffset ExpiresAt)> _versionCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string? Version, DateTimeOffset ExpiresAt)> _registryCache = new(StringComparer.OrdinalIgnoreCase);
    private int _port = ArgumentParser.DefaultPort;
    private string _tlbxVersion = string.Empty;

    public SystemHealthService(
        SettingsService settingsService,
        AcpAgentCatalogService acpAgentCatalog,
        UpdateService updateService,
        TtyHostSessionManager sessionManager,
        AuthService authService)
    {
        _settingsService = settingsService;
        _acpAgentCatalog = acpAgentCatalog;
        _updateService = updateService;
        _sessionManager = sessionManager;
        _authService = authService;
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("tlbx-system-health/1.0");
    }

    public void ConfigureRuntime(int port, string tlbxVersion)
    {
        _port = port;
        _tlbxVersion = tlbxVersion;
    }

    public async Task<SystemHealthReportDto> GetHealthAsync(string? workspace, bool refresh, CancellationToken ct)
    {
        if (refresh)
        {
            _versionCache.Clear();
            _registryCache.Clear();
        }

        var settings = _settingsService.Load();
        var userProfileDir = AppServerControlHostEnvironmentResolver.ResolveWindowsProfileDirectory(
            settings.RunAsUser,
            settings.RunAsUserSid);
        var resolvedWorkspace = ResolveWorkspaceDirectory(workspace);
        var processPath = Environment.ProcessPath ?? string.Empty;
        var launcherPath = string.IsNullOrEmpty(processPath)
            ? string.Empty
            : TlbxMcpInstallation.ResolveStableLauncherCommand(processPath);

        var specs = BuildHarnessSpecs();
        var harnessTasks = specs.Select(spec => ProbeHarnessAsync(spec, userProfileDir, resolvedWorkspace, launcherPath, ct)).ToArray();
        var harnesses = (await Task.WhenAll(harnessTasks).ConfigureAwait(false)).ToList();

        var updateInfo = _updateService.LatestUpdate;
        var tlbxUpdateAvailable = updateInfo is { Available: true };

        var overall = "healthy";
        if (harnesses.Any(h => h.Installed && (h.Mcp.Status == "broken" || !string.IsNullOrEmpty(h.DependencyIssue))))
        {
            overall = "error";
        }
        else if (tlbxUpdateAvailable ||
                 harnesses.Any(h => h.Installed && (h.UpdateAvailable || h.Mcp.Status is "outdated" or "warning")))
        {
            overall = "warning";
        }

        return new SystemHealthReportDto
        {
            OverallStatus = overall,
            TlbxVersion = string.IsNullOrWhiteSpace(_tlbxVersion) ? CliCommands.GetVersion() : _tlbxVersion,
            TlbxLauncherPath = launcherPath,
            TlbxUpdateAvailable = tlbxUpdateAvailable,
            TlbxLatestVersion = updateInfo?.LatestVersion,
            Workspace = resolvedWorkspace,
            CheckedAtUtc = DateTimeOffset.UtcNow,
            Harnesses = harnesses
        };
    }

    public async Task<SystemHealthRepairResponseDto> RepairMcpAsync(SystemHealthRepairRequestDto request, CancellationToken ct)
    {
        var profile = request.Profile?.Trim().ToLowerInvariant() ?? string.Empty;
        if (profile is not (AiCliProfileService.CodexProfile or AiCliProfileService.ClaudeProfile))
        {
            return new SystemHealthRepairResponseDto
            {
                Success = false,
                Message = "Automatic MCP file repair is only applicable to Codex (.codex/config.toml) and Claude Code (.mcp.json)."
            };
        }

        var workspace = ResolveWorkspaceDirectory(request.Workspace);
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
        {
            return new SystemHealthRepairResponseDto
            {
                Success = false,
                Message = "No valid workspace directory found for MCP configuration repair."
            };
        }

        var processPath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(processPath))
        {
            return new SystemHealthRepairResponseDto
            {
                Success = false,
                Message = "Cannot locate the tlbx executable."
            };
        }

        var cert = ServerSetup.LoadedCertificate;
        if (cert is null)
        {
            return new SystemHealthRepairResponseDto
            {
                Success = false,
                Message = "tlbx HTTPS certificate is not loaded; cannot provision MCP credentials."
            };
        }

        var command = TlbxMcpInstallation.ResolveStableLauncherCommand(processPath);
        string[] prefix = string.Equals(Path.GetFileNameWithoutExtension(command), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? [Path.GetFullPath(Environment.GetCommandLineArgs()[0])]
            : [];

        var configPath = profile == AiCliProfileService.CodexProfile
            ? Path.Combine(workspace, ".codex", "config.toml")
            : Path.Combine(workspace, ".mcp.json");

        string? backupPath = null;
        try
        {
            if (File.Exists(configPath))
            {
                backupPath = configPath + ".bak." + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
                File.Copy(configPath, backupPath, overwrite: true);
            }

            // Defensively handle an unmanaged [mcp_servers.tlbx] table in .codex/config.toml
            // by removing only that table before TlbxMcpInstallation writes the managed block.
            if (profile == AiCliProfileService.CodexProfile && File.Exists(configPath))
            {
                var existing = File.ReadAllText(configPath);
                if (!existing.Contains("# BEGIN tlbx managed MCP", StringComparison.Ordinal) &&
                    UnmanagedCodexTlbxTableRegex().IsMatch(existing))
                {
                    var cleaned = RemoveUnmanagedCodexTlbxTable(existing);
                    File.WriteAllText(configPath, cleaned, new UTF8Encoding(false));
                }
            }

            var baseUrl = new UriBuilder("https", "localhost", _port).Uri.GetLeftPart(UriPartial.Authority);
            var options = new McpStdioOptions
            {
                Origin = new Uri(baseUrl.TrimEnd('/') + "/"),
                BaseUrl = baseUrl,
                CookieSeed = _authService.CreateSessionToken(),
                CertificateSha256 = cert.GetCertHashString(HashAlgorithmName.SHA256)
            };

            var storage = ResolveMcpStorageDirectory();
            var writtenPath = TlbxMcpInstallation.Install(profile, workspace, storage, options, command, prefix);
            var report = await GetHealthAsync(workspace, refresh: false, ct).ConfigureAwait(false);
            return new SystemHealthRepairResponseDto
            {
                Success = true,
                Message = $"Repaired tlbx MCP configuration for {profile} in {writtenPath}.",
                ConfigPath = writtenPath,
                BackupPath = backupPath,
                Report = report
            };
        }
        catch (Exception ex)
        {
            // Restore backup defensively if we mutated the config before failing.
            if (backupPath is not null && File.Exists(backupPath))
            {
                try { File.Copy(backupPath, configPath, overwrite: true); } catch { /* best effort */ }
            }

            return new SystemHealthRepairResponseDto
            {
                Success = false,
                Message = $"Repair failed safely (original file preserved): {ex.Message}",
                ConfigPath = configPath,
                BackupPath = backupPath
            };
        }
    }

    private sealed record HarnessSpec(string Profile, string Name, string Protocol, string CommandName, bool RequiresNode);

    private List<HarnessSpec> BuildHarnessSpecs()
    {
        var specs = new List<HarnessSpec>
        {
            new(AiCliProfileService.CodexProfile, "Codex", "Codex app-server", "codex", RequiresNode: false),
            new(AiCliProfileService.ClaudeProfile, "Claude Code", "Claude Agent SDK", "claude", RequiresNode: true),
        };
        foreach (var def in _acpAgentCatalog.GetDefinitions())
        {
            if (specs.Any(s => string.Equals(s.Profile, def.Profile, StringComparison.OrdinalIgnoreCase)))
                continue;
            specs.Add(new(def.Profile, def.Name, "ACP", def.CommandName, RequiresNode: false));
        }
        return specs;
    }

    private async Task<HarnessHealthDto> ProbeHarnessAsync(
        HarnessSpec spec,
        string? userProfileDir,
        string? workspace,
        string stableLauncherPath,
        CancellationToken ct)
    {
        var exePath = AiCliCommandLocator.FindExecutableInPath(spec.CommandName, userProfileDir);
        var installed = !string.IsNullOrWhiteSpace(exePath);
        string? dependencyIssue = null;
        if (installed && spec.RequiresNode && AiCliCommandLocator.FindExecutableInPath("node", userProfileDir) is null)
        {
            dependencyIssue = "Node.js (node) not found in PATH — required for Claude Agent SDK bridge.";
        }

        string? installedVersion = null;
        string? latestVersion = null;
        string? updateCommand = NpmPackages.TryGetValue(spec.Profile, out var pkgInfo) ? pkgInfo.UpdateCommand : null;

        if (installed && exePath is not null)
        {
            var versionTask = ProbeExecutableVersionAsync(exePath, ct);
            var latestTask = pkgInfo.PackageName is not null
                ? FetchNpmLatestVersionAsync(pkgInfo.PackageName, ct)
                : Task.FromResult<string?>(null);

            await Task.WhenAll(versionTask, latestTask).ConfigureAwait(false);
            installedVersion = await versionTask.ConfigureAwait(false);
            latestVersion = await latestTask.ConfigureAwait(false);
        }

        var updateAvailable = installedVersion is not null &&
                              latestVersion is not null &&
                              IsNewerSemver(latestVersion, installedVersion);

        var mcp = InspectMcpWiring(spec.Profile, installed, workspace, stableLauncherPath);

        return new HarnessHealthDto
        {
            Profile = spec.Profile,
            Name = spec.Name,
            Protocol = spec.Protocol,
            Installed = installed,
            ExecutablePath = exePath,
            InstalledVersion = installedVersion,
            LatestVersion = latestVersion,
            UpdateAvailable = updateAvailable,
            UpdateCommand = updateCommand,
            DependencyIssue = dependencyIssue,
            Mcp = mcp
        };
    }

    internal static HarnessMcpWiringDto InspectMcpWiring(
        string profile,
        bool installed,
        string? workspace,
        string stableLauncherPath)
    {
        if (profile == AiCliProfileService.CodexProfile)
        {
            return InspectCodexMcpWiring(installed, workspace, stableLauncherPath);
        }

        if (profile == AiCliProfileService.ClaudeProfile)
        {
            return InspectClaudeMcpWiring(installed, workspace, stableLauncherPath);
        }

        if (!installed)
        {
            return new HarnessMcpWiringDto
            {
                Status = "not_applicable",
                Detail = "Harness not installed."
            };
        }

        if (ServerSetup.LoadedCertificate is null)
        {
            return new HarnessMcpWiringDto
            {
                Status = "warning",
                Detail = "HTTPS certificate not loaded; native per-session MCP unavailable."
            };
        }

        return new HarnessMcpWiringDto
        {
            Status = "auto",
            CommandPath = stableLauncherPath,
            Detail = "Native per-session MCP injected automatically by tlbx."
        };
    }

    internal static HarnessMcpWiringDto InspectCodexMcpWiring(bool installed, string? workspace, string stableLauncherPath)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
        {
            return new HarnessMcpWiringDto
            {
                Status = installed ? "auto" : "not_applicable",
                Detail = installed
                    ? "Open a workspace session to inspect .codex/config.toml (Agent Controller injects MCP automatically)."
                    : "Harness not installed."
            };
        }

        var configPath = Path.Combine(workspace, ".codex", "config.toml");
        if (!File.Exists(configPath))
        {
            return new HarnessMcpWiringDto
            {
                Status = installed ? "not_configured" : "not_applicable",
                ConfigPath = configPath,
                CanRepair = installed,
                Detail = installed
                    ? "No .codex/config.toml in workspace (required for interactive Codex TUI)."
                    : "Harness not installed."
            };
        }

        try
        {
            var text = File.ReadAllText(configPath);
            var (found, command, credentialsFile) = ParseCodexTlbxMcp(text);
            if (!found)
            {
                return new HarnessMcpWiringDto
                {
                    Status = "not_configured",
                    ConfigPath = configPath,
                    CanRepair = installed,
                    Detail = "No [mcp_servers.tlbx] entry in .codex/config.toml."
                };
            }

            return EvaluateConfiguredMcp(configPath, command, credentialsFile, stableLauncherPath, canRepair: installed);
        }
        catch (Exception ex)
        {
            return new HarnessMcpWiringDto
            {
                Status = "broken",
                ConfigPath = configPath,
                CanRepair = installed,
                Detail = $"Could not read .codex/config.toml: {ex.Message}"
            };
        }
    }

    internal static HarnessMcpWiringDto InspectClaudeMcpWiring(bool installed, string? workspace, string stableLauncherPath)
    {
        if (!installed)
        {
            return new HarnessMcpWiringDto
            {
                Status = "not_applicable",
                Detail = "Harness not installed."
            };
        }

        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
        {
            return new HarnessMcpWiringDto
            {
                Status = "auto",
                CommandPath = stableLauncherPath,
                Detail = "Native MCP injected automatically in Agent Controller sessions."
            };
        }

        var configPath = Path.Combine(workspace, ".mcp.json");
        if (!File.Exists(configPath))
        {
            return new HarnessMcpWiringDto
            {
                Status = "auto",
                ConfigPath = configPath,
                CanRepair = true,
                Detail = "Agent Controller injects MCP automatically. Click Repair/Install to also configure terminal .mcp.json."
            };
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
            var tlbx = root?["mcpServers"]?["tlbx"] as JsonObject;
            if (tlbx is null)
            {
                return new HarnessMcpWiringDto
                {
                    Status = "auto",
                    ConfigPath = configPath,
                    CanRepair = true,
                    Detail = "Agent Controller injects MCP automatically; no tlbx entry in .mcp.json."
                };
            }

            var command = tlbx["command"]?.GetValue<string>();
            string? credentialsFile = null;
            if (tlbx["args"] is JsonArray args)
            {
                for (var i = 0; i + 1 < args.Count; i++)
                {
                    if (args[i]?.GetValue<string>() == "--credentials-file")
                    {
                        credentialsFile = args[i + 1]?.GetValue<string>();
                        break;
                    }
                }
            }

            return EvaluateConfiguredMcp(configPath, command, credentialsFile, stableLauncherPath, canRepair: true);
        }
        catch (Exception ex)
        {
            return new HarnessMcpWiringDto
            {
                Status = "broken",
                ConfigPath = configPath,
                CanRepair = true,
                Detail = $"Could not parse .mcp.json: {ex.Message}"
            };
        }
    }

    internal static HarnessMcpWiringDto EvaluateConfiguredMcp(
        string configPath,
        string? command,
        string? credentialsFile,
        string stableLauncherPath,
        bool canRepair)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return new HarnessMcpWiringDto
            {
                Status = "broken",
                ConfigPath = configPath,
                CanRepair = canRepair,
                Detail = "MCP entry is missing a command path."
            };
        }

        if (!File.Exists(command))
        {
            return new HarnessMcpWiringDto
            {
                Status = "broken",
                ConfigPath = configPath,
                CommandPath = command,
                CanRepair = canRepair,
                Detail = $"Executable not found: {command}"
            };
        }

        if (!string.IsNullOrWhiteSpace(credentialsFile))
        {
            if (!File.Exists(credentialsFile))
            {
                return new HarnessMcpWiringDto
                {
                    Status = "broken",
                    ConfigPath = configPath,
                    CommandPath = command,
                    CanRepair = canRepair,
                    Detail = $"Credentials file missing: {credentialsFile}"
                };
            }

            try
            {
                _ = McpStdioOptions.ReadCredentialsFile(credentialsFile);
            }
            catch (Exception ex)
            {
                return new HarnessMcpWiringDto
                {
                    Status = "broken",
                    ConfigPath = configPath,
                    CommandPath = command,
                    CanRepair = canRepair,
                    Detail = $"Credentials file invalid: {ex.Message}"
                };
            }
        }

        var resolvedCommand = TlbxMcpInstallation.ResolveStableLauncherCommand(command);
        if (!string.IsNullOrWhiteSpace(stableLauncherPath) &&
            !string.Equals(command, resolvedCommand, StringComparison.OrdinalIgnoreCase))
        {
            return new HarnessMcpWiringDto
            {
                Status = "outdated",
                ConfigPath = configPath,
                CommandPath = command,
                CanRepair = canRepair,
                Detail = $"Points to versioned binary ({Path.GetFileName(Path.GetDirectoryName(command) ?? "")}) instead of stable tlbx launcher."
            };
        }

        return new HarnessMcpWiringDto
        {
            Status = "ok",
            ConfigPath = configPath,
            CommandPath = command,
            CanRepair = false,
            Detail = $"Wired to {command}"
        };
    }

    internal static (bool Found, string? Command, string? CredentialsFile) ParseCodexTlbxMcp(string toml)
    {
        var lines = toml.Split('\n');
        var inTlbxTable = false;
        var found = false;
        string? command = null;
        string? credentialsFile = null;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.StartsWith("#", StringComparison.Ordinal) || line.Length == 0) continue;
            if (line.StartsWith("[", StringComparison.Ordinal))
            {
                inTlbxTable = UnmanagedCodexTlbxTableRegex().IsMatch(line);
                if (inTlbxTable) found = true;
                continue;
            }
            if (!inTlbxTable) continue;

            var eqIdx = line.IndexOf('=', StringComparison.Ordinal);
            if (line.StartsWith("command", StringComparison.Ordinal) && eqIdx >= 0)
            {
                var rhs = line[(eqIdx + 1)..].Trim();
                command = UnquoteTomlString(rhs);
            }
            else if (line.StartsWith("args", StringComparison.Ordinal) && eqIdx >= 0)
            {
                var rhs = line[(eqIdx + 1)..].Trim();
                try
                {
                    if (JsonNode.Parse(rhs) is JsonArray arr)
                    {
                        for (var i = 0; i + 1 < arr.Count; i++)
                        {
                            if (arr[i]?.GetValue<string>() == "--credentials-file")
                            {
                                credentialsFile = arr[i + 1]?.GetValue<string>();
                                break;
                            }
                        }
                    }
                }
                catch { /* best effort */ }
            }
        }

        return (found, command, credentialsFile);
    }

    internal static string RemoveUnmanagedCodexTlbxTable(string toml)
    {
        var lines = toml.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var kept = new List<string>(lines.Length);
        var skipping = false;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal))
            {
                skipping = UnmanagedCodexTlbxTableRegex().IsMatch(trimmed);
            }
            if (!skipping) kept.Add(line);
        }
        return string.Join('\n', kept).TrimEnd('\n') + "\n";
    }

    private static string? UnquoteTomlString(string raw)
    {
        if (raw.StartsWith("\"", StringComparison.Ordinal) && raw.EndsWith("\"", StringComparison.Ordinal) && raw.Length >= 2)
        {
            try { return JsonSerializer.Deserialize(raw, AppJsonContext.Default.String); }
            catch { return raw[1..^1]; }
        }
        if (raw.StartsWith("'", StringComparison.Ordinal) && raw.EndsWith("'", StringComparison.Ordinal) && raw.Length >= 2)
        {
            return raw[1..^1];
        }
        return raw;
    }

    private string? ResolveWorkspaceDirectory(string? requestedWorkspace)
    {
        if (!string.IsNullOrWhiteSpace(requestedWorkspace) && Directory.Exists(requestedWorkspace))
        {
            return Path.GetFullPath(requestedWorkspace);
        }

        var active = _sessionManager.GetSessionList(includeHidden: false).Sessions
            .FirstOrDefault(s => s.IsRunning && !string.IsNullOrWhiteSpace(s.CurrentDirectory) && Directory.Exists(s.CurrentDirectory));
        if (active?.CurrentDirectory is { } dir)
        {
            return Path.GetFullPath(dir);
        }

        return null;
    }

    private string ResolveMcpStorageDirectory()
    {
        var settings = _settingsService.Load();
        if (OperatingSystem.IsWindows())
        {
            var userProfileDir = AppServerControlHostEnvironmentResolver.ResolveWindowsProfileDirectory(
                settings.RunAsUser,
                settings.RunAsUserSid);
            if (!string.IsNullOrWhiteSpace(userProfileDir))
            {
                return Path.Combine(userProfileDir, "AppData", "Local", "tlbx", "mcp");
            }
        }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "tlbx", "mcp");
    }

    private async Task<string?> ProbeExecutableVersionAsync(string exePath, CancellationToken ct)
    {
        if (_versionCache.TryGetValue(exePath, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.Version;
        }

        string? version = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(ProcessProbeTimeout);
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = "--version",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var process = Process.Start(psi);
            if (process is not null)
            {
                process.StandardInput.Close();
                var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
                try
                {
                    await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                    return null;
                }

                var combined = (await stdoutTask.ConfigureAwait(false)) + "\n" + (await stderrTask.ConfigureAwait(false));
                var match = SemverRegex().Match(combined);
                if (match.Success) version = match.Groups[1].Value;
            }
        }
        catch
        {
            // Defensive: never let a single broken binary fail the health endpoint.
        }

        _versionCache[exePath] = (version, DateTimeOffset.UtcNow.Add(VersionProbeCacheTtl));
        return version;
    }

    private async Task<string?> FetchNpmLatestVersionAsync(string packageName, CancellationToken ct)
    {
        if (_registryCache.TryGetValue(packageName, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow)
        {
            return cached.Version;
        }

        string? latest = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(RegistryHttpTimeout);
            using var response = await _httpClient.GetAsync($"https://registry.npmjs.org/{packageName}/latest", cts.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
                if (doc.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String)
                {
                    latest = v.GetString();
                }
            }
        }
        catch
        {
            // Offline or blocked registry is non-fatal.
        }

        _registryCache[packageName] = (latest, DateTimeOffset.UtcNow.Add(RegistryCacheTtl));
        return latest;
    }

    internal static bool IsNewerSemver(string candidate, string current)
    {
        if (!TryParseSemverCore(candidate, out var cMaj, out var cMin, out var cPat, out var cPre) ||
            !TryParseSemverCore(current, out var curMaj, out var curMin, out var curPat, out var curPre))
        {
            return false;
        }

        if (cMaj != curMaj) return cMaj > curMaj;
        if (cMin != curMin) return cMin > curMin;
        if (cPat != curPat) return cPat > curPat;
        return curPre && !cPre;
    }

    private static bool TryParseSemverCore(string raw, out int major, out int minor, out int patch, out bool isPrerelease)
    {
        major = minor = patch = 0;
        isPrerelease = false;
        var match = SemverRegex().Match(raw);
        if (!match.Success) return false;
        var value = match.Groups[1].Value;
        var dash = value.IndexOf('-', StringComparison.Ordinal);
        isPrerelease = dash >= 0;
        var core = dash >= 0 ? value[..dash] : value;
        var plus = core.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0) core = core[..plus];
        var parts = core.Split('.');
        return parts.Length == 3 &&
               int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out major) &&
               int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minor) &&
               int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch);
    }

    [GeneratedRegex(@"\b(\d+\.\d+\.\d+(?:-[A-Za-z0-9.-]+)?)\b", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SemverRegex();

    [GeneratedRegex(@"^\s*\[\s*mcp_servers\.(?:tlbx|""tlbx""|'tlbx')(?:\s*\]|\.)", RegexOptions.CultureInvariant | RegexOptions.Multiline, 1000)]
    private static partial Regex UnmanagedCodexTlbxTableRegex();

    public void Dispose()
    {
        _httpClient.Dispose();
    }
}
