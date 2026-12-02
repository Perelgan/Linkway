namespace VPNDesktop;

internal static class LocalNetworkPolicy
{
    // Routing and the Windows guard share one LAN policy. Fake-IP stays in TUN.
    internal static IReadOnlyList<string> Networks { get; } = Array.AsReadOnly<string>([
        "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16",
        "224.0.0.0/4", "255.255.255.255/32", "fc00::/7", "fe80::/10", "ff02::/16"
    ]);
}
