using System.IO;
using System.Runtime.InteropServices;

namespace VPNDesktop;

internal sealed partial class WindowsKillSwitch
{
    private const uint UInt16 = 2;
    private static readonly Guid RemotePort = new("c35a604d-d22b-4e1a-91b4-68f674ee674b");

    // Install before binding a TUN session's service ports. No unauthenticated scan response escapes.
    internal static WindowsKillSwitch ProtectLocalPorts(int[] ports, string[] allowedExecutables)
    {
        if (ports.Length == 0 || ports.Any(port => port is < 1 or > 65535))
            throw new IOException("Некорректные служебные порты локального прокси.");
        var session = new Session { Flags = DynamicSession, TransactionTimeout = 3000 };
        Check(FwpmEngineOpen0(IntPtr.Zero, RpcAuthWinnt, IntPtr.Zero, ref session, out var engine), "открыть защиту локальных портов");
        var guard = new WindowsKillSwitch(engine);
        var ids = new List<IntPtr>();
        IntPtr name = Marshal.StringToHGlobalUni("Linkway private local ports");
        try
        {
            foreach (string path in allowedExecutables.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                Check(FwpmGetAppIdFromFileName0(Path.GetFullPath(path), out IntPtr appId), "определить разрешённое приложение");
                ids.Add(appId);
            }
            guard.Transaction(() =>
            {
                var sublayer = new Sublayer { Key = guard.sublayer, Weight = ushort.MaxValue, Display = new() { Name = name } };
                Check(FwpmSubLayerAdd0(engine, ref sublayer, IntPtr.Zero), "создать защиту локальных портов");
                foreach (var (layer, inbound) in Layers.Where(layer => !layer.Inbound))
                foreach (int port in ports.Distinct())
                {
                    Condition loopback = new(Flags, FlagsAllSet, new(UInt32, (IntPtr)Loopback));
                    Condition destination = new(RemotePort, Equal, new(UInt16, (IntPtr)port));
                    guard.AddFilter(layer, Block, 5, loopback, destination);
                    foreach (IntPtr app in ids)
                        guard.AddFilter(layer, Permit, 15, loopback, destination, new(ApplicationId, Equal, new(ByteBlob, app)));
                }
            });
            return guard;
        }
        catch (IOException error)
        {
            guard.Dispose();
            throw new IOException(error.Message.Replace("Kill Switch:", "Защита локальных портов:", StringComparison.Ordinal), error);
        }
        catch
        {
            guard.Dispose();
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            foreach (IntPtr id in ids)
            {
                IntPtr allocation = id;
                FwpmFreeMemory0(ref allocation);
            }
        }
    }
}
