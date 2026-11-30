using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VPNDesktop;

internal static class ServerIndicatorUiChecks
{
    internal static void Run(MainWindow window)
    {
        var settingsField = typeof(MainWindow).GetField("clientSettings", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var originalSettings = (ClientSettings)settingsField.GetValue(window)!;
        var list = (ListBox)window.FindName("NodesList");
        var originalItems = list.ItemsSource;
        var originalSelection = list.SelectedItem;
        var source = new Profile(Guid.NewGuid(), "Индикаторы", null, "", [new Node("Тест", "Vless")], "Тест");
        var server = new ServerChoice(source, source.Nodes[0]);
        var row = (Grid)list.ItemTemplate.LoadContent();
        row.Resources.MergedDictionaries.Add(window.Resources);
        row.DataContext = server;
        var badge = row.Children.OfType<Border>().Single(border => border.Child is Grid);
        var body = (Grid)badge.Child;
        var label = body.Children.OfType<TextBlock>().Single();
        var quality = body.Children.OfType<ServerQualityIndicator>().Single();
        var choices = (ComboBox)window.FindName("ServerDisplayBox");
        string fixture = System.IO.Path.Combine(AppContext.BaseDirectory, $"server-display-{Guid.NewGuid():N}.json");
        try
        {
            Require(choices.Items.Count == 4, "All four server display choices must be available.");
            list.ItemsSource = new[] { server };
            System.IO.File.WriteAllText(fixture, "{}");
            Require(ClientSettings.Load(fixture).ServerDisplay == ServerStatusDisplay.Ping, "Old settings must default to ping.");
            foreach (bool light in new[] { false, true })
            {
                window.ApplyTheme(light);
                foreach (var display in Enum.GetValues<ServerStatusDisplay>())
                {
                    var saved = originalSettings with { DeveloperMode = false, ServerDisplay = display };
                    saved.Save(fixture);
                    settingsField.SetValue(window, ClientSettings.Load(fixture));
                    window.ApplyServerDisplay();
                    Require(server.Display == display && choices.SelectedIndex == (int)display,
                        "Saved indicator choice must apply to server rows without developer mode.");
                    foreach (var (delay, level) in new[] { (47, 4), (100, 4), (101, 3), (180, 3), (200, 3), (201, 2), (270, 2), (350, 2), (351, 1), (650, 1) })
                    {
                        server.SetCheckState(ServerCheckState.Available, delay);
                        Render();
                        bool graphical = display is ServerStatusDisplay.Dots or ServerStatusDisplay.Signal;
                        Require((label.Visibility == Visibility.Visible) == !graphical && (quality.Visibility == Visibility.Visible) == graphical,
                            "A server badge must show exactly one indicator.");
                        Require(quality.Level == level && quality.UseBars == (display == ServerStatusDisplay.Signal),
                            "Quality shapes must reflect updated measured delays.");
                        string colorKey = level == 4 ? "SignalGood" : level == 1 ? "SignalBad" : "SignalMedium";
                        Require(quality.Foreground is SolidColorBrush brush && brush.Color == ((SolidColorBrush)window.FindResource(colorKey)).Color,
                            "Indicator colors must follow ping thresholds in both themes, including exact boundaries.");
                        if (graphical)
                            Require(quality.ActualWidth == (display == ServerStatusDisplay.Signal ? 20 : 32),
                                "Phone signal bars must use a compact cellular icon layout.");
                        Require((string)badge.ToolTip == server.StatusDescription && server.StatusDescription.Contains($"{delay} мс"),
                            "Every display mode must retain the exact measured delay in its tooltip.");
                        Require(label.Text == (display == ServerStatusDisplay.Availability ? "Доступен" : $"{delay} мс"),
                            "Ping and availability labels must update after a new measurement.");
                    }
                    foreach (var state in Enum.GetValues<ServerCheckState>().Where(state => state != ServerCheckState.Available))
                    {
                        server.SetCheckState(state);
                        Render();
                        Require(label.Visibility == Visibility.Visible && quality.Visibility == Visibility.Collapsed && !string.IsNullOrWhiteSpace(label.Text) && quality.Level == 0,
                            "Unknown, testing and failed results must not look like measured connection quality.");
                    }
                    settingsField.SetValue(window, saved with { DeveloperMode = true });
                    window.ApplyServerDisplay();
                    Require(server.Display == display, "Developer mode must preserve the user's server display choice.");
                }
            }
            settingsField.SetValue(window, originalSettings with { ServerDisplay = (ServerStatusDisplay)999 });
            window.ApplyServerDisplay();
            Require(choices.SelectedIndex == 0 && server.Display == ServerStatusDisplay.Ping, "Unknown display values must fall back to ping.");
            Console.WriteLine("PASS server indicators: ping default, availability, dots, bars, live updates, unavailable states and saved preferences, phone bars and ping colors in both themes");
        }
        finally
        {
            settingsField.SetValue(window, originalSettings);
            list.ItemsSource = originalItems;
            list.SelectedItem = originalSelection;
            window.ApplyServerDisplay();
            System.IO.File.Delete(fixture);
        }

        void Render()
        {
            row.Measure(new Size(600, double.PositiveInfinity));
            row.Arrange(new Rect(0, 0, 600, row.DesiredSize.Height));
            row.UpdateLayout();
            var image = new RenderTargetBitmap(600, 80, 96, 96, PixelFormats.Pbgra32);
            image.Render(row);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
