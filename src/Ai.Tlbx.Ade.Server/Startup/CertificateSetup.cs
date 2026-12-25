using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Ai.Tlbx.Ade.Common.Identity;
using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Settings;

using Ai.Tlbx.Ade.Server.Services.Certificates;
using Ai.Tlbx.Ade.Server.Services.Policy;
namespace Ai.Tlbx.Ade.Server.Startup;

public static class CertificateSetup
{
    /// <summary>
    /// Last error encountered during certificate loading.
    /// Set when LoadOrGenerateCertificate returns null due to an error.
    /// Can be exposed in UI/API for diagnostics.
    /// </summary>
    public static string? LastCertificateError { get; private set; }

    public static void GenerateCertificateCommand(bool force, bool serviceMode)
    {
        var settingsService = new SettingsService();
        var settings = settingsService.Load();

        var settingsDir = settingsService.SettingsDirectory;
        Directory.CreateDirectory(settingsDir);

        var certPath = Path.Combine(settingsDir, TlbxProductIdentity.GetCertificateFileName(settingsDir));
        var keyId = TlbxProductIdentity.GetCertificateKeyId(settingsDir);

        if (File.Exists(certPath) && !force)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Certificate already exists. Use --force to regenerate.");
            Console.ResetColor();
            Console.WriteLine($"  Path: {certPath}");
            return;
        }

        Console.WriteLine("Generating self-signed certificate...");

        var dnsNames = CertificateGenerator.GetDnsNames();
        var ipAddresses = CertificateGenerator.GetLocalIPAddresses();

        Console.WriteLine($"  DNS names: {string.Join(", ", dnsNames)}");
        Console.WriteLine($"  IP addresses: {string.Join(", ", ipAddresses)}");

        using var cert = CertificateGenerator.GenerateSelfSigned(
            dnsNames,
            ipAddresses,
            useEcdsa: true,
            TlbxProductIdentity.GetCertificateSubject(settingsDir));
        CertificateGenerator.ExportPublicCertToPem(cert, certPath);

        var isService = serviceMode || settingsService.IsRunningAsService;
        var protector = Services.Security.CertificateProtectorFactory.Create(settingsDir, isService);
        var privateKeyBytes = CertificateGenerator.ExportPrivateKeyPkcs8(cert);
        try
        {
            protector.StorePrivateKey(privateKeyBytes, keyId);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(privateKeyBytes);
        }

        var thumbprint = cert.Thumbprint;
        settings.CertificatePath = certPath;
        settings.CertificatePassword = null;
        settings.KeyProtection = KeyProtectionMethod.OsProtected;
        settings.CertificateThumbprint = thumbprint;
        settingsService.Save(settings);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine("Certificate generated successfully!");
        Console.WriteLine($"  Thumbprint: {thumbprint}");
        Console.ResetColor();

        CertificateGenerator.PrintTrustInstructions(certPath, dnsNames, ipAddresses);
    }

    public static X509Certificate2? LoadOrGenerateCertificate(
        MidTermSettings settings,
        SettingsService settingsService,
        Action<string, bool>? writeEventLog = null,
        EffectivePolicyService? policyService = null)
    {
        LastCertificateError = null;

        if (policyService is { IsCorporateManaged: true })
        {
            var tlsPolicy = policyService.Policy.Tls;
            if (string.Equals(tlsPolicy.CertificateSource, "windows-store", StringComparison.OrdinalIgnoreCase))
            {
                return LoadFromWindowsCertStore(tlsPolicy.CertificateThumbprint, writeEventLog);
            }

            if (string.Equals(tlsPolicy.CertificateSource, "file", StringComparison.OrdinalIgnoreCase))
            {
                return LoadFromPolicyPemFiles(tlsPolicy.CertificateFilePath, tlsPolicy.CertificateKeyFilePath, writeEventLog);
            }
        }

        var settingsDir = Path.GetDirectoryName(settingsService.SettingsPath) ?? ".";
        var keyId = ResolveCertificateKeyId(settingsDir, settings.CertificatePath);

        writeEventLog?.Invoke($"LoadOrGenerateCertificate: SettingsDir={settingsDir}, CertPath={settings.CertificatePath}, KeyProtection={settings.KeyProtection}", false);

        if (!string.IsNullOrEmpty(settings.CertificatePath) && File.Exists(settings.CertificatePath))
        {
            writeEventLog?.Invoke($"LoadOrGenerateCertificate: Certificate file exists at {settings.CertificatePath}", false);

            // Pre-flight validation: check key file exists (with self-healing migration from legacy midterm key name)
            var keyPath = OperatingSystem.IsWindows()
                ? Path.Combine(settingsDir, "keys", $"{keyId}.dpapi")
                : Path.Combine(settingsDir, $"{keyId}.key.enc");

            if (!File.Exists(keyPath) &&
                string.Equals(keyId, TlbxProductIdentity.CertificateKeyId, StringComparison.OrdinalIgnoreCase))
            {
                var legacyKeyPath = OperatingSystem.IsWindows()
                    ? Path.Combine(settingsDir, "keys", $"{TlbxProductIdentity.LegacyCertificateKeyId}.dpapi")
                    : Path.Combine(settingsDir, $"{TlbxProductIdentity.LegacyCertificateKeyId}.key.enc");
                if (File.Exists(legacyKeyPath))
                {
                    try
                    {
                        File.Copy(legacyKeyPath, keyPath, overwrite: false);
                        writeEventLog?.Invoke($"LoadOrGenerateCertificate: Migrated legacy key '{legacyKeyPath}' -> '{keyPath}'", false);
                    }
                    catch
                    {
                        keyId = TlbxProductIdentity.LegacyCertificateKeyId;
                        keyPath = legacyKeyPath;
                    }
                }
            }

            if (!File.Exists(keyPath))
            {
                var msg = $"Private key file missing at {keyPath}";
                writeEventLog?.Invoke($"LoadOrGenerateCertificate: {msg}", true);
                LastCertificateError = msg;
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"Warning: {msg}. Run 'tlbx --generate-cert --force' to regenerate.");
                Console.ResetColor();
                return null;
            }

            var keyFileInfo = new FileInfo(keyPath);
            if (keyFileInfo.Length < 50)
            {
                var msg = $"Key file appears corrupted (size={keyFileInfo.Length} bytes, expected >50)";
                writeEventLog?.Invoke($"LoadOrGenerateCertificate: {msg}", true);
                LastCertificateError = msg;
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"Warning: {msg}. Run 'tlbx --generate-cert --force' to regenerate.");
                Console.ResetColor();
                return null;
            }

            try
            {
                X509Certificate2 cert;
                if (settings.KeyProtection == KeyProtectionMethod.OsProtected)
                {
                    // Use persisted flag with runtime detection as fallback for existing installs
                    // This ensures DPAPI scope is consistent between installer and runtime
                    var isServiceInstall = settings.IsServiceInstall || settingsService.IsRunningAsService;
                    writeEventLog?.Invoke($"LoadOrGenerateCertificate: Loading with OS-protected key, IsServiceInstall={settings.IsServiceInstall}, RuntimeIsService={settingsService.IsRunningAsService}, UsingScope={isServiceInstall}", false);
                    var protector = Services.Security.CertificateProtectorFactory.Create(settingsDir, isServiceInstall);
                    cert = protector.LoadCertificateWithPrivateKey(settings.CertificatePath, keyId);
                }
                else
                {
                    writeEventLog?.Invoke("LoadOrGenerateCertificate: Loading legacy PFX", false);
                    cert = X509CertificateLoader.LoadPkcs12FromFile(
                        settings.CertificatePath,
                        settings.CertificatePassword);
                }

                writeEventLog?.Invoke($"LoadOrGenerateCertificate: Successfully loaded certificate - HasPrivateKey={cert.HasPrivateKey}, Thumbprint={cert.Thumbprint[..8]}...", false);

                // Verify thumbprint matches saved value (detect silent regeneration)
                if (settings.CertificateThumbprint is not null &&
                    cert.Thumbprint != settings.CertificateThumbprint)
                {
                    var warnMsg = $"WARNING: Certificate thumbprint mismatch! Expected={settings.CertificateThumbprint[..8]}..., Got={cert.Thumbprint[..8]}.... Cert may have been silently regenerated.";
                    writeEventLog?.Invoke(warnMsg, true);
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine(warnMsg);
                    Console.ResetColor();
                }
                else if (settings.CertificateThumbprint is null)
                {
                    // First load after upgrade - save thumbprint for future verification
                    settings.CertificateThumbprint = cert.Thumbprint;
                    settingsService.Save(settings);
                    writeEventLog?.Invoke($"LoadOrGenerateCertificate: Saved thumbprint to settings: {cert.Thumbprint[..8]}...", false);
                }

                return cert;
            }
            catch (Exception ex)
            {
                var diagnostic = new StringBuilder();
                diagnostic.AppendLine($"Certificate load failed: {ex.GetType().Name}: {ex.Message}");
                diagnostic.AppendLine($"  CertificatePath: {settings.CertificatePath}");
                diagnostic.AppendLine($"  KeyProtection: {settings.KeyProtection}");
                diagnostic.AppendLine($"  IsServiceInstall: {settings.IsServiceInstall}");
                diagnostic.AppendLine($"  RuntimeIsService: {settingsService.IsRunningAsService}");
                diagnostic.AppendLine($"  Cert file exists: {File.Exists(settings.CertificatePath)}");
                diagnostic.AppendLine($"  Key file exists: {File.Exists(keyPath)}");
                if (File.Exists(keyPath))
                {
                    diagnostic.AppendLine(CultureInfo.InvariantCulture, $"  Key file size: {new FileInfo(keyPath).Length} bytes");
                }
                if (ex.InnerException is not null)
                {
                    diagnostic.AppendLine($"  Inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
                }

                LastCertificateError = diagnostic.ToString();
                writeEventLog?.Invoke($"LoadOrGenerateCertificate: FAILED\n{LastCertificateError}", true);

                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine(LastCertificateError);
                Console.ResetColor();
                return null;
            }
        }

        if (policyService is { IsCorporateManaged: true } && !policyService.Policy.Tls.AllowSelfSignedGeneration)
        {
            const string msg = "No TLS certificate configured and tls.allowSelfSignedGeneration is disabled by organization policy.";
            LastCertificateError = msg;
            writeEventLog?.Invoke($"LoadOrGenerateCertificate: {msg}", true);
            return null;
        }

        Console.WriteLine("  No certificate found. Generating self-signed certificate...");

        try
        {
            var certPath = Path.Combine(settingsDir, TlbxProductIdentity.GetCertificateFileName(settingsDir));
            var dnsNames = CertificateGenerator.GetDnsNames();
            var ipAddresses = CertificateGenerator.GetLocalIPAddresses();

            using var cert = CertificateGenerator.GenerateSelfSigned(
                dnsNames,
                ipAddresses,
                useEcdsa: true,
                TlbxProductIdentity.GetCertificateSubject(settingsDir));
            CertificateGenerator.ExportPublicCertToPem(cert, certPath);

            // Use persisted flag with runtime detection as fallback
            var isServiceInstall = settings.IsServiceInstall || settingsService.IsRunningAsService;
            var protector = Services.Security.CertificateProtectorFactory.Create(settingsDir, isServiceInstall);
            var privateKeyBytes = CertificateGenerator.ExportPrivateKeyPkcs8(cert);
            try
            {
                protector.StorePrivateKey(privateKeyBytes, keyId);
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(privateKeyBytes);
            }

            var loadedCert = protector.LoadCertificateWithPrivateKey(certPath, keyId);

            settings.CertificatePath = certPath;
            settings.CertificatePassword = null;
            settings.KeyProtection = KeyProtectionMethod.OsProtected;
            settings.CertificateThumbprint = loadedCert.Thumbprint;
            settingsService.Save(settings);

            writeEventLog?.Invoke($"LoadOrGenerateCertificate: Generated new certificate, Thumbprint={loadedCert.Thumbprint[..8]}...", false);

            CertificateGenerator.PrintTrustInstructions(certPath, dnsNames, ipAddresses);

            return loadedCert;
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Error: Failed to generate HTTPS certificate: {ex.Message}");
            Console.ResetColor();
            return null;
        }
    }

    private static X509Certificate2? LoadFromWindowsCertStore(string? thumbprint, Action<string, bool>? writeEventLog)
    {
#if WINDOWS
        if (!OperatingSystem.IsWindows())
        {
            LastCertificateError = "tls.certificateSource='windows-store' is only supported on Windows.";
            return null;
        }

        var cleaned = (thumbprint ?? string.Empty).Replace(" ", string.Empty, StringComparison.Ordinal).Replace(":", string.Empty, StringComparison.Ordinal).Trim();
        if (string.IsNullOrEmpty(cleaned))
        {
            LastCertificateError = "tls.certificateThumbprint is empty.";
            return null;
        }

        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly);
            var matches = store.Certificates.Find(X509FindType.FindByThumbprint, cleaned, validOnly: false);
            foreach (var candidate in matches)
            {
                if (candidate.HasPrivateKey)
                {
                    writeEventLog?.Invoke($"LoadFromWindowsCertStore: Loaded LocalMachine\\My cert Thumbprint={candidate.Thumbprint[..8]}...", false);
                    return candidate;
                }
            }

            LastCertificateError = $"Certificate with thumbprint '{cleaned}' and accessible private key was not found in LocalMachine\\My.";
            writeEventLog?.Invoke($"LoadFromWindowsCertStore: {LastCertificateError}", true);
            return null;
        }
        catch (Exception ex)
        {
            LastCertificateError = $"Failed to load certificate from Windows LocalMachine\\My store: {ex.Message}";
            writeEventLog?.Invoke($"LoadFromWindowsCertStore: {LastCertificateError}", true);
            return null;
        }
#else
        LastCertificateError = "tls.certificateSource='windows-store' is only supported on Windows.";
        writeEventLog?.Invoke(LastCertificateError, true);
        return null;
#endif
    }

    private static X509Certificate2? LoadFromPolicyPemFiles(
        string? certFilePath,
        string? keyFilePath,
        Action<string, bool>? writeEventLog)
    {
        if (string.IsNullOrWhiteSpace(certFilePath) || string.IsNullOrWhiteSpace(keyFilePath))
        {
            LastCertificateError = "tls.certificateFilePath and tls.certificateKeyFilePath are required when tls.certificateSource is 'file'.";
            return null;
        }

        if (!File.Exists(certFilePath) || !File.Exists(keyFilePath))
        {
            LastCertificateError = $"Enterprise TLS certificate or key file not found ('{certFilePath}', '{keyFilePath}').";
            writeEventLog?.Invoke(LastCertificateError, true);
            return null;
        }

        try
        {
            using var ephemeral = X509Certificate2.CreateFromPemFile(certFilePath, keyFilePath);
            // Re-import via PKCS#12 on Windows so SChannel can access the private key reliably.
            var pfxBytes = ephemeral.Export(X509ContentType.Pfx);
            var cert = X509CertificateLoader.LoadPkcs12(pfxBytes, password: null, X509KeyStorageFlags.EphemeralKeySet);
            writeEventLog?.Invoke($"LoadFromPolicyPemFiles: Loaded enterprise PEM cert Thumbprint={cert.Thumbprint[..8]}...", false);
            return cert;
        }
        catch (Exception ex)
        {
            LastCertificateError = $"Failed to load enterprise PEM certificate: {ex.Message}";
            writeEventLog?.Invoke(LastCertificateError, true);
            return null;
        }
    }

    private static string ResolveCertificateKeyId(string settingsDirectory, string? certificatePath)
    {
        if (!string.IsNullOrWhiteSpace(certificatePath) &&
            Path.GetFileName(certificatePath).Equals(
                TlbxProductIdentity.LegacyCertificateFileName,
                StringComparison.OrdinalIgnoreCase))
        {
            return TlbxProductIdentity.LegacyCertificateKeyId;
        }

        return TlbxProductIdentity.GetCertificateKeyId(settingsDirectory);
    }
}
