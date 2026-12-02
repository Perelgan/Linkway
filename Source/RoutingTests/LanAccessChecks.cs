using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using VPNDesktop;

internal static class LanAccessChecks
{
    internal static async Task RunAsync(bool native)
    {
        var source = new Profile(Guid.NewGuid(), "LAN fixture", null,
            "proxies:\n  - {name: Test, type: http, server: 127.0.0.1, port: 9}\n",
            [new Node("Test", "Http")], "Test");
        foreach (bool enabled in new[] { false, true })
        {
            var config = RoutingConfig.Build(1, 2, "", source, "Test", [source], null, enabled);
            using var json = JsonDocument.Parse(config.Payload(true));
            var excluded = json.RootElement.GetProperty("tun").GetProperty("route-exclude-address")
                .EnumerateArray().Select(value => value.GetString()).ToArray();
            Require(excluded.SequenceEqual(enabled ? LocalNetworkPolicy.Networks : []), "TUN excludes LAN only when requested");
            foreach (string network in LocalNetworkPolicy.Networks)
                Require(config.Rules.Contains($"{(network.Contains(':') ? "IP-CIDR6" : "IP-CIDR")},{network},DIRECT,no-resolve") == enabled,
                    "matching DIRECT fallback for " + network);
        }
        foreach (string address in new[] { "192.168.0.1", "192.168.0.255", "255.255.255.255", "224.0.0.251", "239.255.255.250", "fe80::1", "ff02::fb" })
            Require(LocalNetworkPolicy.Networks.Any(network => IPNetwork.Parse(network).Contains(IPAddress.Parse(address))), "LAN/discovery destination " + address);
        foreach (string address in new[] { "1.1.1.1", "8.8.8.8", "198.18.0.1", "2001:2::2", "2606:4700:4700::1111" })
            Require(!LocalNetworkPolicy.Networks.Any(network => IPNetwork.Parse(network).Contains(IPAddress.Parse(address))), "internet/Fake-IP stays protected " + address);
        Console.WriteLine("PASS LAN toggle, IPv4/IPv6 discovery, TUN exclusions and protected internet/Fake-IP destinations");
        if (!native) return;

        Require(HostProtocol.Elevated, "native fixture requires administrator privileges");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var guard = WindowsKillSwitch.ProtectLocalPorts([((IPEndPoint)listener.LocalEndpoint).Port], [Environment.ProcessPath!]);
        var key = (Guid)typeof(WindowsKillSwitch).GetField("sublayer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(guard)!;
        guard.SetLanAccess(true);
        guard.SetLanAccess(true);
        var filters = await ReadFilters();
        Require(filters.Length == LocalNetworkPolicy.Networks.Count * 2, "exactly two native filters per LAN subnet, no duplicate enable");
        foreach (var filter in filters)
        {
            Require(filter.Element("action")?.Element("type")?.Value == "FWP_ACTION_PERMIT", "LAN permit action");
            var conditions = filter.Element("filterCondition")!.Elements("item").ToArray();
            Require(conditions.Length == 1, "LAN exception must have exactly the remote-address restriction");
            var value = conditions[0].Element("conditionValue")!;
            string type = value.Element("type")!.Value;
            Require(type is "FWP_V4_ADDR_MASK" or "FWP_V6_ADDR_MASK", "native IPv4/IPv6 subnet representation");
        }
        Require(filters.Any(filter => filter.Value.Contains("192.168.0.0") && filter.Value.Contains("255.255.0.0")),
            "native IPv4 address and mask retain correct byte order");
        guard.SetLanAccess(false);
        Require((await ReadFilters()).Length == 0, "turning LAN off removes all LAN permissions");
        guard.SetLanAccess(true);
        Require((await ReadFilters()).Length == LocalNetworkPolicy.Networks.Count * 2, "LAN can be enabled again");
        Console.WriteLine("PASS real WFP accepts 18 LAN filters; repeated enable, disable and re-enable preserve policy");

        async Task<XElement[]> ReadFilters()
        {
            string dump = Path.Combine(Path.GetTempPath(), "Linkway-LAN-" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                var start = new ProcessStartInfo("netsh.exe") { UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (string arg in new[] { "wfp", "show", "filters", "file=" + dump }) start.ArgumentList.Add(arg);
                using var process = Process.Start(start)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Require(process.ExitCode == 0, "WFP export " + await stdout + await stderr);
                return XDocument.Load(dump).Descendants("item").Where(item =>
                    Guid.TryParse((string?)item.Element("subLayerKey"), out var id) && id == key &&
                    item.Element("filterCondition")?.Descendants("fieldKey").Any(field => field.Value == "FWPM_CONDITION_IP_REMOTE_ADDRESS") == true).ToArray();
            }
            finally { File.Delete(dump); }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
