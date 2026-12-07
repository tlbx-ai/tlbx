namespace Ai.Tlbx.Ade.Server.Models.System;

/// <summary>
/// Network interface information for the settings panel.
/// </summary>
public sealed class NetworkInterfaceDto
{
    public string Name { get; set; } = string.Empty;
    public string Ip { get; set; } = string.Empty;
}
