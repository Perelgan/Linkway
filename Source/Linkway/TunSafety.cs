using System.IO;
using System.Net.NetworkInformation;

namespace Linkway;

internal static class TunSafety
{
    private static bool IsLinkwayAdapter(string name) =>
        name.Equals(RoutingConfig.TunDevice, StringComparison.OrdinalIgnoreCase) ||
        name.Equals("VPNDesktop", StringComparison.OrdinalIgnoreCase);

    internal static bool IsVpnTunnel(string name, string description, NetworkInterfaceType type) =>
        type == NetworkInterfaceType.Ppp ||
        // Mihomo uses IF_TYPE_PROP_VIRTUAL (53), also used by unrelated virtual NICs.
        description.StartsWith("Meta Tunnel", StringComparison.OrdinalIgnoreCase) ||
        description.StartsWith("Mihomo Tunnel", StringComparison.OrdinalIgnoreCase) ||
        ((int)type == 53 && name.Equals("Mihomo", StringComparison.OrdinalIgnoreCase)) ||
        (type == NetworkInterfaceType.Tunnel &&
         !description.Contains("Teredo", StringComparison.OrdinalIgnoreCase) &&
         !description.Contains("isatap", StringComparison.OrdinalIgnoreCase) &&
         !description.Contains("6to4", StringComparison.OrdinalIgnoreCase)) ||
        description.Contains("wintun", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("sing-tun", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("wireguard", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("tap-windows", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("tun adapter", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("Happ Tunnel", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith("-tun", StringComparison.OrdinalIgnoreCase);

    internal static void EnsureAvailable()
    {
        // Read only: never disable/delete another application's adapter or shared driver.
        var active = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(adapter =>
            adapter.OperationalStatus == OperationalStatus.Up &&
            (IsLinkwayAdapter(adapter.Name) ||
             IsVpnTunnel(adapter.Name, adapter.Description, adapter.NetworkInterfaceType)));
        if (active is not null)
            throw new IOException(IsLinkwayAdapter(active.Name)
                ? "Адаптер Linkway уже занят другим или прежним сеансом. Завершите этот сеанс или перезапустите Windows."
                : $"Адаптер «{active.Name}» уже активен. Отключите TUN в другом VPN перед подключением Linkway или выберите режим PROXY. Адаптеры других приложений не изменены.");
    }
}
