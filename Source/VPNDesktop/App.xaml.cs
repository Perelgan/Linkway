using System.IO;
using System.Security.Principal;
using System.Windows;
using Microsoft.Win32;

namespace VPNDesktop;

public partial class App : Application
{
    private Mutex? instance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool windowsStartup = e.Args is [WindowsVpnStartup.LaunchArgument];
        using var identity = WindowsIdentity.GetCurrent();
        bool first;
        try { instance = new Mutex(true, $@"Local\VPNDesktop-{identity.User!.Value}", out first); }
        catch (UnauthorizedAccessException) { first = false; }
        if (!first)
        {
            if (!windowsStartup)
                MessageBox.Show("Linkway уже запущен. Откройте его из области уведомлений Windows.", "Linkway");
            Shutdown();
            return;
        }

        UpdateInstalledVersion();
        var window = new MainWindow(preview: false, windowsStartup: windowsStartup);
        MainWindow = window;
        if (windowsStartup)
        {
            window.ShowActivated = false;
            window.ShowInTaskbar = false;
            window.Opacity = 0;
            window.Loaded += HideStartupWindow;
        }
        window.Show();

        void HideStartupWindow(object sender, RoutedEventArgs args)
        {
            window.Loaded -= HideStartupWindow;
            window.Hide();
            window.Opacity = 1;
            window.ShowActivated = true;
            window.ShowInTaskbar = true;
        }
    }

    private static void UpdateInstalledVersion()
    {
        try
        {
            using var entry = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Linkway", writable: true);
            string installation = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")));
            if (entry?.GetValue("InstallLocation") is string location &&
                string.Equals(Path.TrimEndingDirectorySeparator(location), installation, StringComparison.OrdinalIgnoreCase))
            {
                string version = GitHubUpdates.InstalledRelease.ToString();
                if (!Equals(entry.GetValue("DisplayVersion"), version))
                    entry.SetValue("DisplayVersion", version);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }
}

