using System.IO;
using System.Security.Principal;
using System.Windows;
using Microsoft.Win32;

namespace Linkway;

public partial class App : Application
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Linkway";
    private static readonly Lazy<bool> MachineInstallation = new(() =>
    {
        using var entry = OpenInstallationEntry(Registry.LocalMachine);
        return entry is not null;
    });
    private Mutex? instance;
    private ExistingInstanceActivation? activation;
    private bool activationRequested;
    internal static bool IsMachineInstallation => MachineInstallation.Value;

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
            if (!windowsStartup && !ExistingInstanceActivation.TryActivate(identity.User!.Value))
                MessageBox.Show("Не удалось открыть окно работающего Linkway. Попробуйте открыть его из области уведомлений Windows.", "Linkway");
            Shutdown();
            return;
        }

        activation = new ExistingInstanceActivation(identity.User!.Value, () =>
        {
            activationRequested = true;
            if (MainWindow is MainWindow existing)
                existing.ShowFromTray();
        });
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
        if (activationRequested)
            window.ShowFromTray();

        void HideStartupWindow(object sender, RoutedEventArgs args)
        {
            window.Loaded -= HideStartupWindow;
            if (!activationRequested)
                window.Hide();
            window.Opacity = 1;
            window.ShowActivated = true;
            window.ShowInTaskbar = true;
        }
    }

    private static RegistryKey? OpenInstallationEntry(RegistryKey root, bool writable = false)
    {
        try
        {
            var entry = root.OpenSubKey(UninstallKey, writable);
            string installation = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..")));
            if (entry?.GetValue("InstallLocation") is string location &&
                string.Equals(Path.TrimEndingDirectorySeparator(location), installation, StringComparison.OrdinalIgnoreCase))
                return entry;
            entry?.Dispose();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return null;
    }

    private static void UpdateInstalledVersion()
    {
        bool machine = IsMachineInstallation;
        if (machine && !HostProtocol.Elevated)
            return;
        try
        {
            using var entry = OpenInstallationEntry(machine ? Registry.LocalMachine : Registry.CurrentUser, writable: true);
            string version = GitHubUpdates.InstalledRelease.ToString();
            if (entry is not null && !Equals(entry.GetValue("DisplayVersion"), version))
                entry.SetValue("DisplayVersion", version);
            entry?.SetValue("DisplayIcon", Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Linkway.exe")));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        activation?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}

