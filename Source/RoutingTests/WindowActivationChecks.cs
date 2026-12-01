using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using VPNDesktop;

internal static class WindowActivationChecks
{
    internal static async Task RunAsync()
    {
        string user = "activation-test-" + Guid.NewGuid().ToString("N");
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        MainWindow? window = null;
        ExistingInstanceActivation? activation = null;
        int requests = 0;
        var thread = new Thread(() =>
        {
            try
            {
                window = new MainWindow(preview: true);
                activation = new ExistingInstanceActivation(user, () => { requests++; window.ShowFromTray(); });
                window.Show();
                ready.SetResult(window.Dispatcher);
                Dispatcher.Run();
            }
            catch (Exception error) { ready.TrySetException(error); }
            finally
            {
                activation?.Dispose();
                window?.Close();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            IntPtr original = await dispatcher.InvokeAsync(() => new WindowInteropHelper(window!).Handle);
            await dispatcher.InvokeAsync(() => window!.Hide());
            await SendFromChildAsync(user);
            await VerifyAsync(1, "hidden tray window");

            await dispatcher.InvokeAsync(() =>
            {
                window!.WindowState = WindowState.Minimized;
                window.Hide();
            });
            await SendFromChildAsync(user);
            await VerifyAsync(2, "minimized tray window");

            await dispatcher.InvokeAsync(() =>
            {
                window!.ShowActivated = false;
                window.ShowInTaskbar = false;
                window.Opacity = 0;
                window.Hide();
            });
            await SendFromChildAsync(user);
            await VerifyAsync(3, "background startup window");

            await SendFromChildAsync(user);
            await VerifyAsync(4, "already visible window");

            // Repeat launch may start before the first process has made its endpoint.
            await dispatcher.InvokeAsync(() => activation!.Dispose());
            Task pending = SendFromChildAsync(user);
            await Task.Delay(200);
            await dispatcher.InvokeAsync(() => activation = new ExistingInstanceActivation(user,
                () => { requests++; window!.ShowFromTray(); }));
            await pending;
            await VerifyAsync(5, "endpoint creation race");
            Console.WriteLine("PASS: separate-process activation restores hidden, minimized and startup windows, reuses the visible window and handles endpoint creation races.");

            async Task VerifyAsync(int expected, string scenario)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    if (requests != expected || window is not { IsVisible: true, ShowInTaskbar: true,
                        ShowActivated: true, Opacity: 1, WindowState: WindowState.Normal } ||
                        new WindowInteropHelper(window).Handle != original)
                        throw new InvalidOperationException("Activation failed for " + scenario);
                });
            }
        }
        finally
        {
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            if (!thread.Join(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Activation fixture did not shut down.");
        }
    }

    private static async Task SendFromChildAsync(string user)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--activate-existing");
        start.ArgumentList.Add(user);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start activation client.");
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
        catch { child.Kill(entireProcessTree: true); throw; }
        if (child.ExitCode != 0)
            throw new InvalidOperationException("The second process could not activate the existing window.");
    }
}
