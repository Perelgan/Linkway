using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VPNDesktop;

internal static class ProxySecurityChecks
{
    public static async Task RunAsync(string[] executables)
    {
        string scratch = Path.Combine(Path.GetTempPath(), "Linkway-proxy-security-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            VerifySettings(scratch);
            await using var origin = new HttpEndpoint(IPAddress.Loopback, "authenticated");
            var node = new Node("Fixture", "Http");
            var profile = new Profile(Guid.NewGuid(), "Fixture", null,
                "proxies:\n  - {name: Fixture, type: http, server: 127.0.0.1, port: " + origin.Port + "}", [node], node.Name);
            var routing = RoutingProfile.Create("Proxy security") with { Default = new(RouteKind.Main) };
            var credentials = LocalProxyCredentials.Generate();
            foreach (var (executable, kind) in executables.Zip(new[] { CoreKind.Mihomo, CoreKind.SingBox, CoreKind.Xray }))
            {
                var (port, controller) = Mihomo.GetPorts();
                string directory = Path.Combine(scratch, kind.ToString());
                Directory.CreateDirectory(directory);
                var config = new HostedConfiguration(HostedSource.From(profile), node.Name, [HostedSource.From(profile)],
                    routing, null, false, false, false, kind) { LocalProxy = credentials };
                string payload;
                if (kind == CoreKind.Mihomo)
                {
                    var compiled = RoutingConfig.Build(port, controller, "controller-test-secret", profile, node.Name,
                        [profile], routing, false).WithLocalProxy(credentials);
                    foreach (var file in compiled.Files) await File.WriteAllTextAsync(Path.Combine(directory, file.Key), file.Value);
                    payload = compiled.Payload(false);
                }
                else payload = kind == CoreKind.SingBox ? SingBoxConfig.Build(config, port, controller, "controller-test-secret")
                    : XrayConfig.Build(config, port, controller);
                string path = Path.Combine(directory, "config.json");
                await File.WriteAllTextAsync(path, payload);
                var start = new ProcessStartInfo(Path.GetFullPath(executable))
                {
                    WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardError = true, RedirectStandardOutput = true
                };
                foreach (string arg in kind == CoreKind.Mihomo ? new[] { "-d", directory, "-f", path } : new[] { "run", "-c", path })
                    start.ArgumentList.Add(arg);
                using var core = Process.Start(start)!;
                var stdout = core.StandardOutput.ReadToEndAsync();
                var stderr = core.StandardError.ReadToEndAsync();
                try
                {
                    await Task.Delay(500, deadline.Token);
                    if (core.HasExited) throw new InvalidOperationException(kind + " startup failed: " + await stdout + await stderr);
                    await CheckHttp(null, HttpStatusCode.ProxyAuthenticationRequired);
                    await CheckHttp(credentials with { Password = new string('0', 64) }, HttpStatusCode.ProxyAuthenticationRequired);
                    await CheckHttp(credentials, HttpStatusCode.OK);
                    await CheckConnect(credentials);
                    if (kind != CoreKind.Xray)
                    {
                        await CheckSocks(null, success: false);
                        await CheckSocks(credentials with { Password = new string('0', 64) }, success: false);
                        await CheckSocks(credentials, success: true);
                    }
                    Console.WriteLine($"PASS {kind}: anonymous and wrong-password HTTP rejected, generated password accepted" +
                        (kind == CoreKind.Xray ? "" : "; SOCKS5 authentication enforced"));
                }
                finally
                {
                    if (!core.HasExited) core.Kill(entireProcessTree: true);
                    await core.WaitForExitAsync();
                }

                async Task CheckHttp(LocalProxyCredentials? login, HttpStatusCode expected)
                {
                    var proxy = new WebProxy("127.0.0.1", port);
                    if (login is not null) proxy.Credentials = new NetworkCredential(login.Username, login.Password);
                    using var client = new HttpClient(new HttpClientHandler { Proxy = proxy, UseProxy = true }) { Timeout = TimeSpan.FromSeconds(4) };
                    HttpResponseMessage result;
                    try { result = await client.GetAsync($"http://127.0.0.1:{origin.Port}/", deadline.Token); }
                    catch (HttpRequestException) when (expected == HttpStatusCode.ProxyAuthenticationRequired) { return; }
                    using var response = result;
                    bool denied = expected == HttpStatusCode.ProxyAuthenticationRequired && response.StatusCode is HttpStatusCode.ProxyAuthenticationRequired or HttpStatusCode.Forbidden;
                    if ((!denied && response.StatusCode != expected) || expected == HttpStatusCode.OK && await response.Content.ReadAsStringAsync() != "authenticated")
                        throw new InvalidOperationException($"{kind}: unexpected HTTP proxy authorization result {response.StatusCode}, expected {expected}.");
                }

                async Task CheckConnect(LocalProxyCredentials login)
                {
                    using var socket = new TcpClient();
                    await socket.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
                    var stream = socket.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT 127.0.0.1:{origin.Port} HTTP/1.1\r\nHost: 127.0.0.1:{origin.Port}\r\nProxy-Authorization: {login.Authorization}\r\n\r\n"), deadline.Token);
                    string response = await reader.ReadLineAsync(deadline.Token) ?? "";
                    if (!response.Contains(" 200 ", StringComparison.Ordinal)) throw new InvalidOperationException(kind + " rejected authenticated CONNECT.");
                    while (await reader.ReadLineAsync(deadline.Token) is { Length: > 0 }) { }
                    await stream.WriteAsync("GET / HTTP/1.1\r\nHost: fixture\r\nConnection: close\r\n\r\n"u8.ToArray(), deadline.Token);
                    if (!(await reader.ReadToEndAsync(deadline.Token)).Contains("authenticated", StringComparison.Ordinal))
                        throw new InvalidOperationException(kind + " failed forwarding over authenticated CONNECT.");
                }

                async Task CheckSocks(LocalProxyCredentials? login, bool success)
                {
                    using var socket = new TcpClient();
                    await socket.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
                    var stream = socket.GetStream();
                    await stream.WriteAsync(new byte[] { 5, 1, login is null ? (byte)0 : (byte)2 }, deadline.Token);
                    byte[] reply = new byte[2];
                    await stream.ReadExactlyAsync(reply, deadline.Token);
                    if (login is null)
                    {
                        if (reply[1] == 0) throw new InvalidOperationException("Anonymous SOCKS5 was accepted.");
                        return;
                    }
                    if (reply[1] != 2) throw new InvalidOperationException("SOCKS5 did not require a password.");
                    byte[] user = Encoding.ASCII.GetBytes(login.Username), pass = Encoding.ASCII.GetBytes(login.Password);
                    await stream.WriteAsync(new byte[] { 1, (byte)user.Length }.Concat(user).Concat(new[] { (byte)pass.Length }).Concat(pass).ToArray(), deadline.Token);
                    await stream.ReadExactlyAsync(reply, deadline.Token);
                    if ((reply[1] == 0) != success) throw new InvalidOperationException("Unexpected SOCKS5 authentication result.");
                }
            }
            await CheckPortGuard(deadline.Token);
        }
        finally { Directory.Delete(scratch, true); }
    }

    private static void VerifySettings(string scratch)
    {
        string path = Path.Combine(scratch, "settings.json");
        File.WriteAllText(path, "{\"Tun\":true,\"DeveloperMode\":false}");
        var settings = ClientSettings.Load(path).EnsureLocalProxy() with { LocalProxyVersion = "1.5.1-beta.31+old-build" };
        settings.Save(path);
        var restored = ClientSettings.Load(path).EnsureLocalProxy();
        if (!restored.Tun || restored.LocalProxy != settings.LocalProxy || File.ReadAllText(path).Contains(settings.LocalProxy.Password))
            throw new InvalidOperationException("Proxy credential migration, persistence or encryption failed.");
        var updated = (restored with { LocalProxyVersion = "1.5.1-beta.32+different-build" }).EnsureLocalProxy();
        if (updated.LocalProxy != restored.LocalProxy || updated.LocalProxy.Password.Length != 64 ||
            LocalProxyCredentials.Generate() == LocalProxyCredentials.Generate())
            throw new InvalidOperationException("A build update must preserve protected proxy credentials; explicit generation must use fresh random data.");
        Console.WriteLine("PASS credential creation, DPAPI storage, stable restart and preservation across build updates");
    }

    private static async Task CheckPortGuard(CancellationToken token)
    {
        if (!HostProtocol.Elevated)
        {
            Console.WriteLine("SKIP local-port WFP runtime checks: requires an elevated test process");
            return;
        }
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            using var listener = new TcpListener(address, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using (var baseline = new TcpClient(address.AddressFamily))
            {
                try { await baseline.ConnectAsync(address, port, token); }
                catch (SocketException)
                {
                    Console.WriteLine($"SKIP WFP {address}: Windows blocks this loopback address before test filters are installed");
                    continue;
                }
            }
            await Scan(expectBlocked: false);
            using (var guard = WindowsKillSwitch.ProtectLocalPorts([port], [Environment.ProcessPath!, Path.Combine(Environment.SystemDirectory, "notepad.exe")]))
            {
                using var allowed = new TcpClient(address.AddressFamily);
                await allowed.ConnectAsync(address, port, token);
                await Scan(expectBlocked: true);
            }
            await Scan(expectBlocked: false);
            Console.WriteLine($"PASS WFP {address}: allowed executable connects, scanner blocked, cleanup restores access");

            async Task Scan(bool expectBlocked)
            {
                var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "$c = [Net.Sockets.TcpClient]::new([Net.Sockets.AddressFamily]::" + address.AddressFamily + "); try { $t = $c.ConnectAsync('" + address + "', " + port + "); if (!$t.Wait(1500)) { exit 2 }; exit 0 } catch { exit 2 } finally { $c.Dispose() }" }) start.ArgumentList.Add(arg);
                using var scanner = Process.Start(start)!;
                await scanner.WaitForExitAsync(token);
                if ((scanner.ExitCode != 0) != expectBlocked) throw new InvalidOperationException("Local-port guard failed to isolate another executable or restore access.");
            }
        }
    }
}
