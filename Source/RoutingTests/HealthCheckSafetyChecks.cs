using System.Reflection;
using System.Windows.Controls;
using Linkway;

internal static class HealthCheckSafetyChecks
{
    internal static Task RunAsync()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var window = new MainWindow(preview: true);
                const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                void Set(string name, object? value) => typeof(MainWindow).GetField(name, hidden)!.SetValue(window, value);
                object? Get(string name) => typeof(MainWindow).GetField(name, hidden)!.GetValue(window);
                void Apply(int? delay, bool missing) => typeof(MainWindow).GetMethod("ApplyConnectionHealth", hidden)!
                    .Invoke(window, [delay, missing]);
                var profile = new Profile(Guid.NewGuid(), "Fixture", null, "", [new Node("Fixture", "Http")], "Fixture");
                var server = new ServerChoice(profile, profile.Nodes[0]);
                var core = new VpnSessionClient(new(HostedSource.From(profile), "Fixture", true, 1, DateTimeOffset.UtcNow, "fixture"));
                Set("session", core);
                Set("activeServer", server);
                Set("killSwitch", true);
                Set("clientSettings", new ClientSettings { AutoRecover = true });
                bool CanStart(Action adapters, Func<bool> proxy) =>
                    (bool)typeof(MainWindow).GetMethod("CanStartAutomatically", hidden)!.Invoke(window, [adapters, proxy])!;
                foreach (bool tunnel in new[] { true, false })
                {
                    Set("retryAt", DateTimeOffset.UtcNow);
                    Set("startupRetryUntil", DateTimeOffset.UtcNow.AddMinutes(2));
                    Set("recoveryServer", server);
                    if (CanStart(() => { if (tunnel) throw new System.IO.IOException("Foreign VPN"); }, () => !tunnel)
                        || Get("retryAt") is not null || Get("startupRetryUntil") is not null || Get("recoveryServer") is not null)
                        throw new Exception("Conflicting VPN or proxy left automatic connection queued.");
                }
                if (!CanStart(() => { }, () => false)) throw new Exception("Unoccupied network blocked.");
                Console.WriteLine("PASS Foreign VPN and proxy cancel automatic starts and retries.");
                foreach (bool missing in new[] { false, true })
                {
                    for (int i = 0; i < 10; i++) Apply(null, missing);
                    if (!ReferenceEquals(Get("session"), core) || !ReferenceEquals(Get("activeServer"), server)
                        || Get("retryAt") is not null || Get("recoveryServer") is not null || !(bool)Get("killSwitch")!)
                        throw new Exception("Failed health probes changed the live session, guard or reconnect schedule.");
                    if (!((TextBlock)window.FindName("Message")).Text.Contains("сеанс сохранён"))
                        throw new Exception("Probe failure did not report the retained session.");
                }
                Apply(42, false);
                if ((int)Get("failedHealthChecks")! != 0 || !ReferenceEquals(Get("session"), core))
                    throw new Exception("Successful probe failed to clear the warning without reconnecting.");
                Console.WriteLine("PASS Repeated probe timeouts and missing TUN routes preserve live session and guard without scheduling reconnect; successful probe clears failure state.");
                done.SetResult();
            }
            catch (Exception error) { done.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return done.Task;
    }
}
