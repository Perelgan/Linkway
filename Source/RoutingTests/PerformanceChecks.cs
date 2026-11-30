using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using VPNDesktop;

internal static class PerformanceChecks
{
    private const string Id = "11111111-2222-4333-8444-555555555555";
    private static Profile Source(int port = 9) => new(Guid.NewGuid(), "Performance fixture", null, $$$"""
        proxies:
          - {name: VMess, type: vmess, server: 127.0.0.1, port: {{{port}}}, uuid: {{{Id}}}, cipher: auto, alterId: 0}
          - {name: Vision, type: vless, server: 127.0.0.1, port: 9, uuid: {{{Id}}}, flow: xtls-rprx-vision, tls: true, servername: example.test}
          - {name: XHTTP, type: vless, server: 127.0.0.1, port: 9, uuid: {{{Id}}}, network: xhttp, xhttp-opts: {path: /, mode: packet-up}}
          - {name: HTTP, type: http, server: 127.0.0.1, port: 9}
        """, [new("VMess", "Vmess"), new("Vision", "Vless"), new("XHTTP", "Vless"), new("HTTP", "Http")], "VMess");

    public static async Task RunAsync(string[] executables)
    {
        var versions = new[] { "1.6", "1.6.1", "1.6-beta.1", "1.6-beta.10", "1.6.2", "1.7" };
        Require(versions.Reverse().Select(version => UpdateVersion.Parse(version)!).Order().Select(version => version.ToString())
            .SequenceEqual(versions), "The 1.6 experimental series must follow stable 1.6.1 and retain numeric beta ordering.");
        var network = new NetworkOptions(Resolvers: "tls://1.1.1.1") { Performance = new(TunStack.Gvisor, 1400, MultiplexMode.Enabled) };
        Require(JsonSerializer.Deserialize<NetworkOptions>(JsonSerializer.Serialize(network)) == network,
            "DNS and performance settings must survive persistence together.");
        Require(JsonSerializer.Deserialize<NetworkOptions>("{}")?.Performance == new PerformanceOptions(), "Old settings must keep the original TUN and subscription behavior.");
        string importedMux = Source().Content.Replace("alterId: 0", "alterId: 0, smux: {enabled: true, protocol: yamux, max-streams: 12}");
        var inherited = ProxyParameters.Read(importedMux, "VMess");
        Require(JsonSerializer.SerializeToElement(inherited["multiplex"]).GetProperty("max_streams").GetInt32() == 12,
            "Default mode must retain subscription multiplex parameters.");
        Require(!ProxyParameters.Read(importedMux, "VMess", new(Multiplex: MultiplexMode.Disabled)).ContainsKey("multiplex"),
            "An explicit override must replace subscription multiplex parameters.");
        string importedXhttp = Source().Content.Replace("mode: packet-up", "mode: packet-up, reuse-settings: {max-concurrency: '12', c-max-reuse-times: '30'}");
        var inheritedXhttp = JsonSerializer.SerializeToElement(ProxyParameters.Read(importedXhttp, "XHTTP"));
        Require(inheritedXhttp.GetProperty("transport").GetProperty("xmux").GetProperty("maxConcurrency").GetString() == "12",
            "Default mode must retain native XHTTP multiplex parameters.");
        foreach (var invalid in new[] { new PerformanceOptions(Mtu: -1), new(Mtu: 1279), new(Mtu: 9001), new(Streams: 0), new(Streams: 129), new(Stack: (TunStack)999) })
        {
            bool rejected = false;
            try { invalid.Validate(); } catch (IOException) { rejected = true; }
            Require(rejected, "An invalid MTU, stream count or stack was accepted.");
        }
        var source = Source();
        foreach (var stack in Enum.GetValues<TunStack>())
        foreach (var mode in Enum.GetValues<MultiplexMode>())
        foreach (var node in source.Nodes)
        {
            var options = new PerformanceOptions(stack, 1400, mode);
            var settings = network with { Performance = options };
            var routing = RoutingConfig.Build(23451, 23452, "fixture", source, node.Name, [source], null, false, settings);
            using var mihomo = JsonDocument.Parse(routing.Payload(true));
            var tun = mihomo.RootElement.GetProperty("tun");
            Require(tun.GetProperty("stack").GetString() == options.StackName && tun.GetProperty("mtu").GetInt32() == 1400,
                "Mihomo initial TUN settings were lost.");
            var liveTun = RoutingConfig.Tun(true, options);
            Require((string)liveTun["stack"] == options.StackName && (int)liveTun["mtu"] == 1400, "Mihomo live TUN activation lost its settings.");
            var config = new HostedConfiguration(HostedSource.From(source), node.Name, [HostedSource.From(source)], null, settings, false, true, false);
            using var xray = JsonDocument.Parse(XrayConfig.Build(config, 23451, 23452));
            var xout = xray.RootElement.GetProperty("outbounds")[0];
            Require(xray.RootElement.GetProperty("inbounds")[1].GetProperty("settings").GetProperty("mtu").GetInt32() == 1400, "Xray MTU was lost.");
            if (node.Name == "XHTTP" && mode != MultiplexMode.Subscription)
            {
                Require(!xout.GetProperty("mux").GetProperty("enabled").GetBoolean(), "XHTTP must never have a second Mux.Cool layer.");
                var xmux = xout.GetProperty("streamSettings").GetProperty("xhttpSettings").GetProperty("xmux");
                Require(xmux.GetProperty("maxConcurrency").GetInt32() == (mode == MultiplexMode.Enabled ? 8 : 1) &&
                    !xmux.TryGetProperty("maxConnections", out _), "XHTTP must not combine conflicting pool limits.");
            }
            if (node.Name == "Vision" && xout.TryGetProperty("mux", out var mux)) Require(!mux.GetProperty("enabled").GetBoolean(), "Vision must not enable Mux.Cool.");
            if (node.Name != "XHTTP")
            {
                using var sing = JsonDocument.Parse(SingBoxConfig.Build(config, 23451, 23452, "fixture"));
                var inbound = sing.RootElement.GetProperty("inbounds")[1];
                Require(inbound.GetProperty("stack").GetString() == options.StackName && inbound.GetProperty("mtu").GetInt32() == 1400, "sing-box TUN settings were lost.");
                var outbound = sing.RootElement.GetProperty("outbounds")[0];
                bool enabled = mode == MultiplexMode.Enabled && node.Name == "VMess";
                Require(outbound.TryGetProperty("multiplex", out _) == enabled, "Multiplex must apply only to compatible sing-box outbounds.");
            }
        }
        Console.WriteLine("PASS performance settings: defaults, persistence, limits, three-core TUN generation, Vision exclusions, native XHTTP and 1.6 beta ordering");
        if (executables.Length != 3) return;
        string scratch = Path.Combine(Path.GetTempPath(), "linkway-performance-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            foreach (var protocol in Enum.GetValues<MultiplexProtocol>())
            {
                var options = new PerformanceOptions(Multiplex: MultiplexMode.Enabled, Protocol: protocol);
                var settings = network with { Performance = options };
                var routing = RoutingConfig.Build(23451, 23452, "fixture", source, "VMess", [source], null, false, settings);
                foreach (var file in routing.Files) await File.WriteAllTextAsync(Path.Combine(scratch, file.Key), file.Value);
                var config = new HostedConfiguration(HostedSource.From(source), "VMess", [HostedSource.From(source)], null, settings, false, true, false);
                await Check(executables[0], routing.Payload(true), "mihomo", "-t", "-d", scratch, "-f");
                await Check(executables[1], SingBoxConfig.Build(config, 23451, 23452, "fixture"), "sing", "check", "-c");
                await Check(executables[2], XrayConfig.Build(config, 23451, 23452), "xray", "run", "-test", "-config");
            }
            foreach (var mode in new[] { MultiplexMode.Enabled, MultiplexMode.Disabled })
            {
                var settings = network with { Performance = new(TunStack.Gvisor, 1400, mode) };
                var routing = RoutingConfig.Build(23451, 23452, "fixture", source, "XHTTP", [source], null, false, settings);
                foreach (var file in routing.Files) await File.WriteAllTextAsync(Path.Combine(scratch, file.Key), file.Value);
                var config = new HostedConfiguration(HostedSource.From(source), "XHTTP", [HostedSource.From(source)], null, settings, false, true, false);
                await Check(executables[0], routing.Payload(true), "mihomo-xhttp", "-t", "-d", scratch, "-f");
                await Check(executables[2], XrayConfig.Build(config, 23451, 23452), "xray-xhttp", "run", "-test", "-config");
            }
            Console.WriteLine("PASS native core config checks: three multiplex protocols and XHTTP on/off, including custom TUN stack and MTU (no TUN created)");
            // End-to-end sing-mux: real VMess server/client on localhost, no system proxy or TUN.
            await using var origin = new HttpEndpoint(IPAddress.Loopback, "multiplex-ok");
            foreach (var protocol in Enum.GetValues<MultiplexProtocol>())
            {
                var (serverPort, _) = Mihomo.GetPorts();
                string path = Path.Combine(scratch, "server.json");
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new { log = new { level = "error" },
                    inbounds = new[] { new { type = "vmess", listen = "127.0.0.1", listen_port = serverPort,
                        users = new[] { new { uuid = Id } }, multiplex = new { enabled = true } } },
                    outbounds = new[] { new { type = "direct" } } }));
                using var server = Start(executables[1], "run", "-c", path);
                var stdout = server.StandardOutput.ReadToEndAsync(); var stderr = server.StandardError.ReadToEndAsync();
                try
                {
                    await Task.Delay(250, deadline.Token);
                    if (server.HasExited) throw new InvalidOperationException(await stdout + await stderr);
                    var fixture = Source(serverPort);
                    var settings = new NetworkOptions { Performance = new(Multiplex: MultiplexMode.Enabled, Protocol: protocol, Streams: 4) };
                    await using var core = await Mihomo.StartAsync(fixture, "VMess", [fixture], null, false, deadline.Token, scratch, settings);
                    using var client = new HttpClient(new HttpClientHandler { Proxy = core.LocalProxy.Proxy(core.Port) });
                    var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => client.GetStringAsync($"http://127.0.0.1:{origin.Port}/", deadline.Token)));
                    Require(responses.All(body => body == "multiplex-ok"), "Multiplexed VMess traffic was corrupted.");
                    Console.WriteLine($"PASS real Mihomo -> sing-box VMess {protocol}: 12 parallel requests forwarded on localhost without TUN or system proxy changes");
                }
                finally { if (!server.HasExited) server.Kill(entireProcessTree: true); await server.WaitForExitAsync(); await Task.WhenAll(stdout, stderr); }
            }
        }
        finally { Directory.Delete(scratch, true); }

        async Task Check(string executable, string payload, string key, params string[] args)
        {
            string path = Path.Combine(scratch, key + ".json");
            await File.WriteAllTextAsync(path, payload);
            using var check = Start(executable, args.Append(path).ToArray());
            var stdout = check.StandardOutput.ReadToEndAsync(); var stderr = check.StandardError.ReadToEndAsync();
            await check.WaitForExitAsync(deadline.Token);
            if (check.ExitCode != 0) throw new InvalidOperationException(key + " config check failed: " + await stdout + await stderr);
        }
    }

    private static Process Start(string executable, params string[] args)
    {
        var start = new ProcessStartInfo(Path.GetFullPath(executable)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start)!;
    }

    private static void Require(bool result, string message) { if (!result) throw new InvalidOperationException(message); }
}
