using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Xml.Linq;
using VPNDesktop;

internal static class NetworkControlChecks
{
    internal static async Task RunAsync(bool native)
    {
        var rules = WindowsKillSwitch.NetworkControlRules;
        foreach (bool ipv6 in new[] { false, true })
        foreach (bool inbound in new[] { false, true })
        {
            var matches = rules.Where(rule => rule.Ipv6 == ipv6 && rule.Inbound == inbound && rule.Dhcp).ToArray();
            Require(matches is [{ Protocol: 17 }], "exactly one UDP DHCP exception for each family/direction");
            Require(matches[0].Local == (ipv6 ? 546 : 68) && matches[0].Remote == (ipv6 ? 547 : 67),
                "DHCP replies must retain client local/server remote ports");
            Require(matches[0].RemoteNetwork is null, "unicast renewal and broadcast discovery must both work");
        }
        Require(rules.Where(rule => !rule.Dhcp).All(rule => rule.Ipv6 && rule.Protocol == 58 && rule.Remote == 0),
            "IPv6 maintenance must never permit UDP, TCP or nonzero ICMP codes");
        Require(rules.Where(rule => !rule.Dhcp).Select(rule => (rule.Inbound, rule.Local)).Order().SequenceEqual(
            new[] { (false, (ushort)133), (true, (ushort)134), (false, (ushort)135), (true, (ushort)135),
                (false, (ushort)136), (true, (ushort)136), (true, (ushort)137) }.Order()),
            "only router/neighbor discovery is permitted, excluding echo/tunneling traffic");
        Require(rules.Single(rule => rule.Local == 133).RemoteNetwork == "ff02::2/128" &&
            rules.Where(rule => rule.Local is 134 or 137).All(rule => rule.RemoteNetwork == "fe80::/10"),
            "router messages must remain restricted to the local IPv6 link");
        foreach (var core in Enum.GetValues<CoreKind>())
            Require(RuntimeCompatibility.Revision(core).Contains("network-control-1") &&
                RuntimeCompatibility.LegacyRevision("1.6-beta.1", core) != RuntimeCompatibility.Revision(core),
                "old guards must not survive the update as compatible runtimes");
        Require(UpdateVersion.Parse("1.6.2")!.CompareTo(UpdateVersion.Parse("1.6-beta.4")) > 0,
            "stable 1.6.2 must supersede the included beta");
        Console.WriteLine("PASS DHCPv4/v6 renewal/reply policy, narrow NDP exceptions, old runtime replacement, release ordering");
        if (!native) return;

        Require(HostProtocol.Elevated, "native WFP fixture requires administrator privileges");
        using var origin = new TcpListener(IPAddress.Loopback, 0);
        origin.Start();
        int port = ((IPEndPoint)origin.LocalEndpoint).Port;
        // This fixture never installs the global block/TUN policy. Only its random
        // loopback port is protected; existing VPN/DHCP sessions remain untouched.
        using var guard = WindowsKillSwitch.ProtectLocalPorts([port], [Environment.ProcessPath!]);
        var hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(WindowsKillSwitch).GetMethod("Transaction", hidden)!.Invoke(guard, [new Action(() =>
            typeof(WindowsKillSwitch).GetMethod("InstallNetworkControl", hidden)!.Invoke(guard, null))]);
        var key = (Guid)typeof(WindowsKillSwitch).GetField("sublayer", hidden)!.GetValue(guard)!;
        string dump = Path.Combine(Path.GetTempPath(), "Linkway-control-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            var start = new ProcessStartInfo("netsh.exe") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (string arg in new[] { "wfp", "show", "filters", "file=" + dump, "verbose=on" }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Require(process.ExitCode == 0, "WFP filter export: " + await stdout + await stderr);
            var filters = XDocument.Load(dump).Descendants("item").Where(item =>
                (string?)item.Element("subLayerKey") is { } value && Guid.TryParse(value, out var guid) && guid == key &&
                item.Element("filterCondition")?.Descendants("fieldKey").Any(field => field.Value == "FWPM_CONDITION_IP_PROTOCOL") == true).ToArray();
            Require(filters.Length == rules.Count, "all maintenance filters must be accepted by the real WFP engine");
            foreach (var filter in filters)
            {
                var conditions = filter.Element("filterCondition")!.Elements("item").ToArray();
                string Number(string field) => conditions.Single(item => (string?)item.Element("fieldKey") == field)
                    .Element("conditionValue")!.Elements().Last().Value;
                bool dhcp = Number("FWPM_CONDITION_IP_PROTOCOL") == "17";
                Require(conditions.Length >= (dhcp ? 4 : 3), "native filter must preserve all restrictions");
                if (dhcp)
                {
                    var app = conditions.Single(item => (string?)item.Element("fieldKey") == "FWPM_CONDITION_ALE_APP_ID");
                    Require(app.Value.Contains("svchost.exe", StringComparison.OrdinalIgnoreCase), "DHCP is limited to Windows service host");
                    Require(Number("FWPM_CONDITION_IP_LOCAL_PORT") is "68" or "546" &&
                        Number("FWPM_CONDITION_IP_REMOTE_PORT") is "67" or "547", "native DHCP ports");
                }
            }
            Console.WriteLine("PASS real WFP accepts all 11 IPv4/IPv6 maintenance filters with protocol, ports and service restrictions");
        }
        finally { File.Delete(dump); }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
