using System.IO;
using System.Net;
using System.Runtime.InteropServices;

namespace VPNDesktop;

internal sealed partial class WindowsKillSwitch
{
    private static readonly Guid IpProtocol = new("3971ef2b-623e-4f9a-8cb1-6e79b806b9a7");
    private static readonly Guid LocalPort = new("0c1ba1af-5765-453f-af22-a8f791ac775b");
    private static readonly Guid RemoteAddress = new("b235ae9a-1d64-49b8-a44c-5ff3d9095045");
    private const uint V6AddressMask = 257;

    internal sealed record NetworkControlRule(bool Ipv6, bool Inbound, byte Protocol,
        ushort Local, ushort Remote, bool Dhcp = false, string? RemoteNetwork = null);

    // Ports are local/remote, not source/destination: replies still use local 68/546.
    // Do not limit DHCPv4 to broadcasts: T1 renewal unicasts to the lease server.
    internal static IReadOnlyList<NetworkControlRule> NetworkControlRules { get; } = Array.AsReadOnly<NetworkControlRule>([
        new(false, false, 17, 68, 67, Dhcp: true),
        new(false, true, 17, 68, 67, Dhcp: true),
        new(true, false, 17, 546, 547, Dhcp: true),
        new(true, true, 17, 546, 547, Dhcp: true),
        // WFP aliases ICMP type/code to the local/remote port condition keys.
        new(true, false, 58, 133, 0, RemoteNetwork: "ff02::2/128"),
        new(true, true, 58, 134, 0, RemoteNetwork: "fe80::/10"),
        new(true, false, 58, 135, 0),
        new(true, true, 58, 135, 0),
        new(true, false, 58, 136, 0),
        new(true, true, 58, 136, 0),
        new(true, true, 58, 137, 0, RemoteNetwork: "fe80::/10")
    ]);

    private void InstallNetworkControl()
    {
        string serviceHost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "svchost.exe");
        Check(FwpmGetAppIdFromFileName0(serviceHost, out IntPtr appId), "определить системный DHCP-клиент");
        try
        {
            foreach (var rule in NetworkControlRules)
            {
                var conditions = new List<Condition>
                {
                    new(IpProtocol, Equal, new(UInt8, (IntPtr)rule.Protocol)),
                    new(LocalPort, Equal, new(UInt16, (IntPtr)rule.Local)),
                    new(RemotePort, Equal, new(UInt16, (IntPtr)rule.Remote))
                };
                if (rule.Dhcp)
                    conditions.Add(new(ApplicationId, Equal, new(ByteBlob, appId)));
                IntPtr subnet = IntPtr.Zero;
                try
                {
                    if (rule.RemoteNetwork is { } network)
                    {
                        string[] parts = network.Split('/');
                        byte[] address = IPAddress.Parse(parts[0]).GetAddressBytes();
                        subnet = Marshal.AllocHGlobal(17);
                        Marshal.Copy(address, 0, subnet, 16);
                        Marshal.WriteByte(subnet, 16, byte.Parse(parts[1]));
                        conditions.Add(new(RemoteAddress, Equal, new(V6AddressMask, subnet)));
                    }
                    int layer = (rule.Inbound ? 2 : 0) + (rule.Ipv6 ? 1 : 0);
                    AddFilter(Layers[layer].Key, Permit, 15, conditions.ToArray());
                }
                finally { Marshal.FreeHGlobal(subnet); }
            }
        }
        finally { FwpmFreeMemory0(ref appId); }
    }
}
