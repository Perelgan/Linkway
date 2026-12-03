using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VPNDesktop;

internal static class RoutingMonitorUiChecks
{
    internal static Task RunAsync(string? screenshots)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { Verify(screenshots); completion.SetResult(); }
            catch (Exception error) { completion.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return completion.Task;
    }

    private static void Verify(string? screenshots)
    {
        var window = new MainWindow(preview: true);
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        void Set(string name, object? value) => typeof(MainWindow).GetField(name, hidden)!.SetValue(window, value);
        object? Call(string name, params object?[] values) => typeof(MainWindow).GetMethod(name, hidden)!.Invoke(window, values);
        long Revision() => (long)typeof(MainWindow).GetField("routingConnectionsRevision", hidden)!.GetValue(window)!;
        var list = (ListBox)window.FindName("RoutingConnectionList");
        var pause = (Button)window.FindName("RoutingPauseConnections");
        var rule = (Button)window.FindName("RoutingRuleFromConnection");
        var status = (TextBlock)window.FindName("RoutingMonitorStatus");
        // Navigation happens before attaching a fake client. This fixture never
        // contacts the user's session host or starts a polling timer.
        ((RadioButton)window.FindName("RoutingNav")).IsChecked = true;
        ((RadioButton)window.FindName("RoutingConnectionsTab")).IsChecked = true;
        var profile = new Profile(Guid.NewGuid(), "Fixture", null, "", [new Node("Fixture", "Http")], "Fixture");
        var core = new VpnSessionClient(new(HostedSource.From(profile), "Fixture", true, 1, DateTimeOffset.UtcNow, "fixture"));
        Set("session", core);
        Set("routingReadable", true);
        var row = new ActiveConnection("first", "api.example.test", "192.0.2.1", "443", "chrome.exe", "C:\\chrome.exe",
            "tcp", "RuleSet VPNDesktop-Rules-18", "⛔ Недоступные сайты → 🇩🇪 Германия 1", DateTimeOffset.UtcNow, 4096, 2048, "🇩🇪 Германия 1");
        ActiveConnection[] first = [row, row with { Id = "second", Host = "remote.example.test", Route = "Google → DE Германия 3" }];
        long beforePause = Revision();
        Require((bool)Call("ApplyRoutingConnectionSnapshot", core, beforePause, first)!, "initial live snapshot is shown");
        list.SelectedIndex = 0;
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require((string)pause.Content == "Продолжить" && status.Text.Contains("приостановлено"), "pause is visible and resumable");
        Require(ReferenceEquals(list.ItemsSource, first) && ReferenceEquals(list.SelectedItem, row) && rule.IsEnabled,
            "pause retains the exact rows and selected connection for rule creation");
        ActiveConnection[] next = [row with { Download = 9999 }, row with { Id = "new", Host = "new.example.test" }];
        Require(!(bool)Call("ApplyRoutingConnectionSnapshot", core, beforePause, next)! && ReferenceEquals(list.ItemsSource, first),
            "an already outstanding result cannot overwrite the paused snapshot");
        Set("busy", true); // Prevent actual I/O when the resume handler requests a new poll.
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Set("busy", false);
        Require((string)pause.Content == "Пауза", "resume returns the control to live mode");
        Require(!(bool)Call("ApplyRoutingConnectionSnapshot", core, beforePause, next)!, "a pre-pause response stays stale after resume");
        Require((bool)Call("ApplyRoutingConnectionSnapshot", core, Revision(), next)! && list.SelectedItem is ActiveConnection { Id: "first", Download: 9999 },
            "fresh results resume and preserve the selected connection by ID");
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Set("session", null);
        Call("UpdateRoutingControls", true);
        Require(ReferenceEquals(list.ItemsSource, next) && rule.IsEnabled && pause.IsEnabled && status.Text.Contains("отключён"),
            "disconnect does not erase a paused snapshot or prevent creating a rule from it");
        Set("session", core);
        Call("UpdateRoutingControls", true);
        Require(ReferenceEquals(list.ItemsSource, next) && !status.Text.Contains("отключён"),
            "reconnecting updates status without replacing the paused snapshot");
        Console.WriteLine("PASS routing pause retains rows/selection, rejects in-flight and pre-pause results after resume, accepts fresh data and preserves disconnected snapshots");

        var flags = new FlaggedTextBlock
        {
            Label = "chrome.exe  ·  TCP  ·  RuleSet  ·  ⛔ Недоступные сайты → 🇩🇪 Германия 1 → DE Германия 3  ·  ↓ 123 Б",
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Require(flags.Inlines.OfType<InlineUIContainer>().Count() == 2, "both emoji and ISO country codes inside the chain use flag images");
        Require(flags.Inlines.OfType<InlineUIContainer>().All(item => item.Child is Image { Source: BitmapSource { IsFrozen: true } }),
            "country flags use frozen embedded bitmap assets");
        string plain = string.Concat(flags.Inlines.OfType<Run>().Select(run => run.Text));
        Require(plain.Contains("chrome.exe") && plain.Contains("Германия 1") && plain.Contains("Германия 3") &&
            !plain.Contains("🇩🇪") && !plain.Contains("DE Германия"), "metadata and route names are retained without fallback flag letters");
        flags.Label = "ZZ Unknown → DE.example.test";
        Require(!flags.Inlines.OfType<InlineUIContainer>().Any(), "unknown codes and domain prefixes remain ordinary text");
        Console.WriteLine("PASS inline German flags in nested routes, metadata preservation and safe text fallback");

        if (screenshots is not null)
        {
            Directory.CreateDirectory(screenshots);
            foreach (bool light in new[] { false, true })
            {
                window.ApplyTheme(light);
                Set("session", core);
                Call("UpdateRoutingControls", true);
                var layout = (FrameworkElement)window.Content;
                layout.Measure(new Size(1280, 900));
                layout.Arrange(new Rect(0, 0, 1280, 900));
                layout.UpdateLayout();
                var bitmap = new RenderTargetBitmap(1280, 900, 96, 96, PixelFormats.Pbgra32);
                var background = new DrawingVisual();
                using (var drawing = background.RenderOpen())
                    drawing.DrawRectangle((Brush)window.FindResource("Surface"), null, new Rect(0, 0, 1280, 900));
                bitmap.Render(background);
                bitmap.Render(layout);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(screenshots, light ? "paused-light.png" : "paused-dark.png"));
                encoder.Save(output);
            }
            Console.WriteLine("Saved routing monitor previews: " + Path.GetFullPath(screenshots));
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
