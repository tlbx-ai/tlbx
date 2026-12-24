using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.Certificates;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Models.Update;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Models.System;

/// <summary>
/// Consolidated startup data returned by GET /api/bootstrap.
/// Combines auth status, version, health, settings, networks, users, and update result
/// into a single response to reduce HTTP round-trips on page load.
/// </summary>
public sealed class BootstrapResponse
{
    /// <summary>
    /// Authentication status (replaces /api/auth/status)
    /// </summary>
    public AuthStatusResponse Auth { get; init; } = new();

    /// <summary>
    /// Server version string (replaces /api/version)
    /// </summary>
    public string Version { get; init; } = "";

    /// <summary>
    /// TtyHost version, or null if not detected
    /// </summary>
    public string? TtyHostVersion { get; init; }

    /// <summary>
    /// Whether TtyHost is compatible with the server
    /// </summary>
    public bool TtyHostCompatible { get; init; }

    /// <summary>
    /// Server uptime in seconds
    /// </summary>
    public long UptimeSeconds { get; init; }

    /// <summary>
    /// Platform identifier (Windows, macOS, Linux)
    /// </summary>
    public string Platform { get; init; } = "";

    /// <summary>
    /// Machine hostname for tab title display
    /// </summary>
    public string Hostname { get; init; } = "";

    /// <summary>
    /// Public settings (replaces /api/settings)
    /// </summary>
    public MidTermSettingsPublic Settings { get; init; } = new();

    /// <summary>
    /// Available network interfaces (replaces /api/networks)
    /// </summary>
    public List<NetworkInterfaceDto> Networks { get; init; } = [];

    /// <summary>
    /// System users for run-as dropdown (replaces /api/users)
    /// </summary>
    public List<UserInfo> Users { get; init; } = [];

    /// <summary>
    /// Available shells for the platform (replaces /api/shells)
    /// </summary>
    public List<ShellInfoDto> Shells { get; init; } = [];

    /// <summary>
    /// Update result from the previous update until the user dismisses it.
    /// Null if no update result exists.
    /// </summary>
    public UpdateResult? UpdateResult { get; init; }

    /// <summary>
    /// Whether server is running in development mode
    /// </summary>
    public bool DevMode { get; init; }

    /// <summary>
    /// Feature flags for conditional UI features
    /// </summary>
    public FeatureFlags Features { get; init; } = new();

    /// <summary>
    /// Git version string if git is available, null otherwise
    /// </summary>
    public string? GitVersion { get; init; }

    /// <summary>
    /// Whether the running binary has a valid code signature (Authenticode on Windows, codesign on macOS)
    /// </summary>
    public bool CodeSigned { get; init; }

    /// <summary>
    /// Enterprise policy metadata (IsCorporateManaged=false in pedestrian mode)
    /// </summary>
    public EnterprisePolicyPublic Policy { get; init; } = new();
}

/// <summary>
/// Public OIDC SSO metadata exposed to the login page when enterprise OIDC is enabled.
/// </summary>
public sealed class OidcLoginStatusDto
{
    public bool Enabled { get; init; }
    public string? ProviderName { get; init; }
    public string? OrganizationName { get; init; }
    public bool AllowLocalPasswordFallback { get; init; } = true;
}

/// <summary>
/// Minimal bootstrap data for login page (GET /api/bootstrap/login).
/// Only includes certificate info needed for TOFU display and optional OIDC SSO metadata.
/// </summary>
public sealed class BootstrapLoginResponse
{
    /// <summary>
    /// Certificate info for TOFU display
    /// </summary>
    public CertificateInfoResponse? Certificate { get; init; }

    /// <summary>
    /// Enterprise OIDC SSO configuration for login page (null in pedestrian mode)
    /// </summary>
    public OidcLoginStatusDto? Oidc { get; init; }
}
