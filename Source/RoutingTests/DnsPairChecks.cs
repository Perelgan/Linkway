using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using VPNDesktop;

internal static class DnsPairChecks
{
    public static async Task RunAsync(string singBox, string mihomo)
    {
        string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "linkway-dns-pair-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(scratch);
        try
        {
            foreach (bool sing in new[] { true, false })
            foreach (bool domain in new[] { false, true })
                await Verify(sing ? singBox : mihomo, sing, domain, scratch);
        }
        finally { System.IO.Directory.Delete(scratch, true); }
    }

    private static async Task Verify(string executable, bool sing, bool domain, string scratch)
    {
        using var lifetime = new CancellationTokenSource();
        using var primary = new Upstream(11, lifetime.Token);
        using var backup = new Upstream(22, lifetime.Token);
        using var unrelated = new Upstream(33, lifetime.Token);
        primary.Start(); backup.Start(); unrelated.Start();
        string pair = primary.Endpoint + "\n" + backup.Endpoint;
        var options = new NetworkOptions(Resolvers: domain ? unrelated.Endpoint : pair,
            DomainResolvers: domain ? "pair.test=" + primary.Endpoint + " | " + backup.Endpoint : "");
        int port;
        using (var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        object config;
        if (sing)
        {
            var dns = JsonSerializer.SerializeToNode(SingBoxDns.Build(options))!.AsObject();
            foreach (var server in dns["servers"]!.AsArray().Skip(1)) server!.AsObject().Remove("detour");
            dns["disable_cache"] = true;
            config = new
            {
                log = new { level = "error" }, dns,
                inbounds = new[] { new { type = "direct", tag = "dns-in", listen = "127.0.0.1", listen_port = port, network = "udp" } },
                outbounds = new[] { new { type = "direct", tag = "direct" } },
                route = new { default_domain_resolver = "bootstrap", rules = new[] { new { inbound = new[] { "dns-in" }, action = "hijack-dns" } } }
            };
        }
        else
        {
            var (resolvers, policies) = options.ParseDns("", "DIRECT");
            config = new Dictionary<string, object>
            {
                ["log-level"] = "error", ["mode"] = "rule", ["rules"] = new[] { "MATCH,DIRECT" },
                ["dns"] = new Dictionary<string, object>
                {
                    ["enable"] = true, ["listen"] = "127.0.0.1:" + port, ["enhanced-mode"] = "redir-host",
                    ["nameserver"] = resolvers, ["nameserver-policy"] = policies
                }
            };
        }
        string file = System.IO.Path.Combine(scratch, (sing ? "sing" : "mihomo") + (domain ? "-domain" : "-default") + ".json");
        await System.IO.File.WriteAllTextAsync(file, JsonSerializer.Serialize(config));
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (string arg in sing ? new[] { "run", "-c", file } : new[] { "-d", scratch, "-f", file }) start.ArgumentList.Add(arg);
        using var core = Process.Start(start)!;
        var stdout = core.StandardOutput.ReadToEndAsync();
        var stderr = core.StandardError.ReadToEndAsync();
        try
        {
            await Task.Delay(600);
            if (core.HasExited) throw new InvalidOperationException(await stdout + await stderr);
            await Query("backup-fast", 22, primaryDelay: 1500, backupDelay: 30);
            await Query("primary-fast", 11, primaryDelay: 30, backupDelay: 1500);
            await Query("primary-failed", 22, primaryDelay: 0, backupDelay: 30, primaryError: true);
            await Query("primary-silent", 22, primaryDelay: -1, backupDelay: 30);
            if (domain)
            {
                primary.Error = backup.Error = true;
                primary.Delay = backup.Delay = 0;
                await Send("both-failed.pair.test", expected: null);
                if (unrelated.Queries != 0) throw new InvalidOperationException("A failed domain pair leaked to the default DNS.");
            }
            Console.WriteLine($"PASS {(sing ? "sing-box" : "Mihomo")} {(domain ? "domain" : "default")} pair: both queried, fastest answer, failure and silent-primary recovery");
        }
        finally
        {
            if (!core.HasExited) core.Kill(entireProcessTree: true);
            await core.WaitForExitAsync();
            lifetime.Cancel();
        }

        async Task Query(string name, byte expected, int primaryDelay, int backupDelay, bool primaryError = false)
        {
            primary.Delay = primaryDelay; backup.Delay = backupDelay;
            primary.Error = primaryError; backup.Error = false;
            int a = primary.Queries, b = backup.Queries;
            await Send(name + ".pair.test", expected);
            if (primary.Queries <= a || backup.Queries <= b)
                throw new InvalidOperationException("The DNS pair was not queried together.");
        }

        async Task Send(string host, byte? expected)
        {
            var query = new List<byte> { 0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
            foreach (string label in host.Split('.')) { query.Add((byte)label.Length); query.AddRange(System.Text.Encoding.ASCII.GetBytes(label)); }
            query.AddRange(new byte[] { 0, 0, 1, 0, 1 });
            using var client = new UdpClient();
            client.Connect(IPAddress.Loopback, port);
            var watch = Stopwatch.StartNew();
            await client.SendAsync(query.ToArray());
            var response = await client.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(4));
            if (expected is { } value && (response.Buffer[^1] != value || watch.ElapsedMilliseconds > 1000))
                throw new InvalidOperationException($"{(sing ? "sing-box" : "Mihomo")} did not accept the fast DNS answer: {host}, {watch.ElapsedMilliseconds} ms.");
            if (expected is null && (response.Buffer[3] & 15) != 2)
                throw new InvalidOperationException("A failed DNS pair must return SERVFAIL.");
        }
    }

    private sealed class Upstream(byte answer, CancellationToken token) : IDisposable
    {
        private readonly UdpClient socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        public int Delay = 30, Queries;
        public bool Error;
        public string Endpoint => "udp://127.0.0.1:" + ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        public void Start() => _ = Listen();
        private async Task Listen()
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var request = await socket.ReceiveAsync(token);
                    Interlocked.Increment(ref Queries);
                    int delay = Delay; bool error = Error;
                    _ = Reply(request, delay, error);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }
        private async Task Reply(UdpReceiveResult request, int delay, bool error)
        {
            try
            {
                if (delay < 0) return;
                await Task.Delay(delay, token);
                var response = request.Buffer.ToList();
                // Keep only the original DNS question (the core may append an EDNS record).
                int end = 12;
                while (response[end] != 0) end += response[end] + 1;
                response = response.Take(end + 5).ToList();
                response[2] = 0x81; response[3] = error ? (byte)0x82 : (byte)0x80;
                response[6] = 0; response[7] = error ? (byte)0 : (byte)1;
                response[8] = response[9] = response[10] = response[11] = 0;
                if (!error) response.AddRange(new byte[] { 0xc0, 0x0c, 0, 1, 0, 1, 0, 0, 0, 0, 0, 4, 192, 0, 2, answer });
                await socket.SendAsync(response.ToArray(), request.RemoteEndPoint, token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }
        public void Dispose() => socket.Dispose();
    }
}
