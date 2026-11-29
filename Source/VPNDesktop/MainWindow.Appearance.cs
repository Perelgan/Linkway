using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace VPNDesktop;

public partial class MainWindow
{
    private AppearanceOptions activeAppearance = new() { Mode = AppearanceMode.Dark };

    private void InitializeAppearance()
    {
        ApplyAppearance(AppearanceOptions.FromSettings(clientSettings));
        SourceInitialized += (_, _) => ApplyAppearance(activeAppearance);
        SystemEvents.UserPreferenceChanged += SystemThemeChanged;
        Closed += (_, _) => SystemEvents.UserPreferenceChanged -= SystemThemeChanged;
    }

    private void SystemThemeChanged(object sender, UserPreferenceChangedEventArgs args)
    {
        if (Dispatcher.HasShutdownStarted)
            return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!closing && activeAppearance.Mode == AppearanceMode.System)
                ApplyAppearance(activeAppearance);
        }));
    }

    private static bool SystemUsesLightTheme()
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "AppsUseLightTheme", 0) is int value && value != 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    internal void ApplyAppearance(AppearanceOptions options)
    {
        activeAppearance = options.Normalize();
        ApplyTheme(AppearanceOptions.IsLight(activeAppearance.Mode, SystemUsesLightTheme()));
        ApplyMenuLayout(activeAppearance);
        ThemeSummary.Text = activeAppearance.Mode switch
        {
            AppearanceMode.System => "Тема Windows · автоматическое переключение",
            AppearanceMode.Light => "Светлая тема",
            _ => "Тёмная тема"
        };
        if (activeAppearance.Accent is { } accent)
            ThemeSummary.Text += $" · {accent}";
    }

    internal ThemeEditorWindow CreateThemeEditor() => new(Resources, activeAppearance, ApplyAppearance);

    private void OpenThemeEditor(object sender, RoutedEventArgs e)
    {
        var previous = activeAppearance;
        var editor = CreateThemeEditor();
        editor.Owner = this;
        editor.Icon = Icon;
        bool saved = false;
        try
        {
            if (editor.ShowDialog() == true)
            {
                var updated = clientSettings with
                {
                    Appearance = editor.Draft.Normalize(),
                    LightTheme = AppearanceOptions.IsLight(editor.Draft.Mode, SystemUsesLightTheme())
                };
                updated.Save();
                clientSettings = updated;
                saved = true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Message.Text = "Не удалось сохранить тему. Восстановлено предыдущее оформление.";
        }
        finally
        {
            if (!saved)
                ApplyAppearance(previous);
        }
    }

    private bool changingServerDisplay;
    private ServerStatusDisplay CurrentServerDisplay => Enum.IsDefined(clientSettings.ServerDisplay)
        ? clientSettings.ServerDisplay : ServerStatusDisplay.Ping;

    internal void ApplyServerDisplay()
    {
        changingServerDisplay = true;
        try { ServerDisplayBox.SelectedIndex = (int)CurrentServerDisplay; }
        finally { changingServerDisplay = false; }
        foreach (var server in NodesList.Items.OfType<ServerChoice>())
            server.Display = CurrentServerDisplay;
    }

    private void ServerDisplayChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!settingsInitialized || changingServerDisplay || ServerDisplayBox.SelectedIndex < 0) return;
        var display = (ServerStatusDisplay)ServerDisplayBox.SelectedIndex;
        if (display == CurrentServerDisplay) return;
        try
        {
            var updated = clientSettings with { ServerDisplay = display };
            updated.Save();
            clientSettings = updated;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Message.Text = "Не удалось сохранить отображение серверов.";
        }
        ApplyServerDisplay();
    }

    private void ApplyMenuLayout(AppearanceOptions options)
    {
        bool horizontal = options.Menu is MenuPosition.Top or MenuPosition.Bottom;
        bool icons = options.IconsOnly;
        DockPanel.SetDock(SidebarShell, options.Menu switch
        {
            MenuPosition.Right => Dock.Right, MenuPosition.Top => Dock.Top,
            MenuPosition.Bottom => Dock.Bottom, _ => Dock.Left
        });
        SidebarShell.Width = horizontal ? double.NaN : icons ? 76 : 204;
        SidebarShell.BorderThickness = options.Menu switch
        {
            MenuPosition.Right => new Thickness(1, 0, 0, 0), MenuPosition.Top => new Thickness(0, 0, 0, 1),
            MenuPosition.Bottom => new Thickness(0, 1, 0, 0), _ => new Thickness(0, 0, 1, 0)
        };
        SidebarLayout.Margin = horizontal ? new Thickness(16, 10, 16, 8) : new Thickness(icons ? 12 : 16, 24, icons ? 12 : 16, 16);
        SidebarLayout.RowDefinitions[1].Height = horizontal ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        SidebarLayout.RowDefinitions[2].Height = GridLength.Auto;
        if (SidebarLayout.ColumnDefinitions.Count == 0)
        {
            SidebarLayout.ColumnDefinitions.Add(new ColumnDefinition());
            SidebarLayout.ColumnDefinitions.Add(new ColumnDefinition());
        }
        SidebarLayout.ColumnDefinitions[0].Width = horizontal ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        SidebarLayout.ColumnDefinitions[1].Width = horizontal ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetRow(SidebarStatus, horizontal ? 0 : 2);
        Grid.SetColumn(SidebarStatus, horizontal ? 1 : 0);
        Grid.SetColumnSpan(NavigationHost, horizontal ? 2 : 1);
        SidebarStatus.HorizontalAlignment = horizontal ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        SidebarStatus.Padding = horizontal ? new Thickness(10, 4, 10, 4) : icons ? new Thickness(0, 10, 0, 10) : new Thickness(12, 10, 12, 10);
        BrandPanel.Margin = horizontal ? new Thickness(0, 0, 0, 8) : new Thickness(icons ? 4 : 5, 2, 0, 30);
        BrandName.Visibility = icons ? Visibility.Collapsed : Visibility.Visible;
        BrandPanel.Visibility = horizontal && icons ? Visibility.Collapsed : Visibility.Visible;
        SidebarStatus.Visibility = horizontal && icons ? Visibility.Collapsed : Visibility.Visible;
        if (SidebarStatus.Child is StackPanel status)
        {
            status.Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical;
            if (status.Children[0] is StackPanel statusLabel)
            {
                statusLabel.HorizontalAlignment = icons ? HorizontalAlignment.Center : HorizontalAlignment.Left;
                statusLabel.Margin = horizontal || icons ? new Thickness() : new Thickness(0, 0, 0, 6);
            }
        }
        SidebarSpeed.Margin = horizontal ? new Thickness(14, 0, 0, 0) : new Thickness(15, 0, 0, 0);
        ConnectionLabel.Visibility = SidebarSpeed.Visibility = icons ? Visibility.Collapsed : Visibility.Visible;
        StatusDot.Margin = icons ? new Thickness() : new Thickness(0, 0, 8, 0);
        int navigationCount = NavigationItems.Children.Count;
        NavigationItems.Rows = horizontal ? 1 : navigationCount;
        NavigationItems.Columns = horizontal ? navigationCount : 1;
        foreach (var button in NavigationItems.Children.OfType<RadioButton>())
        {
            button.Height = horizontal && !icons ? 62 : 47;
            button.Margin = horizontal ? new Thickness(2, 0, 2, 0) : new Thickness(0, 0, 0, 6);
            button.ToolTip = System.Windows.Automation.AutomationProperties.GetName(button);
            if (button.Content is not StackPanel content)
                continue;
            content.Orientation = horizontal && !icons ? Orientation.Vertical : Orientation.Horizontal;
            content.HorizontalAlignment = horizontal || icons ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            foreach (var label in content.Children.OfType<TextBlock>())
            {
                label.Visibility = icons ? Visibility.Collapsed : Visibility.Visible;
                label.FontSize = horizontal ? 12 : 14;
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.MaxWidth = horizontal ? 110 : double.PositiveInfinity;
            }
            foreach (var path in content.Children.OfType<System.Windows.Shapes.Path>())
                path.Margin = icons ? new Thickness() : horizontal ? new Thickness(0, 0, 0, 5) : new Thickness(0, 0, 11, 0);
        }
    }
}
