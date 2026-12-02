using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Http;
using System.Security.Principal;
using VPNDesktop;

internal static class HostedSessionChecks
{
    public static async Task RunAsync(string scratch, Profile first, Profile second, CancellationToken token, string? singBox = null, string? xrayDirectory = null)
    {
        string pipeName = "Linkway.Host.Test." + Guid.NewGuid().ToString("N");
        string runtime = Path.Combine(scratch, "background-runtime");
        Directory.CreateDirectory(runtime);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "mihomo.exe"), Path.Combine(runtime, "mihomo.exe"));
        foreach (string name in new[] { "VPNDesktop.dll", "VPNDesktop.deps.json", "VPNDesktop.runtimeconfig.json", "YamlDotNet.dll" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, name), Path.Combine(runtime, name));
        File.Copy(Path.Combine(AppContext.BaseDirectory, "VPNDesktop.exe"), Path.Combine(runtime, DirectServerCheck.ExecutableName));

        int systemProxy = 0;
        var hostInstance = new VpnSessionHost(pipeName, runtime, port => systemProxy = port, () => systemProxy = 0);
        var host = hostInstance.ServeAsync();
        var source = HostedSource.From(first with { CabinetPlanId = 4321 });
        var other = HostedSource.From(second);
        var config = new HostedConfiguration(source, first.Nodes[0].Name, [source, other], null, null, false, false, false);
        try
        {
            if (singBox is not null)
                await VerifySingBoxAsync(singBox);
            if (xrayDirectory is not null)
                await VerifyXrayAsync(xrayDirectory);

            using (var refused = await OpenAsync(new("start", config)))
            {
                try
                {
                    await CommitAsync<HostedAttachment>(refused, confirm: false);
                    throw new InvalidOperationException("The background session accepted a cancelled start.");
                }
                catch (IOException) { }
            }
            if (systemProxy != 0 || (await SendAsync<HostedStatus>(new("status"))).Connected)
                throw new InvalidOperationException("A cancelled start must restore the previous network state.");

            HostedAttachment started;
            using (var ui = await OpenAsync(new("start", config)))
                started = await CommitAsync<HostedAttachment>(ui, confirm: true);

            var connection = started.Connection ?? throw new InvalidOperationException("Background connection is missing.");
            if (connection.Runtime?.Fingerprint != RuntimeCompatibility.Read(runtime, CoreKind.Mihomo, false).Fingerprint ||
                connection.Runtime.Directory != Path.GetFullPath(runtime))
                throw new InvalidOperationException("The host did not report the identity of the running runtime snapshot.");
            await VerifyDirectCheckAsync(CoreKind.Mihomo);
            if (!connection.AutomaticStatusSupported ||
                await SendAsync<AutomaticRouteStatus?>(new("automatic-route")) is not null)
                throw new InvalidOperationException("The host did not expose automatic status only for automatic routing.");
            using var handler = new HttpClientHandler { Proxy = connection.LocalProxy!.Proxy(connection.Port) };
            using var browser = new HttpClient(handler);
            if (systemProxy != connection.Port || await browser.GetStringAsync("http://background.test/", token) != "primary")
                throw new InvalidOperationException("Traffic did not survive closing the first interface connection.");
            var route = await SendAsync<RouteProbeResult>(new("probe-route", Destination: "background.test"));
            if (route is not { Policy: "VPN", Outbound: "Same name" })
                throw new InvalidOperationException("The background host did not return the observed route.");

            var restored = await SendAsync<HostedAttachment>(new("attach"));
            if (!restored.Status.Connected || restored.Connection?.Started != connection.Started ||
                restored.Connection.Source.CabinetPlan != 4321 || restored.Connection.Port != connection.Port)
                throw new InvalidOperationException("A new interface failed to attach to the same protected session.");

            var alternate = config with { Source = other, Node = second.Nodes[0].Name };
            using (var ui = await OpenAsync(new("apply", alternate)))
                _ = await CommitAsync<HostedConnection>(ui, confirm: true);
            if (await browser.GetStringAsync("http://background.test/", token) != "secondary")
                throw new InvalidOperationException("The reattached interface could not switch the server.");

            var changed = alternate with
            {
                BypassLan = true,
                Network = new NetworkOptions(FakeIp: false, Resolvers: "tls://1.1.1.1",
                    DomainResolvers: "background.test=https://1.0.0.1/dns-query"),
                Routing = RoutingProfile.Create("Live edits") with
                {
                    Rules = [new(RouteMatch.Domain, "background.test", RouteProtocol.Tcp,
                        new(RouteKind.Server, new RouteServer(RouteServer.SourceKey(source.Restore()), first.Nodes[0].Name)))]
                }
            };
            // Exercise live guard updates and failed-save rollback without global
            // WFP filters or changing this fixture's proxy-only core into a TUN.
            var lanGuard = new LanGuard();
            typeof(VpnSessionHost).GetField("guard", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(hostInstance, lanGuard);
            using (var ui = await OpenAsync(new("apply", changed)))
                _ = await CommitAsync<HostedConnection>(ui, confirm: true);
            if (!lanGuard.Allowed) throw new InvalidOperationException("Live LAN setting did not reach the guard.");
            using (var ui = await OpenAsync(new("apply", changed with { BypassLan = false })))
            {
                try
                {
                    _ = await CommitAsync<HostedConnection>(ui, confirm: false);
                    throw new InvalidOperationException("Cancelled LAN change was accepted.");
                }
                catch (IOException) { }
            }
            if (!lanGuard.Allowed) throw new InvalidOperationException("Failed LAN save did not restore previous guard policy.");
            using (var ui = await OpenAsync(new("apply", changed with { BypassLan = false })))
                _ = await CommitAsync<HostedConnection>(ui, confirm: true);
            if (lanGuard.Allowed) throw new InvalidOperationException("Disabling LAN did not remove the guard permission.");
            Console.WriteLine("PASS Live LAN guard enable/disable and cancelled-save rollback with the real Mihomo configuration lifecycle");
            if (await browser.GetStringAsync("http://background.test/", token) != "primary" ||
                await browser.GetStringAsync("http://unmatched.test/", token) != "secondary" ||
                (await SendAsync<HostedAttachment>(new("attach"))).Connection?.Started != connection.Started)
                throw new InvalidOperationException("Live routing and network edits did not preserve the background session.");
            Console.WriteLine("PASS Routing rules and DNS settings are accepted together by the running background core");

            var traffic = await SendAsync<(long Download, long Upload, ActiveConnection[] Connections)>(new("traffic"));
            if (traffic.Connections is null)
                throw new InvalidOperationException("The host did not expose traffic statistics correctly.");
            Console.WriteLine("PASS Background VPN survives UI detach, reattaches and changes routes on the original port");
        }
        catch (Exception error) when (singBox is not null)
        {
            Console.Error.WriteLine(error);
            throw;
        }
        finally
        {
            _ = await SendAsync<HostedStatus>(new("stop"));
            await host.WaitAsync(token);
            if (singBox is not null)
                File.Delete(Path.Combine(runtime, SingBoxInstallation.ExecutableName));
            if (xrayDirectory is not null)
                foreach (string name in new[] { "xray.exe", "geoip.dat", "geosite.dat", "wintun.dll" })
                    File.Delete(Path.Combine(runtime, name));
        }
        if (systemProxy != 0 || Directory.EnumerateDirectories(runtime, "session-*").Any())
            throw new InvalidOperationException("Explicit disconnect did not clean up the background VPN.");
        File.Delete(Path.Combine(runtime, "mihomo.exe"));
        File.Delete(Path.Combine(runtime, "session-host.lock"));
        foreach (string name in new[] { "VPNDesktop.dll", "VPNDesktop.deps.json", "VPNDesktop.runtimeconfig.json", "YamlDotNet.dll", DirectServerCheck.ExecutableName })
            File.Delete(Path.Combine(runtime, name));
        Directory.Delete(runtime);
        Console.WriteLine("PASS Disconnect releases the background session and its simulated system proxy");

        async Task VerifySingBoxAsync(string executable)
        {
            File.Copy(executable, Path.Combine(runtime, SingBoxInstallation.ExecutableName));
            var experimental = config with
            {
                Core = CoreKind.SingBox,
                Routing = RoutingProfile.Create("sing-box fixture") with
                {
                    Rules = [new(RouteMatch.Domain, "background.test", RouteProtocol.Any, new(RouteKind.Main)),
                        new(RouteMatch.Address, "127.0.0.1", RouteProtocol.Any, new(RouteKind.Direct))]
                }
            };
            HostedAttachment result;
            using (var pipe = await OpenAsync(new("start-sing-box", experimental)))
                result = await CommitAsync<HostedAttachment>(pipe, confirm: true);
            if (result.Connection is not { Core: CoreKind.SingBox, Tun: false } alternate || systemProxy != alternate.Port)
                throw new InvalidOperationException("The connection was not activated with sing-box in proxy mode.");
            await VerifyDirectCheckAsync(CoreKind.SingBox);
            using var handler = new HttpClientHandler { Proxy = alternate.LocalProxy!.Proxy(alternate.Port) };
            using var browser = new HttpClient(handler);
            int directPort = ServerEndpoint.Read(second.Content)[second.Nodes[0].Name].Port;
            if (alternate.LocalProxy != experimental.LocalProxy) throw new InvalidOperationException("Hosted proxy credentials changed during IPC.");
            browser.DefaultRequestHeaders.Add("Proxy-Authorization", alternate.LocalProxy!.Authorization);
            string backgroundBody = await browser.GetStringAsync("http://background.test/", token);
            Console.WriteLine("PASS sing-box authenticated hostname request");
            string directBody = await browser.GetStringAsync($"http://127.0.0.1:{directPort}/", token);
            if (backgroundBody != "primary" || directBody != "secondary" ||
                (await SendAsync<HostedAttachment>(new("attach"))).Connection?.Core != CoreKind.SingBox)
                throw new InvalidOperationException("The sing-box session lost forwarding or its identity during reattachment.");
            var traffic = await SendAsync<(long Download, long Upload, ActiveConnection[] Connections)>(new("traffic"));
            if (traffic.Download <= 0)
                throw new InvalidOperationException("No traffic was recorded by sing-box.");
            _ = await SendAsync<HostedStatus>(new("stop", Flag: true));
            if (systemProxy != 0 || Directory.EnumerateFiles(runtime, "sing-box-*.json").Any())
                throw new InvalidOperationException("Stopping sing-box left proxy settings or session configuration behind.");
            Console.WriteLine("PASS sing-box proxies traffic, reports counters, survives reattachment and restores proxy state");
            if (Environment.GetEnvironmentVariable("LINKWAY_TEST_TUN") == "1")
            {
                var tun = experimental with { Tun = true, Guard = true };
                using (var pipe = await OpenAsync(new("start-sing-box", tun)))
                    result = await CommitAsync<HostedAttachment>(pipe, confirm: true);
                if (result.Connection?.Tun != true || !result.Status.Guard || systemProxy != 0)
                    throw new InvalidOperationException("TUN with Kill Switch was not activated.");
                var adapter = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                    .Single(item => item.Name == RoutingConfig.TunDevice);
                var properties = adapter.GetIPProperties();
                using var ordinary = new HttpClient(new SocketsHttpHandler
                {
                    UseProxy = false,
                    ConnectCallback = async (context, cancellation) =>
                    {
                        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                        try
                        {
                            WindowsDirectProbe.Bind(socket, properties.UnicastAddresses.First(item =>
                                item.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).Address,
                                properties.GetIPv4Properties()!.Index);
                            await socket.ConnectAsync(context.DnsEndPoint, cancellation);
                            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                        }
                        catch { socket.Dispose(); throw; }
                    }
                });
                if (await ordinary.GetStringAsync("http://93.184.216.34/", token) != "primary")
                    throw new InvalidOperationException("Windows traffic did not pass through TUN.");
                var paths = WindowsDirectProbe.GetPaths();
                if (await WindowsDirectProbe.MeasureAsync(new("1.1.1.1", 443, true), paths, token) is not null)
                    throw new InvalidOperationException("Kill Switch allowed a physical-interface bypass.");
                var processes = System.Diagnostics.Process.GetProcessesByName("sing-box");
                foreach (var process in processes)
                    using (process)
                        if (process.MainModule?.FileName == Path.Combine(runtime, SingBoxInstallation.ExecutableName))
                        {
                            process.Kill();
                            await process.WaitForExitAsync(token);
                        }
                await Task.Delay(1500, token);
                var crashed = await SendAsync<HostedStatus>(new("status"));
                if (crashed.Connected || !crashed.Guard ||
                    await WindowsDirectProbe.MeasureAsync(new("1.1.1.1", 443, true), paths, token) is not null)
                    throw new InvalidOperationException("Kill Switch did not retain its block after a core crash.");
                Console.WriteLine("PASS Windows TUN forwarding and Kill Switch physical bypass protection before and after a sing-box crash");
                using (var pipe = await OpenAsync(new("start-sing-box", tun)))
                    result = await CommitAsync<HostedAttachment>(pipe, confirm: true);
                if (!result.Status.Guard || await ordinary.GetStringAsync("http://93.184.216.34/", token) != "primary")
                    throw new InvalidOperationException("Guarded TUN did not recover.");
                _ = await SendAsync<HostedStatus>(new("stop", Flag: true));
            }
        }

        async Task VerifyXrayAsync(string directory)
        {
            foreach (string name in new[] { "xray.exe", "geoip.dat", "geosite.dat", "wintun.dll" })
                File.Copy(Path.Combine(directory, name), Path.Combine(runtime, name));
            var experimental = config with
            {
                Core = CoreKind.Xray,
                Routing = RoutingProfile.Create("Xray background fixture") with
                {
                    Rules = [new(RouteMatch.Domain, "background.test", RouteProtocol.Any, new(RouteKind.Main)),
                        new(RouteMatch.Address, "127.0.0.1", RouteProtocol.Any, new(RouteKind.Direct))]
                }
            };
            HostedAttachment result;
            using (var pipe = await OpenAsync(new("start-xray", experimental)))
                result = await CommitAsync<HostedAttachment>(pipe, confirm: true);
            if (result.Connection is not { Core: CoreKind.Xray, Tun: false } connection || systemProxy != connection.Port)
                throw new InvalidOperationException("The host did not activate Xray with its own protected proxy.");
            await VerifyDirectCheckAsync(CoreKind.Xray);
            using var browser = new HttpClient(new HttpClientHandler { Proxy = connection.LocalProxy!.Proxy(connection.Port) });
            browser.DefaultRequestHeaders.Add("Proxy-Authorization", connection.LocalProxy!.Authorization);
            int directPort = ServerEndpoint.Read(second.Content)[second.Nodes[0].Name].Port;
            if (await browser.GetStringAsync("http://background.test/", token) != "primary" ||
                await browser.GetStringAsync($"http://127.0.0.1:{directPort}/", token) != "secondary")
                throw new InvalidOperationException("Xray did not preserve VPN and direct routing.");
            var restored = await SendAsync<HostedAttachment>(new("attach"));
            if (restored.Connection?.Started != connection.Started || restored.Connection.LocalProxy != experimental.LocalProxy)
                throw new InvalidOperationException("Reattaching Xray lost its identity or proxy credentials.");
            var traffic = await SendAsync<(long Download, long Upload, ActiveConnection[] Connections)>(new("traffic"));
            if (traffic.Download <= 0) throw new InvalidOperationException("Xray traffic counters remained empty.");
            _ = await SendAsync<HostedStatus>(new("stop", Flag: true));
            if (systemProxy != 0 || Directory.EnumerateFiles(runtime, "xray-*.json").Any())
                throw new InvalidOperationException("Stopping Xray did not restore the proxy or remove its session config.");
            Console.WriteLine("PASS Xray background session: authenticated proxy, VPN/direct routing, counters, reattachment and disconnect cleanup");
        }

        async Task VerifyDirectCheckAsync(CoreKind kind)
        {
            await VerifyUpdatedInterfaceAsync(kind);
            int port = ServerEndpoint.Read(second.Content)[second.Nodes[0].Name].Port;
            int before = systemProxy;
            int?[] result = await SendAsync<int?[]>(new("check-servers-direct", Endpoints: [new("127.0.0.1", port, true)]));
            if (result is not [> 0] || systemProxy != before || !(await SendAsync<HostedStatus>(new("status"))).Connected)
                throw new InvalidOperationException("DIRECT check changed the active VPN session.");
            Console.WriteLine($"PASS {kind}: DIRECT worker checks TCP while the real loopback core session remains connected");
        }

        async Task VerifyUpdatedInterfaceAsync(CoreKind kind)
        {
            var before = (await SendAsync<HostedAttachment>(new("attach"))).Connection!;
            string path = Path.Combine(scratch, "update-settings.json");
            try
            {
                var previous = new ClientSettings(Tun: true) { LocalProxy = before.LocalProxy!,
                    LocalProxyVersion = "1.5.1-beta.32+previous-build" };
                previous.Save(path);
                // This is the startup path of the new interface after replacing its files.
                var loaded = ClientSettings.Load(path).EnsureLocalProxy();
                if (loaded.LocalProxy != before.LocalProxy)
                    throw new InvalidOperationException("Updating the interface rotated the active VPN password.");

                // Stale settings must adopt the running session, rather than stop/restart it.
                var stale = loaded with { LocalProxy = LocalProxyCredentials.Generate() };
                stale.Save(path);
                var reattached = (await SendAsync<HostedAttachment>(new("attach"))).Connection!;
                var reconciled = ClientSettings.Load(path).EnsureLocalProxy().UseSessionProxy(reattached.LocalProxy!);
                reconciled.Save(path);
                var restored = ClientSettings.Load(path).EnsureLocalProxy();
                var after = (await SendAsync<HostedAttachment>(new("attach"))).Connection!;
                if (before.Started != after.Started || before.Port != after.Port || before.LocalProxy != after.LocalProxy ||
                    restored.LocalProxy != after.LocalProxy || !restored.Tun)
                    throw new InvalidOperationException("Reattaching the updated interface changed the background session.");
                using var browser = new HttpClient(new HttpClientHandler { Proxy = restored.LocalProxy.Proxy(after.Port) });
                browser.DefaultRequestHeaders.Add("Proxy-Authorization", restored.LocalProxy.Authorization);
                if (await browser.GetStringAsync("http://background.test/", token) != "primary")
                    throw new InvalidOperationException("The updated interface could not use the running VPN credentials.");
                Console.WriteLine($"PASS {kind}: new UI settings preserve password, stale settings adopt active session, same start/port and live traffic");
            }
            finally { File.Delete(path); File.Delete(path + ".new"); }
        }

        async Task<T> SendAsync<T>(HostRequest request)
        {
            using var pipe = await OpenAsync(request);
            return HostProtocol.Result<T>(await HostProtocol.ReadAsync<HostReply>(pipe, token));
        }

        async Task<T> CommitAsync<T>(NamedPipeClientStream pipe, bool confirm)
        {
            var response = await HostProtocol.ReadAsync<HostReply>(pipe, token);
            if (!response.Prepared)
            {
                _ = HostProtocol.Result<T>(response);
                throw new InvalidOperationException("The background host skipped the confirmation handshake.");
            }
            await HostProtocol.WriteAsync(pipe, confirm, token);
            return HostProtocol.Result<T>(await HostProtocol.ReadAsync<HostReply>(pipe, token));
        }

        async Task<NamedPipeClientStream> OpenAsync(HostRequest request)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                HostProtocol.PipeFlags, TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(3000, token);
                await HostProtocol.WriteAsync(pipe, request, token);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }
    }

    private sealed class LanGuard : ISessionGuard
    {
        internal bool Allowed;
        public void SetLanAccess(bool enabled) => Allowed = enabled;
        public void AllowTunAdapter() { }
        public void BlockTunAdapter() { }
        public IDisposable AllowServerProbe(string executable) => new LanGuard();
        public void Dispose() { }
    }
}
