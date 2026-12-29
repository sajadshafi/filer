using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Filer.Desktop.Transport;

/// <summary>How this computer reaches the phone. The names are ordered from best to worst.</summary>
public enum LinkKind
{
    /// <summary>The iPhone's own USB network adapter. Nothing else may ever be called a cable (FR-033).</summary>
    UsbCable,
    IPhoneHotspot,
    Network,
}

public sealed record LocalAddress(IPAddress Address, LinkKind Kind);

public static class LocalNetwork
{
    /// <summary>
    /// Private and link-local IPv4 addresses of active adapters, best link first. Public addresses are left
    /// out on purpose: Filer is a local tool.
    /// </summary>
    public static IReadOnlyList<LocalAddress> Find() =>
    [
        .. NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                        n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .Select(n => (n.Description, Ip: n.GetIPProperties()))
            .SelectMany(n => n.Ip.UnicastAddresses
                .Where(a => IsPrivate(a.Address))
                .Select(a => (Local: new LocalAddress(a.Address, KindOf(n.Description, a.Address)),
                    HasGateway: n.Ip.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))))
            .OrderBy(a => a.Local.Kind).ThenByDescending(a => a.HasGateway)
            .Select(a => a.Local),
    ];

    public static LinkKind KindOf(string adapter, IPAddress address)
    {
        if (adapter.Contains("Apple Mobile Device Ethernet", StringComparison.OrdinalIgnoreCase))
            return LinkKind.UsbCable;
        // iOS gives Personal Hotspot clients an address in 172.20.10.0/28.
        var b = address.GetAddressBytes();
        return b is [172, 20, 10, < 16] ? LinkKind.IPhoneHotspot : LinkKind.Network;
    }

    internal static bool IsPrivate(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var b = address.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) ||
               (b[0] == 169 && b[1] == 254);
    }
}
