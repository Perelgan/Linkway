using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using VPNDesktop;

internal static class FakeIpChecks
{
    public static async Task RunAsync(string executable)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = deadline.Token;
        using var upstream = new TcpListener(IPAddress.Loopback, 0);
        upstream.Start();
        int upstreamPort = ((IPEndPoint)upstream.LocalEndpoint).Port;
        int dnsPort;
        using (var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            dnsPort = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        var (proxyPort, controllerPort) = Mihomo.GetPorts();
        var source = new Profile(Guid.NewGuid(), "Fake-IP fixture", null,
            $"proxies:\n  - {{name: Fixture, type: http, server: 127.0.0.1, port: {upstreamPort}}}\nrules:\n  - DOMAIN,fake-ip.test,Fixture\n  - MATCH,REJECT\n",
            [new Node("Fixture", "Http")], "Fixture");
        var routing = RoutingConfig.Build(proxyPort, controllerPort, "fixture", source, "Fixture", [source],
            RoutingProfile.Create("Fake-IP fixture"), false);
        var config = JsonNode.Parse(routing.Payload(false))!.AsObject();
        var dns = config["dns"]!.AsObject();
        Require(dns["enhanced-mode"]!.GetValue<string>() == "fake-ip" && dns["ipv6"]!.GetValue<bool>(),
            "Fake-IP and IPv6 must stay enabled.");
        Require(dns["fake-ip-range6"]!.GetValue<string>() == "2001:2::1/64" &&
            config["tun"]!["inet6-address"]![0]!.GetValue<string>() == "2001:2::1/126" &&
            (string[])RoutingConfig.Tun(true)["inet6-address"] is ["2001:2::1/126"],
            "Initial and live TUN configurations must match the browser-compatible DNS pool.");
        Require(UpdateVersion.Parse("1.6.1") is { DisplayName: "1.6.1" } patch &&
            patch.CompareTo(UpdateVersion.Parse("1.6.0")) > 0,
            "The stable patch must be displayed and ordered as 1.6.1.");

        // All listeners and upstreams are loopback-only; no TUN, system proxy or external DNS is used.
        dns["listen"] = "127.0.0.1:" + dnsPort;
        dns["default-nameserver"] = new JsonArray("127.0.0.1");
        dns["proxy-server-nameserver"] = new JsonArray("127.0.0.1");
        dns["nameserver"] = new JsonArray("127.0.0.1");
        string scratch = Path.Combine(Path.GetTempPath(), "linkway-fake-ip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            foreach (var file in routing.Files) await File.WriteAllTextAsync(Path.Combine(scratch, file.Key), file.Value, token);
            string path = Path.Combine(scratch, "config.json");
            await File.WriteAllTextAsync(path, config.ToJsonString(), token);
            var start = new ProcessStartInfo(Path.GetFullPath(executable))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string arg in new[] { "-d", scratch, "-f", path }) start.ArgumentList.Add(arg);
            using var core = Process.Start(start)!;
            var stdout = core.StandardOutput.ReadToEndAsync();
            var stderr = core.StandardError.ReadToEndAsync();
            try
            {
                IPAddress? ipv4 = null;
                for (int attempt = 0; attempt < 30 && ipv4 is null; attempt++)
                {
                    if (core.HasExited) throw new InvalidOperationException(await stdout + await stderr);
                    try { ipv4 = await Query(1); }
                    catch (Exception error) when (error is SocketException or TimeoutException) { await Task.Delay(100, token); }
                }
                Require(ipv4 is not null && ipv4.GetAddressBytes() is [198, 18, _, _], "DNS A must return the IPv4 benchmark pool.");
                var ipv6 = await Query(28);
                Require(ipv6.GetAddressBytes()[..8].SequenceEqual(IPAddress.Parse("2001:2::").GetAddressBytes()[..8]),
                    "DNS AAAA must return the IPv6 benchmark pool, outside local/loopback address space.");
                Console.WriteLine("PASS real Mihomo DNS: Fake-IP A and AAAA use browser-compatible benchmark ranges");
                for (int attempt = 0; ; attempt++)
                {
                    using var ready = new TcpClient();
                    try { await ready.ConnectAsync(IPAddress.Loopback, proxyPort, token); break; }
                    catch (SocketException) when (attempt < 30) { await Task.Delay(100, token); }
                }
                foreach (var address in new[] { ipv4!, ipv6 })
                {
                    Task serve = ServeProxy();
                    using var client = new TcpClient();
                    await client.ConnectAsync(IPAddress.Loopback, proxyPort, token);
                    var stream = client.GetStream();
                    await stream.WriteAsync(new byte[] { 5, 1, 2 }, token);
                    byte[] reply = new byte[2];
                    await stream.ReadExactlyAsync(reply, token);
                    Require(reply.SequenceEqual(new byte[] { 5, 2 }), "SOCKS5 authentication is required.");
                    byte[] user = Encoding.ASCII.GetBytes(routing.LocalProxy.Username), password = Encoding.ASCII.GetBytes(routing.LocalProxy.Password);
                    await stream.WriteAsync(new byte[] { 1, (byte)user.Length }.Concat(user).Concat(new[] { (byte)password.Length }).Concat(password).ToArray(), token);
                    await stream.ReadExactlyAsync(reply, token);
                    Require(reply[1] == 0, "SOCKS5 authentication failed.");
                    await stream.WriteAsync(new byte[] { 5, 1, 0, address.AddressFamily == AddressFamily.InterNetwork ? (byte)1 : (byte)4 }
                        .Concat(address.GetAddressBytes()).Concat(new byte[] { 1, 187 }).ToArray(), token);
                    byte[] header = new byte[4];
                    await stream.ReadExactlyAsync(header, token);
                    Require(header[1] == 0, "The synthetic IP did not reach its domain route.");
                    byte[] bound = new byte[(header[3] == 1 ? 4 : 16) + 2];
                    await stream.ReadExactlyAsync(bound, token);
                    await stream.WriteAsync("GET / HTTP/1.1\r\nHost: fake-ip.test\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                    using var reader = new StreamReader(stream);
                    Require((await reader.ReadToEndAsync(token)).EndsWith("fake-ip-ok", StringComparison.Ordinal), "The fake address did not forward traffic.");
                    await serve;
                }
                Console.WriteLine("PASS IPv4 and IPv6 fake addresses recover the original domain and forward through its proxy rule (no system network changes)");
            }
            catch (Exception error)
            {
                if (!core.HasExited) core.Kill(entireProcessTree: true);
                await core.WaitForExitAsync();
                throw new InvalidOperationException("Mihomo fixture failed: " + await stdout + await stderr, error);
            }
            finally
            {
                if (!core.HasExited) core.Kill(entireProcessTree: true);
                await core.WaitForExitAsync();
                await Task.WhenAll(stdout, stderr);
            }
        }
        finally { Directory.Delete(scratch, true); }

        async Task<IPAddress> Query(ushort type)
        {
            using var socket = new UdpClient(AddressFamily.InterNetwork);
            socket.Connect(IPAddress.Loopback, dnsPort);
            var request = new List<byte> { 0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
            foreach (string label in "fake-ip.test".Split('.')) { request.Add((byte)label.Length); request.AddRange(Encoding.ASCII.GetBytes(label)); }
            request.AddRange(new byte[] { 0, (byte)(type >> 8), (byte)type, 0, 1 });
            await socket.SendAsync(request.ToArray(), token);
            byte[] answer = (await socket.ReceiveAsync(token).AsTask().WaitAsync(TimeSpan.FromMilliseconds(400), token)).Buffer;
            Require(answer.Length >= request.Count + 12 && answer[3] == 0x80 && answer[7] == 1, "Expected one successful DNS answer.");
            int offset = request.Count;
            Require(answer[offset] == 0xc0 && answer[offset + 1] == 0x0c && answer[offset + 3] == type,
                "Unexpected DNS record encoding.");
            int size = (answer[offset + 10] << 8) | answer[offset + 11];
            return new IPAddress(answer.AsSpan(offset + 12, size));
        }

        async Task ServeProxy()
        {
            using var incoming = await upstream.AcceptTcpClientAsync(token);
            var stream = incoming.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            Require(await reader.ReadLineAsync(token) == "CONNECT fake-ip.test:443 HTTP/1.1", "Mihomo lost the fake address's original domain.");
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), token);
            Require(await reader.ReadLineAsync(token) == "GET / HTTP/1.1", "Missing tunneled request.");
            while (await reader.ReadLineAsync(token) is { Length: > 0 }) { }
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 10\r\nConnection: close\r\n\r\nfake-ip-ok"u8.ToArray(), token);
        }
    }

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }
}
