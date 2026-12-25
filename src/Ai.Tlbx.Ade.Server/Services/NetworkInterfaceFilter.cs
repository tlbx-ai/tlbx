using System.Net.NetworkInformation;
using System.Net.Sockets;
using Ai.Tlbx.Ade.Server.Models.System;

namespace Ai.Tlbx.Ade.Server.Services;

public static class NetworkInterfaceFilter
{
    public static bool IsPhysicalOrVpn(string name)
    {
        if (name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("VPN", StringComparison.OrdinalIgnoreCase))
            return true;

        if (name.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }

    public static List<NetworkInterfaceDto> GetNetworkInterfaces()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Where(ni => ni.OperationalStatus == OperationalStatus.Up
                         && ni.NetworkInterfaceType != NetworkInterfaceType.Loopback
                         && IsPhysicalOrVpn(ni.Name))
            .SelectMany(ni => ni.GetIPProperties().UnicastAddresses
                .Where(addr => addr.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(addr => new NetworkInterfaceDto
                {
                    Name = ni.Name,
                    Ip = addr.Address.ToString()
                }))
            .Prepend(new NetworkInterfaceDto { Name = "Localhost", Ip = "localhost" })
            .ToList();
    }

    public static HashSet<string> GetExcludedVirtualAddresses()
    {
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback || IsPhysicalOrVpn(ni.Name))
                {
                    continue;
                }
                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    {
                        excluded.Add(addr.Address.ToString());
                    }
                }
            }
        }
        catch
        {
            // Best-effort adapter filtering
        }
        return excluded;
    }

    public static bool ShouldFilterLocalIceCandidate(string? candidate, IReadOnlySet<string> excludedLocalIps)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }
        var parts = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 8 || !string.Equals(parts[6], "typ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.Equals(parts[7], "host", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var ip = parts[4];
        if (ip.StartsWith("169.254.", StringComparison.Ordinal) ||
            ip.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return excludedLocalIps.Contains(ip);
    }
}
