using Ai.Tlbx.Ade.Server.Models;
using Ai.Tlbx.Ade.Server.Settings;

using Ai.Tlbx.Ade.Server.Services.Secrets;
using Ai.Tlbx.Ade.Server.Services.Certificates;
using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.Certificates;
using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Models.History;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Models.System;
namespace Ai.Tlbx.Ade.Server.Services;

/// <summary>
/// Reports current security status (password protection, certificate trust).
/// This is INFORMATIONAL ONLY - it does not block access on degraded security.
/// Browser trust is established by the user; a configured certificate does not prove it.
/// </summary>
public sealed class SecurityStatusService
{
    private readonly SettingsService _settingsService;
    private readonly CertificateInfoService _certInfoService;

    public SecurityStatusService(SettingsService settingsService, CertificateInfoService certInfoService)
    {
        _settingsService = settingsService;
        _certInfoService = certInfoService;
    }

    public SecurityStatus GetStatus()
    {
        var warnings = new List<string>();
        var secrets = _settingsService.SecretStorage;

        if (secrets.LoadFailed)
        {
            warnings.Add($"Secret storage failed to load: {secrets.LoadError}");
        }

        var currentSettings = _settingsService.Load();

        if (string.IsNullOrEmpty(currentSettings.PasswordHash))
        {
            warnings.Add("No password is configured; control access is locked.");
        }

        if (_certInfoService.IsFallbackCertificate)
        {
            warnings.Add("Using fallback certificate - HTTPS may be untrusted");
        }

        return new SecurityStatus
        {
            PasswordProtected = !string.IsNullOrEmpty(currentSettings.PasswordHash),
            CertificateConfigured = _certInfoService.Fingerprint is not null && !_certInfoService.IsFallbackCertificate,
            Warnings = warnings
        };
    }
}
