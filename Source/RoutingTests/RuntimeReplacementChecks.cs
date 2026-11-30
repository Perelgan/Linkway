using System.IO;
using System.Text.Json;
using VPNDesktop;

internal static class RuntimeReplacementChecks
{
    public static async Task RunAsync(string? mihomo = null)
    {
        string scratch = Path.Combine(Path.GetTempPath(), "linkway-runtime-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            foreach (string file in new[] { "mihomo.exe", "sing-box.exe", "xray.exe", "geoip.dat", "geosite.dat", "wintun.dll" })
                File.WriteAllText(Path.Combine(scratch, file), "fixture-" + file);
            foreach (var core in Enum.GetValues<CoreKind>())
            {
                string original = RuntimeCompatibility.Fingerprint(scratch, core, false, RuntimeCompatibility.Revision(core));
                File.WriteAllText(Path.Combine(scratch, "VPNDesktop.dll"), Guid.NewGuid().ToString());
                Require(original == RuntimeCompatibility.Fingerprint(scratch, core, false, RuntimeCompatibility.Revision(core)), "UI-only files must not reconnect the VPN.");
                Require(original != RuntimeCompatibility.Fingerprint(scratch, core, false, "next-config"), "Configuration changes must reconnect the VPN.");
                string executable = Path.Combine(scratch, RuntimeCompatibility.Executable(core));
                string contents = File.ReadAllText(executable);
                File.AppendAllText(executable, "new-core");
                Require(original != RuntimeCompatibility.Fingerprint(scratch, core, false, RuntimeCompatibility.Revision(core)), "Core binary changes must reconnect the VPN.");
                File.WriteAllText(executable, contents);
                string tun = RuntimeCompatibility.Fingerprint(scratch, core, true, RuntimeCompatibility.Revision(core));
                File.AppendAllText(Path.Combine(scratch, "wintun.dll"), "new-driver");
                Require(original == RuntimeCompatibility.Fingerprint(scratch, core, false, RuntimeCompatibility.Revision(core)) &&
                    tun != RuntimeCompatibility.Fingerprint(scratch, core, true, RuntimeCompatibility.Revision(core)), "Driver changes must affect TUN sessions only.");
            }
            Require(RuntimeCompatibility.LegacyRevision("1.6-beta.1", CoreKind.Mihomo) != RuntimeCompatibility.Revision(CoreKind.Mihomo) &&
                RuntimeCompatibility.LegacyRevision("1.6.1", CoreKind.Mihomo) != RuntimeCompatibility.Revision(CoreKind.Mihomo),
                "Legacy sessions must detect configuration changes without reconnecting UI-only updates.");
            Console.WriteLine("PASS runtime identity: three cores, configuration revisions, unchanged UI files, TUN-only driver changes and legacy compatibility");
            Require(!RuntimeCompatibility.SupportsPreparedStartup("1.6.1") && !RuntimeCompatibility.SupportsPreparedStartup("1.6-beta.1") &&
                !RuntimeCompatibility.SupportsPreparedStartup("unknown") && RuntimeCompatibility.SupportsPreparedStartup("1.6-beta.2") &&
                RuntimeCompatibility.SupportsPreparedStartup("1.6-beta.3") && RuntimeCompatibility.SupportsPreparedStartup("1.6.2"),
                "Hosts which ignore prepared startup fields must keep their working session rather than enter a blocked rollback.");
        }
        finally { Directory.Delete(scratch, true); }

        foreach (var core in Enum.GetValues<CoreKind>())
        foreach (bool guarded in new[] { false, true })
        {
            var source = HostedSource.From(new Profile(Guid.NewGuid(), "Fixture", null, "", [new("Selected", "Http")], "Selected"));
            var config = new HostedConfiguration(source, "Selected", [source], RoutingProfile.Create("Saved rules"),
                new NetworkOptions { Performance = new(Mtu: 1400) }, false, guarded, guarded, core);
            var previous = new RuntimeStamp("old", "old-runtime", "1.6.1");

            var unchanged = new Operations(config) { Prepared = previous };
            var untouched = await RuntimeReplacement.RunAsync(previous, config, unchanged, CancellationToken.None);
            Require(!untouched.Updated && unchanged.Events.SequenceEqual(["prepare"]), "An identical runtime must preserve the existing session.");

            var good = new Operations(config);
            var replaced = await RuntimeReplacement.RunAsync(previous, config, good, CancellationToken.None);
            Require(replaced.Updated && replaced.Attachment?.Connection?.Runtime?.Fingerprint == "new" && good.Bridges == 0 && good.Started.All(item => item == config),
                "Successful replacement must preserve the exact server, rules, mode and proxy credentials.");
            Require(good.Events.IndexOf("arm:new-runtime") < good.Events.IndexOf("stop") && good.Events.Last() == "release",
                "The bridge must cover every handoff, even with persistent Kill Switch disabled.");
            Require(good.Events.IndexOf("health:new") > good.Events.IndexOf("start:new-runtime") && good.Events.IndexOf("health:new") < good.Events.IndexOf("release"),
                "A running process is not enough: confirm internet through the core before releasing the bridge.");

            var offline = new Operations(config) { OfflineNew = true };
            Require((await RuntimeReplacement.RunAsync(previous, config, offline, CancellationToken.None)).RolledBack &&
                offline.Events.Contains("health:old") && offline.Bridges == 0,
                "A core without connectivity must roll back and confirm the old connection under protection.");
            var offlineBoth = new Operations(config) { OfflineNew = true, OfflineOld = true };
            var blockedOffline = await RuntimeReplacement.RunAsync(previous, config, offlineBoth, CancellationToken.None);
            Require(blockedOffline.RetainedGuard is not null && offlineBoth.Bridges == 1,
                "Two running but offline cores must not release protection.");
            offlineBoth.ManualDisconnect = true;
            await blockedOffline.RetainedGuard!.DisposeAsync();

            var fail = new Operations(config) { FailNew = true };
            var rollback = await RuntimeReplacement.RunAsync(previous, config, fail, CancellationToken.None);
            Require(rollback.RolledBack && rollback.Attachment?.Connection?.Runtime?.Fingerprint == "old" && fail.Bridges == 0,
                "A failed update must restore the previous runtime before releasing protection.");

            var mismatch = new Operations(config) { WrongFingerprint = true };
            Require((await RuntimeReplacement.RunAsync(previous, config, mismatch, CancellationToken.None)).RolledBack,
                "An unconfirmed core identity must roll back.");

            var preparation = new Operations(config) { FailPreparation = true };
            bool failed = false;
            try { await RuntimeReplacement.RunAsync(previous, config, preparation, CancellationToken.None); }
            catch (IOException) { failed = true; }
            Require(failed && preparation.Events.SequenceEqual(["prepare"]), "A preparation failure must leave the working session untouched.");

            {
                var fatal = new Operations(config) { FailNew = true, FailOld = true };
                var blocked = await RuntimeReplacement.RunAsync(previous, config, fatal, CancellationToken.None);
                Require(blocked.Attachment is null && blocked.RetainedGuard is not null && fatal.Bridges == 1,
                    "Failed update and rollback must retain the temporary Kill Switch.");
                fatal.ManualDisconnect = true;
                await blocked.RetainedGuard!.DisposeAsync();
                Require(fatal.Bridges == 0, "Explicit disconnect must release the retained block.");

                if (guarded)
                {
                    var unprotected = new Operations(config) { MissingGuardConfirmation = true };
                    Require((await RuntimeReplacement.RunAsync(previous, config, unprotected, CancellationToken.None)).RolledBack,
                        "An unconfirmed Kill Switch must roll back before releasing the bridge.");
                }
            }
            var denied = new Operations(config) { FailArm = true };
            bool deniedSafely = false;
            try { await RuntimeReplacement.RunAsync(previous, config, denied, CancellationToken.None); }
            catch (IOException) { deniedSafely = true; }
            Require(deniedSafely && !denied.Events.Contains("stop"), "The old VPN must not stop if temporary blocking cannot be armed.");
            using var interrupted = new CancellationTokenSource();
            var cancelDuringStop = new Operations(config) { CancelFirstStop = interrupted };
            Require((await RuntimeReplacement.RunAsync(previous, config, cancelDuringStop, interrupted.Token)).RolledBack && cancelDuringStop.Bridges == 0,
                "Cancellation during handoff must roll back with an independent recovery token.");
            var cancelled = new Operations(config);
            using var stop = new CancellationTokenSource(); stop.Cancel();
            try { await RuntimeReplacement.RunAsync(previous, config, cancelled, stop.Token); }
            catch (OperationCanceledException) { }
            Require(!cancelled.Events.Contains("stop"), "Cancellation before the handoff must keep the original VPN.");
        }
        Console.WriteLine("PASS runtime handoff: three cores, preserved settings, connectivity before release, offline rollback/retained block, legacy prepared-start support and cancellation (no system network changes)");
        await VerifyGuardOwnerAsync();
        if (mihomo is not null) await VerifyPreparedMihomoAsync(mihomo);
    }

    private static async Task VerifyGuardOwnerAsync()
    {
        string directory = Path.Combine(Path.GetTempPath(), "linkway-guard-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string pipe = "Linkway.Guard.Test." + Guid.NewGuid().ToString("N");
        bool released = false;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serving = UpdateGuardServer.RunAsync(directory, "fixture", pipe, _ => new Release(() => released = true));
        try
        {
            // The UI can vanish halfway through a command; this must not release protection.
            using (var abandoned = new System.IO.Pipes.NamedPipeClientStream(".", pipe, System.IO.Pipes.PipeDirection.InOut, HostProtocol.PipeFlags))
                await abandoned.ConnectAsync(1000, deadline.Token);
            await Task.Delay(100, deadline.Token);
            Require(!released && !serving.IsCompleted, "A disconnected GUI must not release the update block.");
            bool locked = false;
            try { using var probe = File.Open(Path.Combine(directory, "update-guard.lock"), FileMode.Open, FileAccess.Read, FileShare.None); }
            catch (IOException) { locked = true; }
            Require(locked, "The guard snapshot must be protected from cleanup while it owns a block.");
            await UpdateGuardClient.SendAsync(pipe, "status", deadline.Token);
            Require(!released, "Status inspection must not release an orphaned block.");
            await UpdateGuardClient.SendAsync(pipe, "release", deadline.Token);
            await serving.WaitAsync(deadline.Token);
            Require(released, "Explicit confirmation must release the update block.");
            Console.WriteLine("PASS independent guard protocol: GUI disconnect preserves the block, snapshot cleanup is excluded, explicit release succeeds (fake guard only)");
        }
        finally
        {
            if (!serving.IsCompleted) await UpdateGuardClient.SendAsync(pipe, "release", CancellationToken.None);
            await serving;
            Directory.Delete(directory, true);
        }
    }

    private static async Task VerifyPreparedMihomoAsync(string executable)
    {
        string runtime = Path.Combine(Path.GetTempPath(), "linkway-prepared-runtime-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runtime);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        try
        {
            string previous = Path.Combine(runtime, "old"), next = Path.Combine(runtime, "new");
            foreach (string folder in new[] { previous, next })
            {
                Directory.CreateDirectory(folder);
                File.Copy(executable, Path.Combine(folder, "mihomo.exe"));
            }
            await using var origin = new HttpEndpoint(System.Net.IPAddress.Loopback, "prepared-runtime-ok");
            var source = new Profile(Guid.NewGuid(), "Prepared fixture", null,
                $"proxies:\n  - {{name: Fixture, type: http, server: 127.0.0.1, port: {origin.Port}}}", [new("Fixture", "Http")], "Fixture");
            var hosted = HostedSource.From(source);
            var routing = RoutingProfile.Create("Prepared fixture") with { Default = new(RouteKind.Reject) };
            var network = new NetworkOptions(RuleSets: "https://rules.invalid/unreachable.txt|domain|text|VPN");
            var config = new HostedConfiguration(hosted, "Fixture", [hosted], routing, network, false, false, false);
            var plan = UnifiedRoutingPlan.Build(1, 2, "", source, "Fixture", [source], routing, false, network);
            string ruleFile = plan.Mihomo.RemoteRuleFiles.Keys.Single();
            Directory.CreateDirectory(Path.Combine(previous, "prepared-routing"));
            await File.WriteAllTextAsync(Path.Combine(previous, "prepared-routing", ruleFile), "+.prepared.test\n", deadline.Token);
            // The remote URL is deliberately unavailable: preflight must reuse the
            // local feed for both starts and neither start may attempt to download it.
            await Mihomo.PrepareReplacementAsync(config, previous, previous, deadline.Token);
            await Mihomo.PrepareReplacementAsync(config, next, previous, deadline.Token);
            foreach (string folder in new[] { next, previous })
            {
                Require(Directory.EnumerateFiles(Path.Combine(folder, "prepared-routing"), "route-nodes-*.txt").Any(), "Replacement source files were not prepared.");
                await using var core = await Mihomo.StartHostedAsync(source, "Fixture", [source], routing, false, network,
                    folder, deadline.Token, config.LocalProxy, preparedRouting: true);
                using var client = new System.Net.Http.HttpClient(new System.Net.Http.HttpClientHandler { Proxy = core.LocalProxy.Proxy(core.Port) });
                Require(await client.GetStringAsync("http://prepared.test/", deadline.Token) == "prepared-runtime-ok", "Prepared runtime did not forward traffic using the local rule feed.");
                bool rejected = false;
                try { using var response = await client.GetAsync("http://not-in-feed.invalid/", deadline.Token); rejected = !response.IsSuccessStatusCode; }
                catch (System.Net.Http.HttpRequestException) { rejected = true; }
                Require(rejected, "Prepared feed was ignored and unmatched traffic escaped its reject rule.");
            }
            File.Delete(Path.Combine(next, "prepared-routing", ruleFile));
            bool missingRejected = false;
            try
            {
                await using var unexpected = await Mihomo.StartHostedAsync(source, "Fixture", [source], routing, false, network,
                    next, deadline.Token, config.LocalProxy, preparedRouting: true);
            }
            catch (FileNotFoundException) { missingRejected = true; }
            Require(missingRejected, "A missing prepared asset must fail locally rather than download under the update block.");
            Console.WriteLine("PASS real Mihomo forward and rollback startups: unavailable remote rule feed, local prepared rules enforced, missing file fails locally, authenticated loopback only; no TUN/system proxy changes");
        }
        finally
        {
            // Windows may briefly retain the just-exited executable for scanning.
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Delete(runtime, true); break; }
                catch (Exception error) when (attempt < 30 && error is IOException or UnauthorizedAccessException)
                { await Task.Delay(100); }
            }
        }
    }

    private sealed class Operations(HostedConfiguration expected) : IRuntimeReplacementOperations
    {
        public readonly List<string> Events = [];
        public readonly List<HostedConfiguration> Started = [];
        public RuntimeStamp Prepared = new("new", "new-runtime", "new-ui");
        public bool FailNew, FailOld, FailPreparation, WrongFingerprint, MissingGuardConfirmation, ManualDisconnect, FailArm, OfflineNew, OfflineOld;
        public CancellationTokenSource? CancelFirstStop;
        public int Bridges;
        private bool primaryGuard = expected.Guard, connected = true;

        public Task<RuntimeStamp> PrepareAsync(RuntimeStamp previous, HostedConfiguration configuration, CancellationToken token)
        {
            Events.Add("prepare"); token.ThrowIfCancellationRequested();
            if (FailPreparation) throw new IOException("Fixture preparation failure");
            return Task.FromResult(Prepared);
        }
        public Task StopAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Events.Add("stop");
            Require(Bridges > 0, "Protection gap during stop");
            primaryGuard = false;
            connected = false;
            CancelFirstStop?.Cancel(); CancelFirstStop = null;
            return Task.CompletedTask;
        }
        public Task<HostedAttachment> StartAsync(RuntimeStamp runtime, HostedConfiguration config, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Started.Add(config); Events.Add("start:" + runtime.Directory);
            Require(config == expected, "Session parameters changed during the handoff");
            if (runtime.Fingerprint == "new" ? FailNew : FailOld) throw new IOException("Fixture start failure");
            primaryGuard = config.Guard && !(runtime.Fingerprint == "new" && MissingGuardConfirmation);
            connected = true;
            var reported = runtime.Fingerprint == "new" && WrongFingerprint ? runtime with { Fingerprint = "wrong" } : runtime;
            return Task.FromResult(new HostedAttachment(new(true, primaryGuard), new(config.Source, config.Node, config.Tun,
                23451, DateTimeOffset.UtcNow, "fixture", Core: config.Core, LocalProxy: config.LocalProxy, Runtime: reported)));
        }
        public Task<IAsyncDisposable> ArmGuardAsync(string executable, CancellationToken token)
        {
            if (FailArm) throw new IOException("Fixture guard unavailable");
            Events.Add("arm:" + Path.GetDirectoryName(executable)); Bridges++;
            return Task.FromResult<IAsyncDisposable>(new Release(() =>
            {
                Require(ManualDisconnect || Bridges > 1 || connected && (!expected.Guard || primaryGuard), "Protection gap before confirmation");
                Bridges--; Events.Add("release");
            }));
        }
        public Task VerifyConnectivityAsync(HostedAttachment attachment, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Require(Bridges > 0, "Connectivity was checked after releasing protection");
            string fingerprint = attachment.Connection!.Runtime!.Fingerprint;
            Events.Add("health:" + fingerprint);
            if (fingerprint == "new" ? OfflineNew : OfflineOld) throw new IOException("Fixture: core cannot reach the internet");
            return Task.CompletedTask;
        }
    }

    private sealed class Release(Action release) : IDisposable, IAsyncDisposable
    {
        private bool disposed;
        public void Dispose() { if (!disposed) { release(); disposed = true; } }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
    private static void Require(bool result, string message) { if (!result) throw new InvalidOperationException(message); }
}
