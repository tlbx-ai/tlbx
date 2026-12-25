using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Ai.Tlbx.Ade.Common.Identity;
using System.Text;
using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Settings;

using Ai.Tlbx.Ade.Server.Services.Updates;
using Ai.Tlbx.Ade.Server.Services.Secrets;
using Ai.Tlbx.Ade.Server.Services.Policy;
using System.Text.Json;
namespace Ai.Tlbx.Ade.Server.Startup;

public static class CliCommands
{
    public static bool HandleSpecialCommands(string[] args)
    {
        var runtimeOptions = ArgumentParser.ParseOptions(args);
        runtimeOptions.ApplyProcessEnvironment();

        if (args.Length > 0 && args[0] == "connect-worker")
        {
            Environment.ExitCode = Services.Connect.ConnectTransportWorker.Run(args[1..]);
            return true;
        }

        if (args.Length > 0 && args[0] == "mcp-process-worker")
        {
            Environment.ExitCode = Services.Mcp.TlbxMcpIsolatedProcessTool.RunWorker(args[1..]);
            return true;
        }

#if WINDOWS
        if (args.Length > 0 && args[0] == "computer-use-worker" && OperatingSystem.IsWindows())
        {
            Environment.ExitCode = Services.ComputerUse.WindowsComputerUseBackend.RunWorkerCli(args[1..]);
            return true;
        }
#endif

        if (args.Length > 0 && args[0] == "mcp")
        {
            Environment.ExitCode = Services.Mcp.TlbxMcpStdioCommand.Run(args[1..]);
            return true;
        }

        var clipboardWriteImageIdx = Array.IndexOf(args, "--clipboard-write-image");
        if (clipboardWriteImageIdx >= 0)
        {
            HandleClipboardWriteImage(args, clipboardWriteImageIdx);
            return true;
        }

        if (args.Contains("--policy-status", StringComparer.Ordinal))
        {
            HandlePolicyStatus(args.Contains("--json", StringComparer.Ordinal));
            return true;
        }

        if (args.Contains("--policy-dump", StringComparer.Ordinal))
        {
            HandlePolicyDump();
            return true;
        }

        var writePolicyIdx = Array.IndexOf(args, "--write-corporate-policy");
        if (writePolicyIdx >= 0)
        {
            HandleWriteCorporatePolicy(args, writePolicyIdx);
            return true;
        }

        if (args.Contains("--disable-mods", StringComparer.Ordinal))
        {
            var settingsService = new SettingsService();
            var modStorage = new Services.Mods.ModStorageService(settingsService);
            var disabled = modStorage.DisableAllMods();
            Console.WriteLine(disabled > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Disabled {disabled} UI mod(s) in '{modStorage.ModsRootDirectory}'.")
                : "No enabled UI mods found.");
            return true;
        }

        if (args.Contains("--check-update", StringComparer.Ordinal))
        {
            using var updateService = new UpdateService();
            var update = updateService.CheckForUpdateAsync().GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(update?.CheckError))
            {
                Console.Error.WriteLine($"Failed to check for updates: {update.CheckError}");
                Environment.ExitCode = 1;
                return true;
            }
            if (update is not null && update.Available)
            {
                Console.WriteLine($"Update available: {update.CurrentVersion} -> {update.LatestVersion}");
                Console.WriteLine($"Download: {update.ReleaseUrl}");
            }
            else
            {
                Console.WriteLine($"You are running the latest version ({updateService.CurrentVersion})");
            }
            return true;
        }

        if (args.Contains("--update", StringComparer.Ordinal) || args.Contains("--apply-update", StringComparer.Ordinal))
        {
            if (UpdateService.IsSharedRuntimeHost(UpdateService.GetCurrentBinaryPath()))
            {
                Console.Error.WriteLine(UpdateService.SourceUpdateMessage);
                return true;
            }

            using var updateService = new UpdateService();
            Console.WriteLine("Checking for updates...");
            var update = updateService.CheckForUpdateAsync().GetAwaiter().GetResult();
            if (!string.IsNullOrWhiteSpace(update?.CheckError))
            {
                Console.Error.WriteLine($"Failed to check for updates: {update.CheckError}");
                Environment.ExitCode = 1;
                return true;
            }

            if (update is null || !update.Available)
            {
                Console.WriteLine($"You are running the latest version ({updateService.CurrentVersion})");
                return true;
            }

            Console.WriteLine($"Downloading and applying {update.LatestVersion}...");
            var settingsService = new SettingsService();
            var applyResult = updateService.ApplyUpdateAsync(settingsService, source: null).GetAwaiter().GetResult();
            if (!applyResult.Success)
            {
                Console.Error.WriteLine($"Failed to apply update: {applyResult.Message}");
                Environment.ExitCode = 1;
                return true;
            }
            Console.WriteLine(applyResult.Message);
            return true;
        }

        if (args.Contains("--version", StringComparer.Ordinal) || args.Contains("-v", StringComparer.Ordinal))
        {
            Console.WriteLine(GetVersion());
            return true;
        }

        if (args.Contains("--help", StringComparer.Ordinal) || args.Contains("-h", StringComparer.Ordinal))
        {
            PrintHelp();
            return true;
        }

        if (args.Contains("--set-password", StringComparer.Ordinal))
        {
            Console.Error.Write("New password: ");
            var password = Console.IsInputRedirected ? ReadRedirectedSecret() : ReadPasswordMasked();
            var passwordError = AuthService.ValidateNewPassword(password);
            if (passwordError is not null)
            {
                Console.Error.WriteLine(passwordError);
                Environment.ExitCode = 1;
                return true;
            }

            var settingsService = new SettingsService();
            var settings = settingsService.Load();
            settings.PasswordHash = AuthService.HashPasswordStatic(password);
            settings.AuthenticationEnabled = true;
            settings.SessionSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            settingsService.Save(settings);
            Console.WriteLine("Password saved. Restart any running tlbx instance to close existing connections.");
            return true;
        }

        if (args.Contains("--fingerprint", StringComparer.Ordinal))
        {
            var settingsService = new SettingsService();
            var settings = settingsService.Load();
            var path = settings.CertificatePath ?? Path.Combine(
                settingsService.SettingsDirectory,
                TlbxProductIdentity.GetCertificateFileName(settingsService.SettingsDirectory));
            try
            {
                using var certificate = path.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".p12", StringComparison.OrdinalIgnoreCase)
                    ? X509CertificateLoader.LoadPkcs12FromFile(path, settings.CertificatePassword, X509KeyStorageFlags.EphemeralKeySet)
                    : X509CertificateLoader.LoadCertificateFromFile(path);
                Console.WriteLine("Configured HTTPS certificate SHA-256:");
                Console.WriteLine(BitConverter.ToString(certificate.GetCertHash(HashAlgorithmName.SHA256)).Replace('-', ':'));
                Console.WriteLine("Compare with the browser certificate viewer before entering your password.");
            }
            catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Could not read the configured certificate: {ex.Message}");
                Environment.ExitCode = 1;
            }
            return true;
        }

        if (args.Contains("--hash-password", StringComparer.Ordinal))
        {
            string password;
            if (Console.IsInputRedirected)
            {
                password = ReadRedirectedSecret();
            }
            else
            {
                Console.Error.Write("Enter password: ");
                password = ReadPasswordMasked();
            }

            // Hashing also supports existing short passwords; only password
            // creation/change commands apply the new-password minimum.
            if (string.IsNullOrEmpty(password) || password.Length > AuthService.MaximumPasswordLength)
            {
                Console.Error.WriteLine($"Error: Password must contain 1 to {AuthService.MaximumPasswordLength} characters");
                Environment.ExitCode = 1;
                return true;
            }

            // Use static hash method to avoid AuthService constructor side effects
            // (which tries to save session secrets and can fail on macOS under sudo)
            Console.WriteLine(AuthService.HashPasswordStatic(password));
            return true;
        }

        var writeSecretIdx = Array.IndexOf(args, "--write-secret");
        if (writeSecretIdx >= 0)
        {
            if (writeSecretIdx + 1 >= args.Length)
            {
                Console.Error.WriteLine("Error: --write-secret requires a key name");
                Console.Error.WriteLine("Usage: mt --write-secret <key> [--service-mode]");
                Console.Error.WriteLine("Keys: password_hash, session_secret, certificate_password");
                Environment.Exit(1);
            }

            var keyArg = args[writeSecretIdx + 1];
            var secretKey = keyArg switch
            {
                "password_hash" => SecretKeys.PasswordHash,
                "session_secret" => SecretKeys.SessionSecret,
                "certificate_password" => SecretKeys.CertificatePassword,
                _ => null
            };

            if (secretKey is null)
            {
                Console.Error.WriteLine($"Error: Unknown secret key '{keyArg}'");
                Console.Error.WriteLine("Valid keys: password_hash, session_secret, certificate_password");
                Environment.Exit(1);
            }

            string value;
            if (Console.IsInputRedirected)
            {
                value = ReadRedirectedSecret();
            }
            else
            {
                Console.Error.Write($"Enter {keyArg}: ");
                value = ReadPasswordMasked();
            }

            if (string.IsNullOrEmpty(value))
            {
                Console.Error.WriteLine("Error: Value cannot be empty");
                Environment.Exit(1);
            }

            var serviceMode = args.Contains("--service-mode", StringComparer.Ordinal);
            ISecretStorage secretStorage;
            if (serviceMode)
            {
                var settingsDir = runtimeOptions.SettingsDirectory;
                if (string.IsNullOrWhiteSpace(settingsDir))
                {
                    if (OperatingSystem.IsWindows())
                    {
                        settingsDir = TlbxProductIdentity.SelectSettingsDirectory(
                            TlbxProductIdentity.GetWindowsServiceSettingsDirectory(),
                            TlbxProductIdentity.GetLegacyWindowsServiceSettingsDirectory());
                    }
                    else
                    {
                        settingsDir = TlbxProductIdentity.SelectSettingsDirectory(
                            TlbxProductIdentity.UnixServiceSettingsDirectory,
                            TlbxProductIdentity.LegacyUnixServiceSettingsDirectory);
                    }
                }

                secretStorage = SecretStorageFactory.Create(settingsDir, isServiceMode: true);
            }
            else
            {
                var settingsService = new SettingsService();
                secretStorage = settingsService.SecretStorage;
            }

            secretStorage.SetSecret(secretKey, value);
            Console.WriteLine($"Secret '{keyArg}' stored successfully");
            return true;
        }

        if (args.Contains("--generate-cert", StringComparer.Ordinal))
        {
            var force = args.Contains("--force", StringComparer.Ordinal);
            var serviceMode = args.Contains("--service-mode", StringComparer.Ordinal);
            CertificateSetup.GenerateCertificateCommand(force, serviceMode);
            return true;
        }

        return false;
    }

    private static void HandleClipboardWriteImage(string[] args, int clipboardWriteImageIdx)
    {
        if (clipboardWriteImageIdx + 1 >= args.Length)
        {
            Console.Error.WriteLine("Error: --clipboard-write-image requires a file path");
            Environment.Exit(1);
        }

        var filePath = args[clipboardWriteImageIdx + 1];
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            Console.Error.WriteLine("Error: Clipboard source file not found");
            Environment.Exit(1);
        }

        var mimeType = TryGetFlagValue(args, "--mime");
        var success = WriteClipboardImageAsync(filePath, mimeType).GetAwaiter().GetResult();
        if (!success)
        {
            Environment.Exit(1);
        }
    }

    private static async Task<bool> WriteClipboardImageAsync(string filePath, string? mimeType)
    {
        var resolvedMimeType = ResolveMimeType(filePath, mimeType);
        if (resolvedMimeType is null)
        {
            Console.Error.WriteLine("Error: Unsupported clipboard image type");
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return await WriteClipboardImageWindowsAsync(filePath);
        }

        if (OperatingSystem.IsMacOS())
        {
            return await WriteClipboardImageMacOsDirectAsync(filePath);
        }

        if (OperatingSystem.IsLinux())
        {
            return await WriteClipboardImageLinuxAsync(filePath, resolvedMimeType);
        }

        Console.Error.WriteLine("Error: Clipboard image paste is not supported on this OS");
        return false;
    }

    private static async Task<bool> WriteClipboardImageWindowsAsync(string filePath)
    {
        var escapedPath = filePath.Replace("'", "''", StringComparison.Ordinal);
        var script =
            "Add-Type -AssemblyName System.Windows.Forms; " +
            "Add-Type -AssemblyName System.Drawing; " +
            $"$path = '{escapedPath}'; " +
            "$image = [System.Drawing.Image]::FromFile($path); " +
            "try { " +
            "  $data = New-Object System.Windows.Forms.DataObject; " +
            "  $data.SetData([System.Windows.Forms.DataFormats]::Bitmap, $image); " +
            "  $files = New-Object System.Collections.Specialized.StringCollection; " +
            "  [void]$files.Add($path); " +
            "  $data.SetFileDropList($files); " +
            "  [System.Windows.Forms.Clipboard]::SetDataObject($data, $true); " +
            "} finally { " +
            "  $image.Dispose(); " +
            "}";

        var encodedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var result = await RunProcessCaptureAsync("powershell.exe", ["-NoProfile", "-STA", "-EncodedCommand", encodedScript]);
        if (result.Started && result.ExitCode == 0)
        {
            return true;
        }

        var error = string.IsNullOrWhiteSpace(result.Stderr)
            ? (result.Started ? string.Create(CultureInfo.InvariantCulture, $"powershell.exe exited with code {result.ExitCode}") : result.Error)
            : result.Stderr.Trim();
        Console.Error.WriteLine(error);
        return false;
    }

    private static async Task<bool> WriteClipboardImageMacOsDirectAsync(string filePath)
    {
        var escapedPath = filePath.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        var script = $"set the clipboard to (read (POSIX file \"{escapedPath}\") as picture)";
        var result = await RunProcessCaptureAsync("/usr/bin/osascript", ["-e", script]);
        if (result.Started && result.ExitCode == 0)
        {
            return true;
        }

        var error = string.IsNullOrWhiteSpace(result.Stderr)
            ? (result.Started ? string.Create(CultureInfo.InvariantCulture, $"/usr/bin/osascript exited with code {result.ExitCode}") : result.Error)
            : result.Stderr.Trim();
        Console.Error.WriteLine(error);
        return false;
    }

    private static async Task<bool> WriteClipboardImageLinuxAsync(string filePath, string mimeType)
    {
        var waylandResult = await RunProcessCaptureAsync(
            "wl-copy",
            ["--type", mimeType],
            standardInputFilePath: filePath);
        if (waylandResult.Started && waylandResult.ExitCode == 0)
        {
            return true;
        }

        var xclipResult = await RunProcessCaptureAsync(
            "xclip",
            ["-selection", "clipboard", "-t", mimeType, "-i", filePath]);
        if (xclipResult.Started && xclipResult.ExitCode == 0)
        {
            return true;
        }

        var error = !string.IsNullOrWhiteSpace(xclipResult.Stderr)
            ? xclipResult.Stderr.Trim()
            : !string.IsNullOrWhiteSpace(waylandResult.Stderr)
                ? waylandResult.Stderr.Trim()
                : xclipResult.Started
                    ? string.Create(CultureInfo.InvariantCulture, $"xclip exited with code {xclipResult.ExitCode}")
                    : waylandResult.Started
                        ? string.Create(CultureInfo.InvariantCulture, $"wl-copy exited with code {waylandResult.ExitCode}")
                        : xclipResult.Error;
        Console.Error.WriteLine(error);
        return false;
    }

    private static async Task<(bool Started, int ExitCode, string Stdout, string Stderr, string Error)> RunProcessCaptureAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string? standardInputFilePath = null)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = standardInputFilePath is not null
                }
            };

            foreach (var argument in arguments)
            {
                process.StartInfo.ArgumentList.Add(argument);
            }

            process.Start();

            if (standardInputFilePath is not null)
            {
                await using var inputFile = File.OpenRead(standardInputFilePath);
                await inputFile.CopyToAsync(process.StandardInput.BaseStream);
                await process.StandardInput.FlushAsync();
                process.StandardInput.Close();
            }

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var stdout = await process.StandardOutput.ReadToEndAsync();
            var stderr = await process.StandardError.ReadToEndAsync();
            return (true, process.ExitCode, stdout, stderr, string.Empty);
        }
        catch (Exception ex)
        {
            return (false, -1, string.Empty, string.Empty, ex.Message);
        }
    }

    private static string? ResolveMimeType(string filePath, string? mimeType)
    {
        if (!string.IsNullOrWhiteSpace(mimeType) &&
            mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeMimeType(mimeType);
        }

        return Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" => "image/jpeg",
            ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            ".tif" => "image/tiff",
            ".tiff" => "image/tiff",
            _ => null
        };
    }

    private static string NormalizeMimeType(string mimeType)
    {
        var normalized = mimeType.Trim().ToLowerInvariant();
        return normalized == "image/jpg" ? "image/jpeg" : normalized;
    }

    private static string? TryGetFlagValue(string[] args, string flag)
    {
        var idx = Array.IndexOf(args, flag);
        if (idx < 0 || idx + 1 >= args.Length)
        {
            return null;
        }

        return args[idx + 1];
    }

    public static void PrintHelp()
    {
        Console.WriteLine($"tlbx {GetVersion()} — browser control station");
        Console.WriteLine();
        Console.WriteLine("Usage: mt [options]");
        Console.WriteLine();
        Console.WriteLine("Options:");
        Console.WriteLine("  --port <port>       Set listening port (default: 2000)");
        Console.WriteLine("  --bind <address>    Set bind address (default: 0.0.0.0)");
        Console.WriteLine("  --version, -v       Show version");
        Console.WriteLine("  --help, -h          Show this help");
        Console.WriteLine("  --set-password      Set/reset the password locally (masked prompt or stdin)");
        Console.WriteLine("  --fingerprint       Show the configured HTTPS certificate SHA-256");
        Console.WriteLine("  --hash-password     Hash a password (reads from stdin)");
        Console.WriteLine("  --write-secret <k>  Store secret (reads value from stdin)");
        Console.WriteLine("                      Keys: password_hash, session_secret, certificate_password");
        Console.WriteLine("  --generate-cert     Generate HTTPS certificate (add --service-mode for service install)");
        Console.WriteLine("  --apply-update      Download and apply latest update");
        Console.WriteLine("  --policy-status     Inspect active OS enterprise policy (add --json for machine output)");
        Console.WriteLine("  --policy-dump       Dump effective enterprise policy JSON");
        Console.WriteLine("  --write-corporate-policy <profile>  Install an OS-protected corporate policy (admin/root)");
        Console.WriteLine("                      Profiles: airgapped, workstation-ai, selfhosted-link, agentic-lab, break-glass");
        Console.WriteLine();
        Console.WriteLine("Password Recovery:");
        Console.WriteLine("  If you forget your password:");
        Console.WriteLine("  1. Stop the tlbx service");
        Console.WriteLine("  2. Run tlbx --set-password with the same settings directory/service identity");
        Console.WriteLine("  3. Restart tlbx; existing login sessions are invalidated");
        Console.WriteLine();
        Console.WriteLine("Settings locations:");
        Console.WriteLine("  Service: %ProgramData%\\tlbx\\settings.json (Windows)");
        Console.WriteLine("           /usr/local/etc/tlbx/settings.json (Unix)");
        Console.WriteLine("  User:    ~/.tlbx/settings.json");
    }

    private static void HandlePolicyStatus(bool asJson)
    {
        try
        {
            var result = EnterprisePolicyLoader.LoadFromOs();
            var service = new EffectivePolicyService(result);
            var status = service.ToCliStatusOutput();
            if (asJson)
            {
                Console.WriteLine(JsonSerializer.Serialize(status, EnterprisePolicyJsonContext.Default.PolicyStatusCliOutput));
                return;
            }

            Console.WriteLine($"Corporate Managed: {(status.IsCorporateManaged ? "Yes" : "No (Pedestrian Mode)")}");
            Console.WriteLine($"Policy Source:     {status.Source}{(string.IsNullOrWhiteSpace(status.SourceDetail) ? "" : $" ({status.SourceDetail})")}");
            if (!status.IsCorporateManaged)
            {
                return;
            }

            Console.WriteLine($"Organization:      {status.OrganizationName ?? "Organization"}");
            if (!string.IsNullOrWhiteSpace(status.ProfileName))
            {
                Console.WriteLine($"Profile:           {status.ProfileName}");
            }
            Console.WriteLine($"Egress Mode:       {status.EgressMode}");
            Console.WriteLine($"Signature Verified:{(status.SignatureVerified ? " Yes" : " No")}");
            Console.WriteLine($"Audit Logging:     {(status.AuditEnabled ? "Enabled" : "Disabled")}");
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Locked Settings:   {status.LockedSettingCount}"));
            if (status.DisabledCapabilities.Count > 0)
            {
                Console.WriteLine($"Disabled:          {string.Join(", ", status.DisabledCapabilities)}");
            }
        }
        catch (EnterprisePolicyLoadException ex)
        {
            Console.Error.WriteLine($"POLICY_LOAD_ERROR ({ex.PolicySource}): {ex.Message}");
            Environment.ExitCode = EnterprisePolicy.FailClosedExitCode;
        }
    }

    private static void HandlePolicyDump()
    {
        try
        {
            var result = EnterprisePolicyLoader.LoadFromOs();
            Console.WriteLine(JsonSerializer.Serialize(result.Policy, EnterprisePolicyJsonContext.Default.EnterprisePolicy));
        }
        catch (EnterprisePolicyLoadException ex)
        {
            Console.Error.WriteLine($"POLICY_LOAD_ERROR ({ex.PolicySource}): {ex.Message}");
            Environment.ExitCode = EnterprisePolicy.FailClosedExitCode;
        }
    }

    private static void HandleWriteCorporatePolicy(string[] args, int idx)
    {
        var profile = idx + 1 < args.Length ? args[idx + 1] : null;
        if (string.IsNullOrWhiteSpace(profile) || profile.StartsWith("--", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("Error: --write-corporate-policy requires a profile name.");
            Console.Error.WriteLine($"Valid profiles: {string.Join(", ", EnterprisePolicyProfiles.ValidProfileNames)}");
            Environment.ExitCode = 1;
            return;
        }

        var org = TryGetFlagValue(args, "--org");
        var linkServer = TryGetFlagValue(args, "--link-server");
        var oidcIssuer = TryGetFlagValue(args, "--oidc-issuer");
        var oidcClientId = TryGetFlagValue(args, "--oidc-client-id");
        var outputPath = TryGetFlagValue(args, "--output");

        if (!EnterprisePolicyProfiles.TryCreate(profile, out var policy, org, linkServer, oidcIssuer, oidcClientId))
        {
            Console.Error.WriteLine($"Error: Unknown corporate policy profile '{profile}'.");
            Console.Error.WriteLine($"Valid profiles: {string.Join(", ", EnterprisePolicyProfiles.ValidProfileNames)}");
            Environment.ExitCode = 1;
            return;
        }

        try
        {
            var destination = EnterprisePolicyLoader.WriteCorporatePolicyToOs(policy, outputPath);
            Console.WriteLine($"Corporate policy profile '{profile}' written to {destination}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error writing corporate policy: {ex.Message}");
            Environment.ExitCode = 1;
        }
    }

    private static string ReadRedirectedSecret()
    {
        // Installers pass UTF-8 regardless of the Windows console code page.
        Console.InputEncoding = Encoding.UTF8;
        return Console.ReadLine() ?? "";
    }

    public static string ReadPasswordMasked()
    {
        var password = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                break;
            }
            if (key.Key == ConsoleKey.Backspace && password.Length > 0)
            {
                password.Length--;
                Console.Error.Write("\b \b");
            }
            else if (!char.IsControl(key.KeyChar))
            {
                password.Append(key.KeyChar);
                Console.Error.Write('*');
            }
        }
        return password.ToString();
    }

    public static string GetVersion()
    {
        var version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "1.0.0";

        var plusIndex = version.IndexOf('+', StringComparison.Ordinal);
        return plusIndex > 0 ? version[..plusIndex] : version;
    }
}
