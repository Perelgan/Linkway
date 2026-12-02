using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace VPNDesktop;

internal sealed partial class WindowsKillSwitch
{
    private ulong[] lanFilters = [];
    private bool lanAllowed;
    private const uint V4AddressMask = 256;

    public void SetLanAccess(bool enabled)
    {
        if (lanAllowed == enabled) return;
        var next = new List<ulong>();
        Transaction(() =>
        {
            foreach (ulong filter in lanFilters)
                Check(FwpmFilterDeleteById0(engine, filter), "убрать прежнее разрешение локальной сети");
            if (enabled)
                foreach (string network in LocalNetworkPolicy.Networks)
                    AddLanNetwork(network, next);
        });
        lanFilters = next.ToArray();
        lanAllowed = enabled;
    }

    private void AddLanNetwork(string network, List<ulong> filters)
    {
        string[] parts = network.Split('/');
        var address = IPAddress.Parse(parts[0]);
        byte prefix = byte.Parse(parts[1]);
        bool ipv6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        IntPtr subnet = Marshal.AllocHGlobal(ipv6 ? 17 : 8);
        try
        {
            byte[] bytes = address.GetAddressBytes();
            if (ipv6)
            {
                Marshal.Copy(bytes, 0, subnet, 16);
                Marshal.WriteByte(subnet, 16, prefix);
            }
            else
            {
                // FWP_V4_ADDR_AND_MASK stores both uint32 values in host order.
                Marshal.WriteInt32(subnet, unchecked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes)));
                Marshal.WriteInt32(subnet, 4, unchecked((int)(uint.MaxValue << (32 - prefix))));
            }
            var condition = new Condition(RemoteAddress, Equal, new(ipv6 ? V6AddressMask : V4AddressMask, subnet));
            foreach (int index in new[] { ipv6 ? 1 : 0, ipv6 ? 3 : 2 })
                filters.Add(AddFilter(Layers[index].Key, Permit, 15, condition));
        }
        finally { Marshal.FreeHGlobal(subnet); }
    }
}
