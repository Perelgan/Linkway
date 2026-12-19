using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Principal;
using Linkway;

internal static class NetworkSafetyChecks
{
    public static async Task RunAsync()
    {
        await TunControlChecks.RunAsync();
        Require(TunSafety.IsVpnTunnel("Mihomo", "Meta Tunnel", (NetworkInterfaceType)53), "Koala Meta Tunnel");
        Require(TunSafety.IsVpnTunnel("custom", "Meta Tunnel #2", (NetworkInterfaceType)53), "renamed Meta tunnel");
        Require(!TunSafety.IsVpnTunnel("virtual", "Virtual NIC", (NetworkInterfaceType)53), "unrelated virtual NIC");
        Require(WindowsProxy.IsConfigured(3, "127.0.0.1:7890", ""), "active local proxy");
        Require(WindowsProxy.IsConfigured(5, "", "http://localhost/proxy.pac"), "active PAC");
        Require(!WindowsProxy.IsConfigured(1, "127.0.0.1:7890", "old.pac"), "disabled proxy");
        Require(TunSafety.IsVpnTunnel("Meta", "Wintun Userspace Tunnel", NetworkInterfaceType.Ethernet), "Koala Wintun detection");
        Require(TunSafety.IsVpnTunnel("happ-xray", "Happ Tunnel", NetworkInterfaceType.Ethernet), "Happ Xray detection");
        Require(TunSafety.IsVpnTunnel("happ-tun", "sing-tun Tunnel", NetworkInterfaceType.Ethernet), "Happ sing-box detection");
        Require(TunSafety.IsVpnTunnel("WireGuard", "WireGuard Tunnel", NetworkInterfaceType.Ethernet), "WireGuard detection");
        Require(!TunSafety.IsVpnTunnel("Ethernet", "Realtek PCIe GbE", NetworkInterfaceType.Ethernet), "physical Ethernet is permitted");
        Require(!TunSafety.IsVpnTunnel("vEthernet", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet), "Hyper-V is permitted");
        Require(!TunSafety.IsVpnTunnel("Teredo", "Microsoft Teredo Tunneling Adapter", NetworkInterfaceType.Tunnel), "Teredo is permitted");
        Require(!StartupFailure.Describe(new HttpRequestException("secret://user:password@private/")).Contains("password"), "untrusted exception credentials are hidden");
        var diagnostics = new CoreStartupDiagnostics();
        diagnostics.Observe("Start TUN listening error: configure tun interface: The system cannot find the file specified. secret://user:password@private/");
        Require(diagnostics.Hint is not null && diagnostics.Hint.Contains("TUN") && !diagnostics.Hint.Contains("password"), "known Windows TUN failure is classified without credentials");
        diagnostics.Observe("connection failed to secret://user:password@private/");
        Require(diagnostics.Hint is { } safeHint && !safeHint.Contains("password"), "unrecognized logs cannot replace the fixed diagnostic");
        Console.WriteLine("PASS Foreign VPN recognition and safe startup diagnostics");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        string runtime = Path.Combine(Path.GetTempPath(), "Linkway-network-safety-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runtime);
        string pipeName = "Linkway.NetworkSafety.Test." + Guid.NewGuid().ToString("N");
        var guards = new List<FakeGuard>();
        var cores = new List<FakeCore>();
        bool rejectTunnel = false, failStart = false, failAllow = false, failDispose = false;
        var host = new VpnSessionHost(pipeName, runtime, _ => throw new InvalidOperationException("Real proxy must not change"),
            () => throw new InvalidOperationException("Real proxy must not change"),
            _ => { var guard = new FakeGuard { FailAllow = failAllow }; guards.Add(guard); return guard; },
            () => { if (rejectTunnel) throw new IOException("Foreign VPN active"); },
            (_, _, _) =>
            {
                if (failStart) throw new IOException("Injected startup failure");
                var core = new FakeCore { FailDispose = failDispose }; cores.Add(core); return Task.FromResult<IAlternativeCore>(core);
            }, readRuntime: (_, _) => new("fixture", runtime, "test"));
        var serving = host.ServeAsync();
        var profile = new Profile(Guid.NewGuid(), "Fixture", null, "", [new Node("Fixture", "Http")], "Fixture");
        var source = HostedSource.From(profile);
        var config = new HostedConfiguration(source, "Fixture", [source], null, null, false, true, true, CoreKind.SingBox);
        try
        {
            rejectTunnel = true;
            await Start(expectSuccess: false);
            Require(guards.Count == 0 && cores.Count == 0, "foreign VPN prevents guard/core creation");
            rejectTunnel = false;

            failStart = true;
            await Start(expectSuccess: false);
            Require(guards[^1].Disposed && !(await Status()).Guard, "failure before core assignment releases guard");
            failStart = false;

            failAllow = true;
            await Start(expectSuccess: false);
            Require(guards[^1].Disposed && cores[^1].Disposed && !(await Status()).Guard, "TUN permission failure cleans core and guard");
            failAllow = false;

            failAllow = failDispose = true;
            await Start(expectSuccess: false);
            Require(guards[^1].Disposed && cores[^1].Disposed && !(await Status()).Guard, "core disposal error still releases guard");
            failAllow = failDispose = false;

            await Start(expectSuccess: false, confirm: false);
            Require(guards[^1].Disposed && cores[^1].Disposed && !(await Status()).Connected, "cancelled persistence cleans core and guard");
            using (var abandoned = await Open(new("start-sing-box", config)))
                Require((await HostProtocol.ReadAsync<HostReply>(abandoned, token)).Prepared, "host prepared an abandoned start");
            for (int attempt = 0; attempt < 30 && !guards[^1].Disposed; attempt++)
                await Task.Delay(50, token);
            Require(guards[^1].Disposed && cores[^1].Disposed && !(await Status()).Guard, "UI pipe disconnect rolls back a prepared start");
            Console.WriteLine("PASS Startup failure, TUN failure and cancelled confirmation release the Kill Switch");

            await Start(expectSuccess: true);
            Require(!guards[^1].LanAllowed, "LAN disabled policy reaches the guard");
            int allowed = guards[^1].AllowCount;
            for (int attempt = 0; attempt < 30 && guards[^1].AllowCount == allowed; attempt++)
                await Task.Delay(100, token);
            Require(guards[^1].AllowCount > allowed, "healthy VPN refreshes TUN interface permissions after adapter recreation");
            host.ReleaseExpiredGuard(DateTimeOffset.UtcNow.AddHours(1));
            Require((await Status()).Guard && !guards[^1].Disposed, "healthy VPN retains protection");
            cores[^1].Exited = true;
            for (int attempt = 0; attempt < 30 && !cores[^1].Disposed; attempt++)
                await Task.Delay(100, token);
            Require(cores[^1].Disposed && (await Status()).Guard, "core crash temporarily retains protection");
            host.ReleaseExpiredGuard(DateTimeOffset.UtcNow);
            Require((await Status()).Guard, "recovery window does not expire early");
            host.ReleaseExpiredGuard(DateTimeOffset.UtcNow + VpnSessionHost.GuardRecoveryWindow + TimeSpan.FromSeconds(1));
            Require(!(await Status()).Guard && guards[^1].Disposed, "recovery deadline releases guard without UI");
            Console.WriteLine("PASS Core crash protection expires without UI; healthy VPN stays protected");

            await Start(expectSuccess: true);
            cores[^1].Exited = true;
            for (int attempt = 0; attempt < 30 && !cores[^1].Disposed; attempt++)
                await Task.Delay(100, token);
            failStart = true;
            await Start(expectSuccess: false);
            Require(guards.All(guard => guard.Disposed) && !(await Status()).Guard, "failed recovery cannot retain old/new guard");
            failStart = false;
            config = config with { BypassLan = true };
            await Start(expectSuccess: true);
            Require(guards[^1].LanAllowed, "LAN enabled policy reaches the guard");
            Console.WriteLine("PASS Failed reconnect releases both old and new guards; subsequent start succeeds");
        }
        finally
        {
            using var pipe = await Open(new("stop"));
            _ = HostProtocol.Result<HostedStatus>(await HostProtocol.ReadAsync<HostReply>(pipe, token));
            await serving.WaitAsync(token);
            Require(guards.All(guard => guard.Disposed) && cores.All(core => core.Disposed), "disconnect releases all owned resources");
            File.Delete(Path.Combine(runtime, "session-host.lock"));
            Directory.Delete(runtime);
        }
        Console.WriteLine("PASS Network safety lifecycle checks used fake cores/guards and left system networking unchanged");

        async Task<HostedStatus> Status()
        {
            using var pipe = await Open(new("status"));
            return HostProtocol.Result<HostedStatus>(await HostProtocol.ReadAsync<HostReply>(pipe, token));
        }

        async Task Start(bool expectSuccess, bool confirm = true)
        {
            using var pipe = await Open(new("start-sing-box", config));
            var reply = await HostProtocol.ReadAsync<HostReply>(pipe, token);
            if (reply.Prepared)
            {
                await HostProtocol.WriteAsync(pipe, confirm, token);
                reply = await HostProtocol.ReadAsync<HostReply>(pipe, token);
            }
            Require((reply.Error is null) == expectSuccess, "startup result matches expected outcome");
        }

        async Task<NamedPipeClientStream> Open(HostRequest request)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                HostProtocol.PipeFlags, TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(3000, token);
                await HostProtocol.WriteAsync(pipe, request, token);
                return pipe;
            }
            catch { pipe.Dispose(); throw; }
        }
    }

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }

    private sealed class FakeGuard : ISessionGuard
    {
        public bool LanAllowed;
        public void SetLanAccess(bool enabled) => LanAllowed = enabled;
        public bool Disposed, FailAllow;
        public int AllowCount;
        public void AllowTunAdapter() { AllowCount++; if (FailAllow) throw new IOException("Injected permission failure"); }
        public void BlockTunAdapter() { }
        public IDisposable AllowServerProbe(string executable) => new FakeGuard();
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeCore : IAlternativeCore
    {
        public bool Exited { get; set; }
        public bool Disposed, FailDispose;
        public int Port => 32123;
        public CoreKind Kind => CoreKind.SingBox;
        public string Version => "fixture";
        public Task<(long Download, long Upload, ActiveConnection[] Connections)> GetTrafficAsync(CancellationToken token) =>
            Task.FromResult((0L, 0L, Array.Empty<ActiveConnection>()));
        public Task<int?> CheckMainRouteAsync(CancellationToken token) => Task.FromResult<int?>(1);
        public ValueTask DisposeAsync()
        {
            Disposed = true; Exited = true;
            if (FailDispose) throw new IOException("Injected core disposal failure");
            return ValueTask.CompletedTask;
        }
    }
}
