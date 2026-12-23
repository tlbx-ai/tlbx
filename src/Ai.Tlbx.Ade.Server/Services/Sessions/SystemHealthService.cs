using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Services.Updates;
using Ai.Tlbx.Ade.Server.Settings;
using Ai.Tlbx.Ade.Server.Startup;
using Microsoft.Win32.SafeHandles;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed partial class SystemHealthService : IDisposable
{
    private static readonly TimeSpan VersionProbeCacheTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RegistryCacheTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ProcessProbeTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan UpdateProcessTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan RegistryHttpTimeout = TimeSpan.FromSeconds(3);

    private static readonly Dictionary<string, string> NpmRegistryPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        [AiCliProfileService.CodexProfile] = "@openai/codex",
        [AiCliProfileService.ClaudeProfile] = "@anthropic-ai/claude-code",
        ["copilot"] = "@github/copilot",
        ["opencode"] = "opencode-ai",
    };

    private static readonly HashSet<string> DeprecatedHealthProfiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "gemini"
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
            try
            {
                await _updateService.CheckForUpdateAsync().WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                // Offline or timed-out update check is non-fatal for System Health.
            }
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
        var harnessTasks = specs.Select(spec => ProbeHarnessSafeAsync(spec, userProfileDir, resolvedWorkspace, launcherPath, ct)).ToArray();
        var harnesses = (await Task.WhenAll(harnessTasks).ConfigureAwait(false)).ToList();

        var updateInfo = _updateService.LatestUpdate;
        var tlbxUpdateAvailable = updateInfo is { Available: true };

        var overall = "healthy";
        if (harnesses.Any(h => h.Installed && (h.Mcp.Status is "broken" or "outdated" or "warning" or "not_configured" || !string.IsNullOrEmpty(h.DependencyIssue))))
        {
            overall = "error";
        }
        else if (tlbxUpdateAvailable || harnesses.Any(h => h.Installed && (h.UpdateAvailable || h.OtherExecutablePaths.Length > 0)))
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

        var baseUrl = new UriBuilder("https", "localhost", _port).Uri.GetLeftPart(UriPartial.Authority);
        var options = new McpStdioOptions
        {
            Origin = new Uri(baseUrl.TrimEnd('/') + "/"),
            BaseUrl = baseUrl,
            CookieSeed = _authService.CreateSessionToken(),
            CertificateSha256 = cert.GetCertHashString(HashAlgorithmName.SHA256)
        };
        var storage = ResolveMcpStorageDirectory();
        var credentialsPath = TlbxMcpInstallation.GetCredentialsPath(workspace, storage, options);
        string writtenPath;
        try
        {
            GrantInteractiveUserStorageAccess(Path.GetDirectoryName(credentialsPath)!);
            writtenPath = RunAsInteractiveUser(() => WriteMcpSetup(profile, workspace, storage, options, command, prefix, configPath, credentialsPath));
        }
        catch (Exception ex)
        {
            return new SystemHealthRepairResponseDto
            {
                Success = false,
                Message = $"MCP setup failed: {ex.Message}",
                ConfigPath = configPath
            };
        }

        var report = await GetHealthAsync(workspace, refresh: true, ct).ConfigureAwait(false);
        return new SystemHealthRepairResponseDto
        {
            Success = true,
            Message = profile == AiCliProfileService.ClaudeProfile
                ? $"Configured tlbx MCP in {writtenPath}. Restart or resume Claude in this project and approve the tlbx server when asked."
                : $"Configured tlbx MCP in {writtenPath}. Restart or resume Codex in this project to load it.",
            ConfigPath = writtenPath,
            Report = report
        };
    }

    private static string WriteMcpSetup(
        string profile, string workspace, string storage, McpStdioOptions options, string command, string[] prefix,
        string configPath, string credentialsPath)
    {
        var previousConfig = File.Exists(configPath) ? File.ReadAllBytes(configPath) : null;
        try
        {
            if (profile == AiCliProfileService.ClaudeProfile && previousConfig is not null)
            {
                RemoveForeignClaudeTlbxEntry(configPath, credentialsPath);
            }

            // Defensively handle an unmanaged [mcp_servers.tlbx] table in .codex/config.toml
            // by removing only that table before TlbxMcpInstallation writes the managed block.
            if (profile == AiCliProfileService.CodexProfile && previousConfig is not null)
            {
                var existing = File.ReadAllText(configPath);
                if (!existing.Contains("# BEGIN tlbx managed MCP", StringComparison.Ordinal) &&
                    UnmanagedCodexTlbxTableRegex().IsMatch(existing))
                {
                    File.WriteAllText(configPath, RemoveUnmanagedCodexTlbxTable(existing), new UTF8Encoding(false));
                }
            }

            DeleteUnreadableCredentials(credentialsPath);
            return TlbxMcpInstallation.Install(profile, workspace, storage, options, command, prefix);
        }
        catch
        {
            if (previousConfig is not null) File.WriteAllBytes(configPath, previousConfig);
            throw;
        }
    }

    /// <summary>Removes only a tlbx entry that uses other credentials. Other MCP servers stay untouched.</summary>
    internal static void RemoveForeignClaudeTlbxEntry(string configPath, string credentialsPath)
    {
        if (JsonNode.Parse(File.ReadAllText(configPath)) is not JsonObject root ||
            root["mcpServers"] is not JsonObject servers ||
            servers["tlbx"] is not { } entry)
        {
            return;
        }

        var managed = entry is JsonObject && entry["args"] is JsonArray args &&
            args.Any(value => value is JsonValue text && text.TryGetValue<string>(out var argument) && argument == credentialsPath);
        if (managed) return;

        servers.Remove("tlbx");
        File.WriteAllText(configPath, TlbxMcpInstallation.FormatJson(root), new UTF8Encoding(false));
    }

    // The installer refuses credentials it cannot validate. The installer replaces readable ones itself.
    internal static void DeleteUnreadableCredentials(string credentialsPath)
    {
        try
        {
            if (File.Exists(credentialsPath)) _ = McpStdioOptions.ReadCredentialsFile(credentialsPath);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or JsonException)
        {
            File.Delete(credentialsPath);
        }
    }

    private T RunAsInteractiveUser<T>(Func<T> action)
    {
        if (!OperatingSystem.IsWindows() || !_settingsService.IsRunningAsService) return action();

#if WINDOWS
        var settings = _settingsService.Load();
        if (!TtyHostSpawner.TryGetUserToken(settings.RunAsUser, settings.RunAsUserSid, out var rawToken, out _))
        {
            throw new InvalidOperationException("The Windows user session is unavailable. Sign in to Windows and try again.");
        }

        using var token = new SafeAccessTokenHandle(rawToken);
        return WindowsIdentity.RunImpersonated(token, action);
#else
        return action();
#endif
    }

    /// <summary>Opens storage which an earlier repair created for the service account only.</summary>
    private void GrantInteractiveUserStorageAccess(string credentialsDirectory)
    {
        if (!OperatingSystem.IsWindows() || !_settingsService.IsRunningAsService) return;

        var userSid = RunAsInteractiveUser(() => OperatingSystem.IsWindows() ? WindowsIdentity.GetCurrent().User : null)
            ?? throw new InvalidOperationException("Cannot identify the Windows user.");
        var storage = Path.GetDirectoryName(credentialsDirectory)!;
        foreach (var directory in new[] { Path.GetDirectoryName(storage)!, storage, credentialsDirectory })
        {
            if (Directory.Exists(directory) && !RunAsInteractiveUser(() => CanListDirectory(directory)))
            {
                DirectoryAccessGrant.Apply(directory, userSid);
            }
        }
    }

    private static bool CanListDirectory(string directory)
    {
        try
        {
            _ = Directory.GetFileSystemEntries(directory);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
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
            if (DeprecatedHealthProfiles.Contains(def.Profile))
                continue;
            if (specs.Any(s => string.Equals(s.Profile, def.Profile, StringComparison.OrdinalIgnoreCase)))
                continue;
            specs.Add(new(def.Profile, def.Name, "ACP", def.CommandName, RequiresNode: false));
        }
        return specs;
    }

    private async Task<HarnessHealthDto> ProbeHarnessSafeAsync(
        HarnessSpec spec,
        string? userProfileDir,
        string? workspace,
        string stableLauncherPath,
        CancellationToken ct)
    {
        try
        {
            return await ProbeHarnessAsync(spec, userProfileDir, workspace, stableLauncherPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new HarnessHealthDto
            {
                Profile = spec.Profile,
                Name = spec.Name,
                Protocol = spec.Protocol,
                Installed = false,
                DependencyIssue = $"Health probe failed: {ex.Message}",
                Mcp = new HarnessMcpWiringDto
                {
                    Status = "warning",
                    Detail = "Probe failed temporarily."
                }
            };
        }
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
        var updateSpec = ResolveHarnessUpdateSpec(spec.Profile, exePath);
        string? updateCommand = updateSpec?.DisplayCommand;

        if (installed && exePath is not null)
        {
            var versionTask = ProbeExecutableVersionAsync(exePath, userProfileDir, ct);
            var latestTask = NpmRegistryPackages.TryGetValue(spec.Profile, out var pkgName)
                ? FetchNpmLatestVersionAsync(pkgName, ct)
                : Task.FromResult<string?>(null);

            await Task.WhenAll(versionTask, latestTask).ConfigureAwait(false);
            installedVersion = await versionTask.ConfigureAwait(false);
            latestVersion = await latestTask.ConfigureAwait(false);
        }

        var updateAvailable = installedVersion is not null &&
                              latestVersion is not null &&
                              IsNewerSemver(latestVersion, installedVersion);

        if (string.Equals(spec.Profile, "antigravity", StringComparison.Ordinal) &&
            AntigravityUsageReader.BuildOutdatedVersionWarning(installedVersion) is { } agyWarning)
        {
            dependencyIssue ??= agyWarning;
            updateAvailable = true;
        }

        var mcp = InspectMcpWiringAsInteractiveUser(spec.Profile, installed, workspace, stableLauncherPath);

        return new HarnessHealthDto
        {
            Profile = spec.Profile,
            Name = spec.Name,
            Protocol = spec.Protocol,
            Installed = installed,
            ExecutablePath = exePath,
            OtherExecutablePaths = exePath is null ? [] : AiCliCommandLocator.FindOtherUnixInstallations(spec.CommandName, exePath, userProfileDir),
            InstalledVersion = installedVersion,
            LatestVersion = latestVersion,
            UpdateAvailable = updateAvailable,
            UpdateCommand = updateCommand,
            DependencyIssue = dependencyIssue,
            Mcp = mcp
        };
    }

    private HarnessMcpWiringDto InspectMcpWiringAsInteractiveUser(
        string profile, bool installed, string? workspace, string stableLauncherPath)
    {
        try
        {
            return RunAsInteractiveUser(() => InspectMcpWiring(profile, installed, workspace, stableLauncherPath));
        }
        catch (InvalidOperationException ex)
        {
            return new HarnessMcpWiringDto { Status = "warning", Detail = ex.Message };
        }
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

    private const string ClaudeNotConfiguredDetail =
        "No tlbx entry in .mcp.json. Claude in a terminal has no tlbx MCP here; Agent Controller sessions receive it automatically.";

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
                Detail = "Agent Controller sessions receive MCP automatically. Open a workspace session to check the terminal setup."
            };
        }

        var configPath = Path.Combine(workspace, ".mcp.json");
        if (!File.Exists(configPath))
        {
            return new HarnessMcpWiringDto
            {
                Status = "not_configured",
                ConfigPath = configPath,
                CanRepair = true,
                Detail = ClaudeNotConfiguredDetail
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
                    Status = "not_configured",
                    ConfigPath = configPath,
                    CanRepair = true,
                    Detail = ClaudeNotConfiguredDetail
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

            var wiring = EvaluateConfiguredMcp(configPath, command, credentialsFile, stableLauncherPath, canRepair: true);
            if (wiring.Status == "ok")
            {
                wiring.Detail += ". Claude loads it after you approve the tlbx server for this project (/mcp).";
            }
            return wiring;
        }
        catch (Exception ex)
        {
            return new HarnessMcpWiringDto
            {
                Status = "broken",
                ConfigPath = configPath,
                CanRepair = false,
                Detail = $"Could not read .mcp.json; correct the file first: {ex.Message}"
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
            string? problem = null;
            try
            {
                _ = McpStdioOptions.ReadCredentialsFile(credentialsFile);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                problem = $"Credentials file missing: {credentialsFile}";
            }
            catch (UnauthorizedAccessException ex)
            {
                problem = $"Your user account cannot use the MCP credentials: {ex.Message}";
            }
            catch (Exception ex)
            {
                problem = $"Credentials file invalid: {ex.Message}";
            }

            if (problem is not null)
            {
                return new HarnessMcpWiringDto
                {
                    Status = "broken",
                    ConfigPath = configPath,
                    CommandPath = command,
                    CanRepair = canRepair,
                    Detail = problem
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

    private async Task<string?> ProbeExecutableVersionAsync(string exePath, string? userProfileDir, CancellationToken ct)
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
            using var handle = StartHarnessProcess(exePath, ["--version"], userProfileDir);
            if (handle is not null)
            {
                var process = handle.Process;
                handle.Input.Close();
                var stdoutTask = handle.Output.ReadToEndAsync(cts.Token);
                var stderrTask = handle.Error.ReadToEndAsync(cts.Token);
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

    internal sealed record HarnessUpdateSpec(string Executable, string[] Arguments, string DisplayCommand);

    internal static HarnessUpdateSpec? ResolveHarnessUpdateSpec(string profile, string? exePath, string? resolvedTargetPath = null)
    {
        var normalized = profile.Trim().ToLowerInvariant();
        var effectiveTarget = resolvedTargetPath ?? TryResolveFinalTargetPath(exePath);
        var isNpmInstall = IsNodeModulesPath(effectiveTarget) || IsNodeModulesPath(exePath);
        var isNpmShim = isNpmInstall || (exePath is not null && (exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || exePath.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)));
        var unixNpmPrefix = TryExtractUnixNpmPrefix(effectiveTarget);

        return normalized switch
        {
            AiCliProfileService.CodexProfile => !isNpmInstall && IsHomebrewManagedPath(exePath, effectiveTarget)
                ? new("brew", ["upgrade", "codex"], "brew upgrade codex")
                : BuildNpmGlobalUpdateSpec("@openai/codex@latest", unixNpmPrefix),
            AiCliProfileService.ClaudeProfile => isNpmShim
                ? BuildNpmGlobalUpdateSpec("@anthropic-ai/claude-code@latest", unixNpmPrefix)
                : !string.IsNullOrWhiteSpace(exePath)
                    ? new(exePath, ["update"], "claude update")
                    : BuildNpmGlobalUpdateSpec("@anthropic-ai/claude-code@latest", unixNpmPrefix),
            "copilot" => isNpmShim
                ? BuildNpmGlobalUpdateSpec("@github/copilot@latest", unixNpmPrefix)
                : new(exePath ?? "copilot", ["update"], "copilot update"),
            "antigravity" => new(exePath ?? "agy", ["update"], "agy update"),
            "grok" => new(exePath ?? "grok", ["update"], "grok update"),
            "opencode" => exePath is not null && exePath.Contains("chocolatey", StringComparison.OrdinalIgnoreCase)
                ? new("choco", ["upgrade", "opencode", "-y"], "choco upgrade opencode -y")
                : !isNpmInstall && IsHomebrewManagedPath(exePath, effectiveTarget)
                    ? new("brew", ["upgrade", "opencode"], "brew upgrade opencode")
                    : BuildNpmGlobalUpdateSpec("opencode-ai@latest", unixNpmPrefix),
            _ => null
        };
    }

    private static HarnessUpdateSpec BuildNpmGlobalUpdateSpec(string packageSpec, string? unixPrefix)
    {
        if (!string.IsNullOrWhiteSpace(unixPrefix))
        {
            return new("npm", ["install", "-g", "--prefix", unixPrefix, packageSpec], $"npm install -g --prefix {unixPrefix} {packageSpec}");
        }

        return new("npm", ["install", "-g", packageSpec], $"npm install -g {packageSpec}");
    }

    private static string? TryResolveFinalTargetPath(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        try
        {
            if (!File.Exists(exePath)) return null;
            var target = File.ResolveLinkTarget(exePath, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(exePath);
            var directory = Path.GetDirectoryName(target);
            if (directory is not null && Directory.ResolveLinkTarget(directory, returnFinalTarget: true) is { } resolvedDir)
            {
                target = Path.Combine(resolvedDir.FullName, Path.GetFileName(target));
            }

            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsNodeModulesPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/node_modules/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHomebrewManagedPath(string? exePath, string? resolvedTargetPath)
    {
        static bool Matches(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var normalized = value.Replace('\\', '/');
            return normalized.StartsWith("/opt/homebrew/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("/usr/local/Cellar/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("/usr/local/Caskroom/", StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith("/home/linuxbrew/.linuxbrew/", StringComparison.OrdinalIgnoreCase);
        }

        return Matches(resolvedTargetPath) || Matches(exePath);
    }

    internal static string? TryExtractUnixNpmPrefix(string? resolvedTargetPath)
    {
        if (string.IsNullOrWhiteSpace(resolvedTargetPath)) return null;
        var normalized = resolvedTargetPath.Replace('\\', '/');
        if (!normalized.StartsWith("/", StringComparison.Ordinal)) return null;

        const string marker = "/lib/node_modules/";
        var idx = normalized.IndexOf(marker, StringComparison.Ordinal);
        if (idx <= 0) return null;

        var prefix = normalized[..idx];
        // Keep standard system/Homebrew prefixes implicit so npm uses its native prefix cleanly.
        if (prefix is "/usr" or "/usr/local" or "/opt/homebrew") return null;
        return prefix;
    }

    public async Task<SystemHealthUpdateResponseDto> UpdateHarnessAsync(SystemHealthUpdateRequestDto request, CancellationToken ct)
    {
        var profile = request.Profile?.Trim().ToLowerInvariant() ?? string.Empty;
        var settings = _settingsService.Load();
        var userProfileDir = AppServerControlHostEnvironmentResolver.ResolveWindowsProfileDirectory(
            settings.RunAsUser,
            settings.RunAsUserSid);

        var specs = BuildHarnessSpecs();
        var harnessSpec = specs.FirstOrDefault(s => string.Equals(s.Profile, profile, StringComparison.OrdinalIgnoreCase));
        if (harnessSpec is null)
        {
            return new SystemHealthUpdateResponseDto
            {
                Success = false,
                Message = $"Unknown or unsupported harness profile '{profile}'."
            };
        }

        var exePath = AiCliCommandLocator.FindExecutableInPath(harnessSpec.CommandName, userProfileDir);
        var beforeVersion = !string.IsNullOrWhiteSpace(exePath)
            ? await ProbeExecutableVersionAsync(exePath, userProfileDir, ct).ConfigureAwait(false)
            : null;
        var updateSpec = ResolveHarnessUpdateSpec(profile, exePath);
        if (updateSpec is null)
        {
            return new SystemHealthUpdateResponseDto
            {
                Success = false,
                Message = $"No automatic updater is configured for {harnessSpec.Name}."
            };
        }

        var toolExe = Path.IsPathFullyQualified(updateSpec.Executable)
            ? updateSpec.Executable
            : AiCliCommandLocator.FindExecutableInPath(updateSpec.Executable, userProfileDir);

        if (string.IsNullOrWhiteSpace(toolExe))
        {
            return new SystemHealthUpdateResponseDto
            {
                Success = false,
                Command = updateSpec.DisplayCommand,
                BeforeVersion = beforeVersion,
                ExecutablePath = exePath,
                Message = $"Updater '{updateSpec.Executable}' not found in PATH or standard tool directories ({updateSpec.DisplayCommand})."
            };
        }

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(UpdateProcessTimeout);
            using var handle = StartHarnessProcess(toolExe, updateSpec.Arguments, userProfileDir, out var startFailure);
            if (handle is null)
            {
                var detail = string.IsNullOrWhiteSpace(startFailure) ? "" : $": {startFailure}";
                return new SystemHealthUpdateResponseDto
                {
                    Success = false,
                    Command = updateSpec.DisplayCommand,
                    BeforeVersion = beforeVersion,
                    ExecutablePath = exePath,
                    Message = $"Could not start updater '{updateSpec.DisplayCommand}'{detail}"
                };
            }

            var process = handle.Process;
            handle.Input.Close();
            var stdoutTask = handle.Output.ReadToEndAsync(cts.Token);
            var stderrTask = handle.Error.ReadToEndAsync(cts.Token);
            try
            {
                await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
                return new SystemHealthUpdateResponseDto
                {
                    Success = false,
                    Command = updateSpec.DisplayCommand,
                    Message = string.Create(CultureInfo.InvariantCulture, $"Update timed out after {(int)UpdateProcessTimeout.TotalSeconds}s.")
                };
            }

            var combined = ((await stdoutTask.ConfigureAwait(false)) + "\n" + (await stderrTask.ConfigureAwait(false))).Trim();
            if (combined.Length > 1500) combined = combined[^1500..];

            var workspace = ResolveWorkspaceDirectory(request.Workspace);
            var report = await GetHealthAsync(workspace, refresh: true, ct).ConfigureAwait(false);
            var afterHarness = report.Harnesses
                .FirstOrDefault(h => string.Equals(h.Profile, profile, StringComparison.OrdinalIgnoreCase));
            var afterVersion = afterHarness?.InstalledVersion;
            var ok = process.ExitCode == 0;
            var versionUnchanged = ok &&
                afterHarness?.UpdateAvailable == true &&
                !string.IsNullOrWhiteSpace(beforeVersion) &&
                !string.IsNullOrWhiteSpace(afterVersion) &&
                string.Equals(beforeVersion, afterVersion, StringComparison.OrdinalIgnoreCase);
            string message;
            if (!ok)
            {
                message = string.Create(CultureInfo.InvariantCulture, $"Updater exited with code {process.ExitCode} ({updateSpec.DisplayCommand}).");
            }
            else if (versionUnchanged)
            {
                var expected = !string.IsNullOrWhiteSpace(afterHarness?.LatestVersion)
                    ? $"v{afterHarness!.LatestVersion}"
                    : "a newer version";
                message = $"Updater exited 0, but {harnessSpec.Name} is still v{afterVersion} (expected {expected}).";
            }
            else if (!string.IsNullOrWhiteSpace(beforeVersion) &&
                     !string.IsNullOrWhiteSpace(afterVersion) &&
                     !string.Equals(beforeVersion, afterVersion, StringComparison.OrdinalIgnoreCase))
            {
                message = $"Updated {harnessSpec.Name}: v{beforeVersion} → v{afterVersion}.";
            }
            else if (!string.IsNullOrWhiteSpace(afterVersion))
            {
                message = $"{harnessSpec.Name} is up to date (v{afterVersion}).";
            }
            else
            {
                message = $"Updated {harnessSpec.Name} cleanly ({updateSpec.DisplayCommand}).";
            }

            return new SystemHealthUpdateResponseDto
            {
                Success = ok && !versionUnchanged,
                Command = updateSpec.DisplayCommand,
                Output = combined,
                Message = message,
                BeforeVersion = beforeVersion,
                AfterVersion = afterVersion,
                ExecutablePath = afterHarness?.ExecutablePath ?? exePath,
                VersionUnchanged = versionUnchanged,
                Report = report
            };
        }
        catch (Exception ex)
        {
            return new SystemHealthUpdateResponseDto
            {
                Success = false,
                Command = updateSpec.DisplayCommand,
                BeforeVersion = beforeVersion,
                ExecutablePath = exePath,
                Message = $"Update failed safely: {ex.Message}"
            };
        }
    }

    private TtyHostSpawner.RedirectedProcessHandle? StartHarnessProcess(
        string exePath, string[] arguments, string? userProfileDir)
        => StartHarnessProcess(exePath, arguments, userProfileDir, out _);

    private TtyHostSpawner.RedirectedProcessHandle? StartHarnessProcess(
        string exePath, string[] arguments, string? userProfileDir, out string? startFailure)
    {
        var settings = _settingsService.Load();
        var workingDirectory = !string.IsNullOrWhiteSpace(userProfileDir) && Directory.Exists(userProfileDir)
            ? userProfileDir
            : Environment.CurrentDirectory;
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var paths = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            AppServerControlHostEnvironmentResolver.ApplyProfileEnvironment(environment, userProfileDir, paths);
            if (exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                exePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
            {
                arguments = ["/d", "/s", "/c", exePath, .. arguments];
                exePath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            }
        }
        else
        {
            paths.AddRange(BuildUnixProcessPathEntries(exePath, userProfileDir));
        }

        return TtyHostSpawner.TryStartRedirectedProcess(
            exePath, arguments, workingDirectory, environment, paths,
            settings.RunAsUser, settings.RunAsUserSid, out var handle, out startFailure) ? handle : null;
    }

    internal static IReadOnlyList<string> BuildUnixProcessPathEntries(string exePath, string? userProfileDir)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();

        static void AddIfPresent(List<string> target, HashSet<string> dedup, string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var trimmed = dir.Trim();
            if (trimmed.Length > 0 && dedup.Add(trimmed)) target.Add(trimmed);
        }

        if (Path.IsPathFullyQualified(exePath))
        {
            AddIfPresent(result, seen, Path.GetDirectoryName(exePath));
        }

        foreach (var dir in AiCliCommandLocator.GetUserCommandDirectories(userProfileDir))
        {
            AddIfPresent(result, seen, dir);
        }

        foreach (var dir in AiCliCommandLocator.GetWellKnownUnixCommandDirectories())
        {
            AddIfPresent(result, seen, dir);
        }

        return result;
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
