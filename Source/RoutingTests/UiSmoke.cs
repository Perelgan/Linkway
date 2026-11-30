using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Path = System.Windows.Shapes.Path;
using VPNDesktop;

internal static class UiSmoke
{
    public static Task RunAsync(string? screenshotDirectory = null)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var window = new MainWindow(preview: true);
                var layout = (FrameworkElement)window.Content;
                var dark = ((SolidColorBrush)window.FindResource("Surface")).Color;
                Render(layout);
                VerifyServerRow(window);
                VerifyRoutingDialogTheme(window);
                VerifyCloseActionTheme(window);
                window.ApplyTheme(light: true);
                var light = ((SolidColorBrush)window.FindResource("Surface")).Color;
                if (dark == light || dark.R >= light.R)
                    throw new InvalidOperationException("Theme resources did not switch.");
                VerifyRoutingDialogTheme(window);
                VerifyCloseActionTheme(window);
                foreach (var (nav, page) in new[]
                {
                    ("ConnectionNav", "ConnectionPage"), ("ProfilesNav", "ProfilesPage"), ("CabinetNav", "CabinetPage"),
                    ("RoutingNav", "RoutingPage"), ("SupportNav", "SupportPage"), ("DiagnosticsNav", "DiagnosticsPage"), ("SettingsNav", "SettingsPage")
                })
                {
                    ((RadioButton)window.FindName(nav)).IsChecked = true;
                    if (((FrameworkElement)window.FindName(page)).Visibility != Visibility.Visible)
                        throw new InvalidOperationException($"Navigation did not show {page}.");
                    Render(layout);
                }
                if (window.FindName("CheckUpdatesButton") is not Button { Content: "Проверить обновления" })
                    throw new InvalidOperationException("The update check button is missing.");
                if (window.FindName("ConnectionCore") is not ComboBox { SelectedIndex: 0 } cores ||
                    cores.Items[0] is not ComboBoxItem { Content: "Mihomo" } ||
                    cores.Items[1] is not ComboBoxItem { Content: "sing-box" })
                    throw new InvalidOperationException("A fresh installation must offer both cores and default to Mihomo.");
                VerifySubscriptionRulesSwitch(window);
                VerifySubscriptionGroupScrolling(window);
                VerifyTrafficRow(window);
                if (window.FindName("ProbeRouteInput") is not TextBox ||
                    window.FindName("ProbeRouteButton") is not Button ||
                    window.FindName("ProbeRouteOutput") is not TextBlock ||
                    window.FindName("StartupVpnToggle") is not CheckBox)
                    throw new InvalidOperationException("Route diagnostics or sign-in startup controls are missing.");
                if (window.Icon is null ||
                    window.FindName("ConnectionButtonScale") is not ScaleTransform ||
                    window.FindName("SidebarSpeed") is not TextBlock ||
                    window.FindName("DashboardPing") is not TextBlock { Visibility: Visibility.Collapsed } ||
                    window.FindName("AutomaticServerToggle") is not CheckBox { Content: "Автовыбор по задержке" } ||
                    window.FindName("AutomaticServerStatus") is not TextBlock { Visibility: Visibility.Collapsed } ||
                    window.FindName("DeveloperModeToggle") is not CheckBox ||
                    window.FindName("CloseActionBox") is not ComboBox ||
                    window.FindName("AdvancedNetworkSettings") is not Expander { IsExpanded: false, Header: "Для продвинутых" } ||
                    window.FindName("MihomoCorePicker") is not CoreVersionPicker ||
                    window.FindName("SingBoxCorePicker") is not CoreVersionPicker ||
                    window.FindName("XrayCorePicker") is not CoreVersionPicker)
                    throw new InvalidOperationException("Connection and kernel settings controls do not match the default layout.");
                var diagnostics = (RadioButton)window.FindName("DiagnosticsNav");
                if (((StackPanel)diagnostics.Content).Children.OfType<Path>().Single().Stroke is null)
                    throw new InvalidOperationException("The diagnostic navigation icon has no stroke.");
                VerifySettingsLayout(window);
                VerifyPageSections(window);
                VerifyAllPageColumns(window);
                VerifySectionPersistence(window);
                VerifySettingsMotion(window);
                VerifySettingsCardMovement();
                VerifyAppearanceEditor(window);
                ServerIndicatorUiChecks.Run(window);
                VerifyCoreVersionSection(window);
                VerifyDnsEditors(window);
                VerifyPerformanceEditors(window);
                VerifyComboBoxWheel(window);
                VerifyLocalProxyDeveloperControls(window);
                VerifyReconnectWithoutListSelection(window);
                VerifyTransientMessage(window);
                CabinetUiFixture.Verify(window);
                SupportUiFixture.Verify(window);
                if (screenshotDirectory is not null)
                    CapturePages(window, screenshotDirectory);
                Console.WriteLine("PASS WPF pages and routing dialog controls render in both themes");
                window.Close();
                completion.SetResult();
            }
            catch (Exception error) { completion.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static void VerifyTransientMessage(MainWindow window)
    {
        var message = (TransientMessage)window.FindName("Message");
        var originalDelay = message.AutoHideDelay;
        try
        {
            message.AutoHideDelay = TimeSpan.FromMilliseconds(150);
            message.Text = "Адаптер TUN запущен.";
            PumpUi(300);
            if (message.Text.Length != 0 || message.Parent is not Border { Visibility: Visibility.Collapsed })
                throw new InvalidOperationException("Completed notification did not clear and collapse its bottom bar.");

            message.IsBusy = true;
            message.Text = "Выполняется операция…";
            PumpUi(300);
            if (message.Text.Length == 0)
                throw new InvalidOperationException("An operation's progress message disappeared while busy.");
            message.IsBusy = false;
            PumpUi(300);
            if (message.Text.Length != 0)
                throw new InvalidOperationException("Notification did not expire after completing the operation.");

            message.Text = "Первое уведомление";
            PumpUi(70);
            message.Text = "Новое уведомление";
            PumpUi(100);
            if (message.Text != "Новое уведомление")
                throw new InvalidOperationException("The previous notification's timer cleared a newer notification.");
            PumpUi(200);
            if (message.Text.Length != 0)
                throw new InvalidOperationException("The replacement notification did not expire.");
            Console.WriteLine("PASS Notification expiry collapses the bottom bar, preserves busy progress and restarts for newer messages");
        }
        finally { message.Text = ""; message.AutoHideDelay = originalDelay; message.IsBusy = false; }
    }

    private static void VerifySettingsLayout(MainWindow window)
    {
        ((RadioButton)window.FindName("SettingsNav")).IsChecked = true;
        var layout = (FrameworkElement)window.Content;
        var columns = (SettingsColumns)window.FindName("SettingsSections");
        var sections = columns.Children.OfType<Expander>().Where(section => section.Visibility != Visibility.Collapsed).ToArray();
        if (sections.Length != 6 || columns.Children.OfType<Expander>().Count() != 7)
            throw new InvalidOperationException("Settings must show six sections, including performance, and keep the developer section hidden by default.");
        foreach (bool light in new[] { false, true })
        {
            window.ApplyTheme(light);
            foreach (var section in sections)
                section.IsExpanded = true;
            Render(layout);
            var first = sections[0].TranslatePoint(new Point(), columns);
            var second = sections[1].TranslatePoint(new Point(), columns);
            if (second.X <= first.X + sections[0].ActualWidth || Math.Abs(second.Y - first.Y) > 1)
                throw new InvalidOperationException("Settings must occupy two columns at the normal width.");

            var header = (System.Windows.Controls.Primitives.ToggleButton)sections[0].Template.FindName("SectionButton", sections[0]);
            var peer = new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(header);
            ((System.Windows.Automation.Provider.IToggleProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle)).Toggle();
            Render(layout);
            var reveal = (SettingsReveal)sections[0].Template.FindName("SectionReveal", sections[0]);
            if (sections[0].IsExpanded || reveal.ActualHeight != 0 || reveal.IsEnabled)
                throw new InvalidOperationException("A collapsed section must hide its content before columns are rebalanced.");
            VerifyPackedColumns();

            var all = (Button)window.FindName("ToggleSettingsSectionsButton");
            var allPeer = new System.Windows.Automation.Peers.ButtonAutomationPeer(all);
            var invoke = (System.Windows.Automation.Provider.IInvokeProvider)allPeer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke);
            invoke.Invoke();
            PumpUi(20);
            if (sections.Any(section => section.IsExpanded) || !Equals(all.Content, "Развернуть все"))
                throw new InvalidOperationException("Collapse all did not update every settings section.");
            invoke.Invoke();
            PumpUi(20);
            if (sections.Any(section => !section.IsExpanded) || !Equals(all.Content, "Свернуть все"))
                throw new InvalidOperationException("Expand all did not update every settings section.");
            Render(layout);
            VerifyPackedColumns();

            layout.Measure(new Size(790, 765));
            layout.Arrange(new Rect(0, 0, 790, 765));
            layout.UpdateLayout();
            if (Math.Abs(sections[1].TranslatePoint(new Point(), columns).X) > 1 ||
                sections[1].TranslatePoint(new Point(), columns).Y <= sections[0].ActualHeight)
                throw new InvalidOperationException("Narrow settings windows must stack without horizontal clipping.");
        }
        foreach (var section in sections)
            section.IsExpanded = section.Name is "ConnectionSection" or "AppearanceSection";
        Render(layout);
        VerifyPackedColumns();
        double shortCardsHeight = sections.Skip(1).Sum(section => section.ActualHeight + 16) - 16;
        if (shortCardsHeight <= sections[0].ActualHeight && sections.Skip(1).Any(section => section.TranslatePoint(new Point(), columns).X < 1))
            throw new InvalidOperationException("Short settings cards must fill the space beside the tall connection section.");

        void VerifyPackedColumns()
        {
            var cards = sections.Select(section => (Section: section, Position: section.TranslatePoint(new Point(), columns))).ToArray();
            foreach (var column in cards.GroupBy(card => Math.Round(card.Position.X)))
            {
                double expectedTop = 0;
                foreach (var card in column.OrderBy(card => card.Position.Y))
                {
                    if (Math.Abs(card.Position.Y - expectedTop) > 1)
                        throw new InvalidOperationException("Balanced settings cards must not overlap or leave empty rows.");
                    expectedTop = card.Position.Y + card.Section.ActualHeight + 16;
                }
            }
        }
    }

    private static void VerifyPageSections(MainWindow window)
    {
        var layout = (FrameworkElement)window.Content;
        foreach (bool light in new[] { false, true })
        foreach (var (page, count) in new[] { ("Profiles", 2), ("Cabinet", 3), ("Diagnostics", 6) })
        {
            window.ApplyTheme(light);
            ((RadioButton)window.FindName(page + "Nav")).IsChecked = true;
            var columns = (SettingsColumns)window.FindName(page + "Sections");
            var sections = columns.Children.OfType<Expander>().ToArray();
            if (sections.Length != count)
                throw new InvalidOperationException($"{page} lost a collapsible section.");
            Render(layout);
            if (sections[1].TranslatePoint(new Point(), columns).X <= sections[0].ActualWidth)
                throw new InvalidOperationException($"{page} must use two columns at normal width.");
            var button = (Button)window.FindName("Toggle" + page + "SectionsButton");
            var peer = new System.Windows.Automation.Peers.ButtonAutomationPeer(button);
            var invoke = (System.Windows.Automation.Provider.IInvokeProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke);
            invoke.Invoke();
            PumpUi(20);
            Render(layout);
            if (sections.Any(section => section.IsExpanded) || !Equals(button.Content, "Развернуть все"))
                throw new InvalidOperationException($"{page} did not collapse all sections.");
            invoke.Invoke();
            PumpUi(20);
            if (sections.Any(section => !section.IsExpanded))
                throw new InvalidOperationException($"{page} did not expand all sections.");
            layout.Measure(new Size(790, 765));
            layout.Arrange(new Rect(0, 0, 790, 765));
            layout.UpdateLayout();
            if (Math.Abs(sections[1].TranslatePoint(new Point(), columns).X) > 1)
                throw new InvalidOperationException($"{page} must stack in a narrow window.");
        }
        ((Expander)window.FindName("JournalSection")).IsExpanded = false;
        ((Expander)window.FindName("HistorySection")).IsExpanded = false;
    }

    private static void VerifyAllPageColumns(MainWindow window)
    {
        var layout = (FrameworkElement)window.Content;
        foreach (bool light in new[] { false, true })
        {
            window.ApplyTheme(light);
            foreach (var (page, name) in new[]
            {
                ("Profiles", "ProfilesSections"), ("Cabinet", "CabinetSections"),
                ("Support", "SupportContent"), ("Diagnostics", "DiagnosticsSections"),
                ("Settings", "SettingsSections")
            })
            {
                if (page == "Cabinet") CabinetUiFixture.Apply(window);
                if (page == "Support") SupportUiFixture.Apply(window);
                try
                {
                    ((RadioButton)window.FindName(page + "Nav")).IsChecked = true;
                    var columns = (SettingsColumns)window.FindName(name);
                    if (!columns.BalanceColumns)
                        throw new InvalidOperationException($"{page} must balance its cards by height.");
                    var sections = columns.Children.OfType<Expander>().ToArray();
                    var states = sections.Select(section => section.IsExpanded).ToArray();
                    try
                    {
                        // Mixed sizes expose layouts that alternate cards or pin one to a fixed column.
                        for (int index = 0; index < sections.Length; index++)
                            sections[index].IsExpanded = index == 0;
                        foreach (int width in new[] { 1120, 790, 1120 })
                        {
                            layout.Measure(new Size(width, 765));
                            layout.Arrange(new Rect(0, 0, width, 765));
                            layout.UpdateLayout();
                            VerifyPackedPage(columns, page);
                        }
                        foreach (var section in sections) section.IsExpanded = true;
                        Render(layout);
                        VerifyPackedPage(columns, page);
                    }
                    finally
                    {
                        for (int index = 0; index < sections.Length; index++)
                            sections[index].IsExpanded = states[index];
                    }
                }
                finally
                {
                    if (page == "Support") SupportUiFixture.Clear(window);
                    if (page == "Cabinet") CabinetUiFixture.Clear(window);
                }
            }
        }
        Console.WriteLine("PASS balanced page columns: sources, account, support, diagnostics and settings; both themes and widths");
    }

    private static void VerifyPackedPage(SettingsColumns columns, string page)
    {
        int count = columns.ActualWidth >= 700 ? 2 : 1;
        double width = (columns.ActualWidth - 16 * (count - 1)) / count;
        double[] heights = new double[count];
        foreach (var card in columns.Children.OfType<FrameworkElement>().Where(card => card.Visibility != Visibility.Collapsed))
        {
            int shortest = count == 2 && heights[1] < heights[0] ? 1 : 0;
            var expected = new Point(shortest * (width + 16), heights[shortest]);
            if ((card.TranslatePoint(new Point(), columns) - expected).Length > 1)
                throw new InvalidOperationException($"{page} must place each card in the shorter column without gaps or overlap.");
            heights[shortest] += card.DesiredSize.Height + 16;
        }
    }

    private static void VerifySectionPersistence(MainWindow window)
    {
        var defaults = window.CaptureSectionStates();
        var mixed = defaults.Select((pair, index) => (pair.Key, Expanded: index % 2 == 0))
            .ToDictionary(pair => pair.Key, pair => pair.Expanded);
        mixed["AdvancedNetworkSettings"] = true;
        mixed["NetworkSettings"] = false;
        window.RestoreSectionStates(mixed);
        string fixture = System.IO.Path.Combine(AppContext.BaseDirectory, $"section-states-{Guid.NewGuid():N}.json");
        MainWindow? restarted = null;
        try
        {
            new ClientSettings(Tun: true, DirectLan: true) { ExpandedSections = window.CaptureSectionStates() }.Save(fixture);
            var loaded = ClientSettings.Load(fixture);
            if (!loaded.Tun || !loaded.DirectLan)
                throw new InvalidOperationException("Saving section states changed connection preferences.");
            restarted = new MainWindow(preview: true);
            restarted.RestoreSectionStates(loaded.ExpandedSections);
            var restored = restarted.CaptureSectionStates();
            if (mixed.Count != restored.Count || mixed.Any(pair => !restored.TryGetValue(pair.Key, out bool state) || state != pair.Value))
                throw new InvalidOperationException("Section states did not survive saving and reopening the window.");
            // Old settings files and unknown/removed section names preserve current defaults.
            new ClientSettings().Save(fixture);
            restarted.RestoreSectionStates(ClientSettings.Load(fixture).ExpandedSections);
            restarted.RestoreSectionStates(new Dictionary<string, bool> { ["RemovedSection"] = true });
            if (restored.Any(pair => restarted.CaptureSectionStates()[pair.Key] != pair.Value))
                throw new InvalidOperationException("Missing section preferences must preserve defaults.");
        }
        finally
        {
            restarted?.Close();
            System.IO.File.Delete(fixture);
            window.RestoreSectionStates(defaults);
        }
    }

    private static void VerifySettingsMotion(MainWindow window)
    {
        // An isolated visual host runs real animation clocks without loading a user profile or VPN session.
        var mode = new ModeSwitchPanel { Width = 300, Height = 48 };
        var proxy = new RadioButton { Content = "PROXY", IsChecked = true, Style = (Style)window.FindResource("ModeSegment") };
        var tun = new RadioButton { Content = "TUN", Style = proxy.Style };
        Grid.SetColumn(tun, 1);
        mode.Children.Add(proxy);
        mode.Children.Add(tun);
        var reveal = new SettingsReveal { Child = new Border { Height = 100 } };
        var toggle = new CheckBox { Content = "Test", Style = (Style)window.FindResource("SettingToggle") };
        var body = new StackPanel();
        body.Children.Add(mode);
        body.Children.Add(reveal);
        body.Children.Add(toggle);
        var host = new Window
        {
            Content = body, Width = 400, Height = 300, Left = -32000, Top = -32000,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None
        };
        host.Resources.MergedDictionaries.Add(window.Resources);
        try
        {
            host.Show();
            PumpUi(300);
            var indicator = mode.Children.OfType<Border>().Single();
            var slide = (TranslateTransform)indicator.RenderTransform;
            var thumb = (TranslateTransform)toggle.Template.FindName("ThumbSlide", toggle);
            tun.IsChecked = true;
            reveal.IsOpen = true;
            toggle.IsChecked = true;
            if (SystemParameters.ClientAreaAnimation &&
                (!slide.HasAnimatedProperties || !reveal.HasAnimatedProperties || !thumb.HasAnimatedProperties))
                throw new InvalidOperationException("Mode, section and toggle changes must start animation clocks.");
            // Reverse before completion to exercise repeated clicks and clock replacement.
            proxy.IsChecked = true;
            reveal.IsOpen = false;
            toggle.IsChecked = false;
            PumpUi(180);
            if (tun.IsChecked == true || Math.Abs(slide.X) > 0.1 || reveal.ActualHeight > 0.1 || Math.Abs(thumb.X) > 0.1)
                throw new InvalidOperationException("Interrupted animations did not finish in the newly selected state.");
            tun.IsChecked = true;
            reveal.IsOpen = true;
            toggle.IsChecked = true;
            PumpUi(180);
            if (proxy.IsChecked == true || Math.Abs(slide.X - 150) > 0.1 || Math.Abs(reveal.ActualHeight - 100) > 0.1 || Math.Abs(thumb.X - 12) > 0.1)
                throw new InvalidOperationException("Animated controls did not reach their final positions.");
        }
        finally { host.Close(); }
    }

    private static void VerifySettingsCardMovement()
    {
        var columns = new SettingsColumns { BalanceColumns = true };
        var first = new Border { Height = 240 };
        var second = new Border { Height = 100 };
        var original = new ScaleTransform(1, 1);
        var third = new Border { Height = 120, RenderTransform = original };
        columns.Children.Add(first);
        columns.Children.Add(second);
        columns.Children.Add(third);
        var host = new Window
        {
            Content = columns, Width = 840, Height = 500, Left = -32000, Top = -32000,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None
        };
        try
        {
            host.Show();
            PumpUi(500);
            Point initial = third.TranslatePoint(new Point(), columns);
            first.Height = 40;
            columns.UpdateLayout();
            Point start = third.TranslatePoint(new Point(), columns);
            if (SystemParameters.ClientAreaAnimation && (start - initial).Length > 1)
                throw new InvalidOperationException("A settings card jumped to its new column before its movement animation.");
            var offset = ((TransformGroup)third.RenderTransform).Children.OfType<TranslateTransform>().Single();
            if (SystemParameters.ClientAreaAnimation && !offset.HasAnimatedProperties)
                throw new InvalidOperationException("Moving a settings card must start an animation clock.");
            // Retarget before the first clock tick; off-screen windows may skip short intermediate frames.
            first.Height = 60;
            columns.UpdateLayout();
            Point retargeted = third.TranslatePoint(new Point(), columns);
            if (SystemParameters.ClientAreaAnimation && (retargeted - start).Length > 2)
                throw new InvalidOperationException("A repeated layout change must preserve the card's current visible position.");
            PumpUi(210);
            if ((third.TranslatePoint(new Point(), columns) - new Point(0, 76)).Length > 1)
                throw new InvalidOperationException("Retargeted settings card movement must settle within the shorter transition time.");
            first.Height = 240;
            columns.UpdateLayout();
            PumpUi(210);
            if ((third.TranslatePoint(new Point(), columns) - initial).Length > 1)
                throw new InvalidOperationException("Settings card movement did not return to the correct position.");
            first.Height = 40;
            columns.UpdateLayout();
            PumpUi(20);
            third.Visibility = Visibility.Collapsed;
            columns.UpdateLayout();
            third.Visibility = Visibility.Visible;
            columns.UpdateLayout();
            if ((third.TranslatePoint(new Point(), columns) - new Point(0, 56)).Length > 1)
                throw new InvalidOperationException("A newly shown card must not inherit a stale movement offset.");
            columns.Children.Remove(third);
            if (!ReferenceEquals(third.RenderTransform, original))
                throw new InvalidOperationException("Removing a settings card must restore its original transform.");
        }
        finally { host.Close(); }
    }

    private static void PumpUi(int milliseconds)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private static void VerifyAppearanceEditor(MainWindow window)
    {
        var original = new AppearanceOptions { Mode = AppearanceMode.Dark };
        window.ApplyAppearance(original);
        var editor = window.CreateThemeEditor();
        string fixture = System.IO.Path.Combine(AppContext.BaseDirectory, $"appearance-{Guid.NewGuid():N}.json");
        try
        {
            if (((UniformGrid)editor.FindName("ModeChoices")).Children.Count != 3 ||
                ((UniformGrid)editor.FindName("MenuChoices")).Children.Count != 4)
                throw new InvalidOperationException("The theme editor must offer all modes and menu positions.");
            var hex = (TextBox)editor.FindName("AccentHex");
            hex.Text = "#8575F5";
            if (((SolidColorBrush)window.FindResource("PrimaryFill")).Color != (Color)ColorConverter.ConvertFromString("#8575F5"))
                throw new InvalidOperationException("Custom accents must preview immediately.");
            hex.Text = "#invalid";
            if (((Button)editor.FindName("AcceptThemeButton")).IsEnabled)
                throw new InvalidOperationException("Invalid accents must not be saved.");
            hex.Text = "#E4A33C";
            foreach (MenuPosition position in Enum.GetValues<MenuPosition>())
            foreach (bool icons in new[] { false, true })
            {
                var options = new AppearanceOptions { Mode = AppearanceMode.Dark, Menu = position, IconsOnly = icons, Accent = hex.Text };
                window.ApplyAppearance(options);
                ((RadioButton)window.FindName("SettingsNav")).IsChecked = true;
                var layout = (FrameworkElement)window.Content;
                foreach (int width in new[] { 790, 1120 })
                {
                    layout.Measure(new Size(width, 765));
                    layout.Arrange(new Rect(0, 0, width, 765));
                    layout.UpdateLayout();
                    var sidebar = (Border)window.FindName("SidebarShell");
                    var main = (Grid)window.FindName("MainContentGrid");
                    Point menuPoint = sidebar.TranslatePoint(new Point(), layout), pagePoint = main.TranslatePoint(new Point(), layout);
                    bool correct = position switch
                    {
                        MenuPosition.Left => menuPoint.X < pagePoint.X,
                        MenuPosition.Right => menuPoint.X >= pagePoint.X + main.ActualWidth - 1,
                        MenuPosition.Top => menuPoint.Y < pagePoint.Y,
                        _ => menuPoint.Y >= pagePoint.Y + main.ActualHeight - 1
                    };
                    if (!correct || main.ActualWidth < 480 || main.ActualHeight < 400)
                        throw new InvalidOperationException($"Menu layout {position}, icons={icons}, width={width} overlaps the page.");
                    var nav = (RadioButton)window.FindName("SettingsNav");
                    if (((StackPanel)nav.Content).Children.OfType<TextBlock>().Single().Visibility != (icons ? Visibility.Collapsed : Visibility.Visible) || nav.ToolTip is null)
                        throw new InvalidOperationException("Icon-only navigation lost its labels or tooltips.");
                }
            }
            ((CheckBox)editor.FindName("IconsOnlyToggle")).IsChecked = true;
            ((RadioButton)((UniformGrid)editor.FindName("MenuChoices")).Children[3]).IsChecked = true;
            new ClientSettings(Tun: true) { Appearance = editor.Draft }.Save(fixture);
            var saved = ClientSettings.Load(fixture);
            if (saved.Appearance != editor.Draft || !saved.Tun || saved.Appearance is not { IconsOnly: true, Menu: MenuPosition.Bottom, Accent: "#E4A33C" })
                throw new InvalidOperationException("Appearance preferences did not survive saving and loading.");
            ((Button)editor.FindName("ResetThemeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (editor.Draft != new AppearanceOptions())
                throw new InvalidOperationException("Reset did not restore default theme options.");
            Render((FrameworkElement)editor.Content);
        }
        finally { editor.Close(); System.IO.File.Delete(fixture); }
        // Closing the editor without accepting restores its opening palette and menu.
        if (((SolidColorBrush)window.FindResource("PrimaryFill")).Color != (Color)ColorConverter.ConvertFromString("#8BE3C6") ||
            DockPanel.GetDock((UIElement)window.FindName("SidebarShell")) != Dock.Left)
            throw new InvalidOperationException("Cancel did not roll back the theme preview.");

        if (AppearanceOptions.FromSettings(new ClientSettings(LightTheme: true)).Mode != AppearanceMode.Light ||
            AppearanceOptions.IsLight(AppearanceMode.System, false) || !AppearanceOptions.IsLight(AppearanceMode.System, true))
            throw new InvalidOperationException("Theme migration or automatic mode is incorrect.");
        foreach (bool light in new[] { false, true })
        foreach (string accent in new[] { "#000000", "#FFFFFF", "#E4A33C", "#8575F5", "#78DFC0" })
        {
            var palette = AppearancePalette.Create(light, new AppearanceOptions { Accent = accent }, false);
            Color ColorOf(string key) => ((SolidColorBrush)palette[key]).Color;
            if (AppearancePalette.Contrast(ColorOf("PrimaryFill"), ColorOf("PrimaryInk")) < 4.5 ||
                AppearancePalette.Contrast(ColorOf("Accent"), ColorOf("Selected")) < 4.5)
                throw new InvalidOperationException($"Accent {accent} has unreadable labels in light={light}.");
        }
        var glassHost = new MainWindow(preview: true) { Left = -32000, Top = -32000, ShowActivated = false, ShowInTaskbar = false };
        try
        {
            glassHost.Show();
            glassHost.ApplyAppearance(new AppearanceOptions { Mode = AppearanceMode.Dark, Glass = true, PanelOpacity = 70 });
            bool enabled = WindowBackdrop.Apply(glassHost, true, false);
            byte alpha = ((SolidColorBrush)glassHost.FindResource("Surface")).Color.A;
            if (enabled ? alpha >= 255 : alpha != 255)
                throw new InvalidOperationException("System backdrop transparency or its opaque fallback is incorrect.");
            Console.WriteLine(enabled ? "PASS native Windows acrylic backdrop" : "PASS opaque backdrop fallback");
        }
        finally { glassHost.Close(); window.ApplyAppearance(original); }
    }

    private static void VerifyCoreVersionSection(MainWindow window)
    {
        ((RadioButton)window.FindName("SettingsNav")).IsChecked = true;
        ((Expander)window.FindName("UpdatesSection")).IsExpanded = true;
        var section = (Expander)window.FindName("CoreVersionsSection");
        section.IsExpanded = true;
        if (!Equals(section.Header, "Версии ядер"))
            throw new InvalidOperationException("Core versions must be nested under Updates.");
        window.ShowCurrentCoreBuilds();
        Render((FrameworkElement)window.Content);
        var mihomo = (CoreVersionPicker)window.FindName("MihomoCorePicker");
        var singBox = (CoreVersionPicker)window.FindName("SingBoxCorePicker");
        var xray = (CoreVersionPicker)window.FindName("XrayCorePicker");
        foreach (var (picker, name) in new[] { (mihomo, "Mihomo"), (singBox, "sing-box"), (xray, "Xray") })
        {
            if (picker.Visibility != Visibility.Visible || !Equals(picker.Tag, name) || picker.Builds.Items.Count == 0 || picker.Builds.SelectedItem is null || picker.Builds.ActualWidth < 200)
                throw new InvalidOperationException($"The independent {name} version picker is missing or hidden: width={picker.Builds.ActualWidth}, items={picker.Builds.Items.Count}.");
        }
        window.ShowCoreBuilds([new(new Version(1, 19, 35), "fixture.zip", new byte[32], 1)]);
        window.ShowAlternativeCoreBuilds(CoreKind.SingBox, [new(CoreKind.SingBox, new Version(1, 14, 6), new byte[32], 1)]);
        window.ShowAlternativeCoreBuilds(CoreKind.Xray, [new(CoreKind.Xray, new Version(26, 11, 10), new byte[32], 1)]);
        mihomo.Builds.SelectedIndex = singBox.Builds.SelectedIndex = xray.Builds.SelectedIndex = 1;
        var pendingMihomo = mihomo.Builds.SelectedItem;
        var pendingSingBox = singBox.Builds.SelectedItem;
        var pendingXray = xray.Builds.SelectedItem;
        window.ShowAlternativeCoreBuilds(CoreKind.SingBox, [new(CoreKind.SingBox, new Version(1, 14, 7), new byte[32], 1)]);
        if (!ReferenceEquals(mihomo.Builds.SelectedItem, pendingMihomo) || !ReferenceEquals(xray.Builds.SelectedItem, pendingXray))
            throw new InvalidOperationException("Refreshing sing-box must preserve pending Mihomo and Xray choices.");
        singBox.Builds.SelectedIndex = 1;
        pendingSingBox = singBox.Builds.SelectedItem;
        window.ShowCoreBuilds([]);
        if (!ReferenceEquals(singBox.Builds.SelectedItem, pendingSingBox) || !ReferenceEquals(xray.Builds.SelectedItem, pendingXray))
            throw new InvalidOperationException("Refreshing Mihomo must preserve pending alternative core choices.");
        window.ShowAlternativeCoreBuilds(CoreKind.SingBox, []);
        window.ShowAlternativeCoreBuilds(CoreKind.Xray, []);
        section.IsExpanded = false;
        ((Expander)window.FindName("UpdatesSection")).IsExpanded = false;
    }

    private static void VerifyComboBoxWheel(MainWindow window)
    {
        foreach (bool light in new[] { false, true })
        {
            window.ApplyTheme(light);
            foreach (bool explicitStyle in new[] { false, true })
            {
                var combo = new ComboBox { ItemsSource = new[] { "Mixed", "System", "gVisor" }, SelectedIndex = 1 };
                if (explicitStyle) combo.Style = (Style)window.FindResource("RoutingSelect");
                var content = new StackPanel();
                content.Children.Add(combo);
                content.Children.Add(new Border { Height = 1500 });
                var scroll = new ScrollViewer { Content = content, Height = 180, Width = 400 };
                var host = new Grid(); host.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/VPNDesktop;component/Controls.xaml", UriKind.Relative) });
                // Use the live window's theme resources for the isolated visual tree.
                host.Resources.MergedDictionaries.Add(window.Resources);
                host.Children.Add(scroll);
                host.Measure(new Size(400, 180)); host.Arrange(new Rect(0, 0, 400, 180)); host.UpdateLayout();
                if (!ComboBoxWheelBehavior.GetScrollPageWhenClosed(combo))
                    throw new InvalidOperationException("The default or explicit ComboBox style missed wheel protection.");
                int forwarded = 0;
                content.AddHandler(Mouse.MouseWheelEvent, new MouseWheelEventHandler((_, _) => forwarded++));
                foreach (int delta in new[] { -120, 120, -120 })
                {
                    var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = Mouse.PreviewMouseWheelEvent };
                    combo.RaiseEvent(wheel);
                    if (!wheel.Handled || combo.SelectedIndex != 1)
                        throw new InvalidOperationException("A closed ComboBox allowed wheel selection changes.");
                    host.UpdateLayout();
                }
                if (forwarded != 3 || scroll.VerticalOffset <= 0)
                    throw new InvalidOperationException("Wheel protection must keep scrolling the enclosing page.");
                combo.SelectedIndex = 2;
                if (combo.SelectedIndex != 2) throw new InvalidOperationException("Intentional list selection stopped working.");
            }
        }
        Console.WriteLine("PASS closed ComboBox wheel: selection unchanged, page scrolling preserved, explicit/default styles and both themes");
    }

    private static void VerifyPerformanceEditors(MainWindow window)
    {
        ((RadioButton)window.FindName("SettingsNav")).IsChecked = true;
        ((Expander)window.FindName("PerformanceSection")).IsExpanded = true;
        PumpUi(300);
        Render((FrameworkElement)window.Content);
        var stack = (ComboBox)window.FindName("TunStackBox");
        var mtu = (TextBox)window.FindName("TunMtuBox");
        var mode = (ComboBox)window.FindName("MultiplexModeBox");
        var protocol = (ComboBox)window.FindName("MultiplexProtocolBox");
        var streams = (TextBox)window.FindName("MultiplexStreamsBox");
        foreach (bool light in new[] { false, true })
        {
            window.ApplyTheme(light);
            foreach (var core in Enum.GetValues<CoreKind>())
            {
                window.UpdatePerformanceControls(true, core);
                mode.SelectedIndex = (int)MultiplexMode.Enabled;
                stack.SelectedIndex = (int)TunStack.Gvisor;
                mtu.Text = "1400"; streams.Text = "16"; protocol.SelectedIndex = (int)MultiplexProtocol.Yamux;
                if (window.ReadPerformanceSettings() != new PerformanceOptions(TunStack.Gvisor, 1400, MultiplexMode.Enabled, MultiplexProtocol.Yamux, 16) ||
                    stack.IsEnabled != (core != CoreKind.Xray) || protocol.IsEnabled != (core != CoreKind.Xray) || !streams.IsEnabled)
                    throw new InvalidOperationException("Performance editor values or core capabilities are incorrect.");
                mode.SelectedIndex = (int)MultiplexMode.Subscription;
                if (streams.IsEnabled || protocol.IsEnabled) throw new InvalidOperationException("Subscription defaults must not expose inactive multiplex overrides.");
                window.UpdatePerformanceControls(false, core);
                if (mtu.IsEnabled || mode.IsEnabled || ((Button)window.FindName("SavePerformanceButton")).IsEnabled)
                    throw new InvalidOperationException("Busy performance editors must be disabled.");
            }
        }
        window.UpdatePerformanceControls(true, CoreKind.Mihomo);
        mtu.Text = "1279";
        bool rejected = false;
        try { window.ReadPerformanceSettings(); } catch (System.IO.IOException) { rejected = true; }
        if (!rejected) throw new InvalidOperationException("Invalid UI MTU was accepted.");
        mtu.Text = ""; stack.SelectedIndex = 0; protocol.SelectedIndex = 0; streams.Text = "8"; mode.SelectedIndex = 0;
        if (window.ReadPerformanceSettings() != new PerformanceOptions()) throw new InvalidOperationException("Returning to defaults lost the automatic MTU.");
        Console.WriteLine("PASS performance UI: values, validation, defaults, core capabilities and busy state in both themes");
    }

    private static void VerifyDnsEditors(MainWindow window)
    {
        ((RadioButton)window.FindName("SettingsNav")).IsChecked = true;
        ((Expander)window.FindName("NetworkSettings")).IsExpanded = true;
        var expander = (Expander)window.FindName("AdvancedNetworkSettings");
        var dns = (TextBox)window.FindName("ResolversBox");
        var domains = (TextBox)window.FindName("DomainResolversBox");
        foreach (bool light in new[] { false, true })
        {
            window.ApplyTheme(light);
            window.UpdateNetworkSettingsControls(true, CoreKind.SingBox, true);
            expander.IsExpanded = false;
            Render((FrameworkElement)window.Content);
            var header = (System.Windows.Controls.Primitives.ToggleButton)expander.Template.FindName("HeaderButton", expander);
            var peer = new System.Windows.Automation.Peers.ToggleButtonAutomationPeer(header);
            var toggle = (System.Windows.Automation.Provider.IToggleProvider)peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Toggle);
            toggle.Toggle();
            Render((FrameworkElement)window.Content);
            var content = (ContentPresenter)expander.Template.FindName("ExpandedContent", expander);
            if (!expander.IsExpanded || content.Visibility != Visibility.Visible || content.Content != expander.Content ||
                !dns.IsEnabled || dns.IsReadOnly || domains.IsReadOnly || !((Button)window.FindName("SaveNetworkButton")).IsEnabled)
                throw new InvalidOperationException("sing-box DNS fields must expand and remain editable during a session.");
            toggle.Toggle();
            if (expander.IsExpanded)
                throw new InvalidOperationException("The DNS section did not collapse.");
            window.UpdateNetworkSettingsControls(true, CoreKind.Xray, false);
            if (!dns.IsReadOnly || !header.IsEnabled)
                throw new InvalidOperationException("Unsupported DNS editors should be read-only without disabling the whole section.");
            window.UpdateNetworkSettingsControls(true, CoreKind.Mihomo, false);
            if (dns.IsReadOnly || !((CheckBox)window.FindName("FakeIpToggle")).IsEnabled)
                throw new InvalidOperationException("Mihomo DNS settings must remain editable.");
            VerifyDnsComposer();
        }

        void VerifyDnsComposer()
        {
            var protocols = (ComboBox)window.FindName("DnsProtocolBox");
            var primary = (ComboBox)window.FindName("DnsPresetBox");
            var backup = (ComboBox)window.FindName("DnsBackupPresetBox");
            var address = (TextBox)window.FindName("DnsAddressBox");
            var backupAddress = (TextBox)window.FindName("DnsBackupAddressBox");
            var backupPort = (TextBox)window.FindName("DnsBackupPortBox");
            var scope = (ComboBox)window.FindName("DnsScopeBox");
            var add = (Button)window.FindName("AddDnsButton");
            dns.Text = "9.9.9.9";
            domains.Text = "existing.test=tls://1.0.0.1";
            foreach (int protocolIndex in new[] { 0, 1, 3, 4, 0 })
            {
                protocols.SelectedIndex = protocolIndex;
                primary.SelectedItem = primary.Items.OfType<DnsPreset>().Single(item => item.Key == "cloudflare");
                backup.SelectedItem = backup.Items.OfType<DnsPreset>().Single(item => item.Key == "google");
                if (protocols.SelectedIndex != protocolIndex || dns.Text != "9.9.9.9" || domains.Text != "existing.test=tls://1.0.0.1")
                    throw new InvalidOperationException("Selecting either DNS provider must preserve the protocol and current resolver lists.");
            }
            protocols.SelectedIndex = 1;
            if (((DnsPreset)primary.SelectedItem).Key != "cloudflare" || ((DnsPreset)backup.SelectedItem).Key != "google" ||
                address.Text != "one.one.one.one" || backupAddress.Text != "dns.google" || backupPort.Text != "853")
                throw new InvalidOperationException("Switching transport must retain both providers and use their matching endpoints.");
            address.Text = "dns.example";
            if (primary.SelectedIndex != 0 || backup.SelectedIndex == 0)
                throw new InvalidOperationException("Editing the primary DNS must affect only its own provider selector.");
            scope.SelectedIndex = 0;
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!dns.Text.Contains("tls://dns.example:853") || !dns.Text.Contains("tls://dns.google:853") || !dns.Text.StartsWith("9.9.9.9"))
                throw new InvalidOperationException("Both DNS endpoints must be added together without losing existing entries.");
            string before = dns.Text;
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (dns.Text != before)
                throw new InvalidOperationException("Adding the same DNS pair twice must not create duplicates.");
            backupPort.Text = "0";
            address.Text = "another.example";
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (dns.Text != before)
                throw new InvalidOperationException("An invalid backup must not partially add the primary DNS.");
            protocols.SelectedIndex = 0;
            backupAddress.Text = "backup.example";
            scope.SelectedIndex = 1;
            ((TextBox)window.FindName("DnsDomainBox")).Text = "example.test";
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (!domains.Text.Contains("example.test=https://another.example/dns-query | https://backup.example/dns-query") ||
                !domains.Text.StartsWith("existing.test="))
                throw new InvalidOperationException("Domain overrides must retain both servers and earlier overrides.");
            before = domains.Text;
            backupAddress.Text = "another.example";
            add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (domains.Text != before || !((TextBlock)window.FindName("DnsComposerStatus")).Text.Contains("разные"))
                throw new InvalidOperationException("Identical primary and backup DNS endpoints must be rejected atomically.");
            protocols.SelectedIndex = 2;
            if (primary.Items.Count != 1 || backup.Items.Count != 1 ||
                ((FrameworkElement)window.FindName("DnsPrimaryCustomPanel")).Visibility != Visibility.Visible ||
                ((FrameworkElement)window.FindName("DnsBackupCustomPanel")).Visibility != Visibility.Visible)
                throw new InvalidOperationException("Unverified DoQ provider endpoints must not be offered as presets.");
            protocols.SelectedIndex = 0;
            primary.SelectedItem = primary.Items.OfType<DnsPreset>().Single(item => item.Key == "cloudflare");
            backup.SelectedItem = backup.Items.OfType<DnsPreset>().Single(item => item.Key == "google");
            scope.SelectedIndex = 0;
            Render((FrameworkElement)window.Content);
        }
    }

    private static void VerifyLocalProxyDeveloperControls(MainWindow window)
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var settings = typeof(MainWindow).GetField("clientSettings", flags)!;
        var update = typeof(MainWindow).GetMethod("UpdateLocalProxyControls", flags)!;
        var panel = (StackPanel)window.FindName("LocalProxyDeveloperPanel");
        var original = settings.GetValue(window);
        try
        {
            settings.SetValue(window, new ClientSettings(DeveloperMode: false));
            update.Invoke(window, null);
            if (panel.Visibility != Visibility.Collapsed || ((Expander)window.FindName("DeveloperSection")).Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("The complete developer section must be hidden outside developer mode.");
            var appSection = (Expander)window.FindName("UpdatesSection");
            var toggle = (CheckBox)window.FindName("DeveloperModeToggle");
            if (!((StackPanel)appSection.Content).Children.Contains(toggle))
                throw new InvalidOperationException("The developer toggle must be in the application/core section.");
            settings.SetValue(window, new ClientSettings(DeveloperMode: true));
            update.Invoke(window, null);
            if (panel.Visibility != Visibility.Visible || ((Expander)window.FindName("DeveloperSection")).Visibility != Visibility.Visible ||
                window.FindName("RegenerateLocalProxyButton") is not Button ||
                panel.Children.OfType<TextBox>().Any() || panel.Children.OfType<PasswordBox>().Any())
                throw new InvalidOperationException("Developer proxy credentials must support regeneration without a manual password editor.");
            Render((FrameworkElement)window.Content);
        }
        finally { settings.SetValue(window, original); update.Invoke(window, null); }
    }

    private static void VerifyReconnectWithoutListSelection(MainWindow window)
    {
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var nodes = (ListBox)window.FindName("NodesList");
        object? previous = nodes.SelectedItem;
        try
        {
            nodes.SelectedItem = null;
            var node = new Node("Active before update", "Http");
            var profile = new Profile(Guid.NewGuid(), "Detached active source", null, "", [node], node.Name);
            var connect = typeof(MainWindow).GetMethod("ConnectServerAsync", flags)!;
            try
            {
                ((Task)connect.Invoke(window, new object[] { new ServerChoice(profile, node) })!).GetAwaiter().GetResult();
                throw new InvalidOperationException("Reconnecting an active server must not silently return when the list has no selection.");
            }
            catch (System.IO.IOException error) when (error.Message.Contains("обязательный пароль", StringComparison.Ordinal))
            {
                // Reached connection validation without opening a real profile, host, or network session.
            }
        }
        finally { nodes.SelectedItem = previous; }
    }

    private static void VerifySubscriptionGroupScrolling(MainWindow window)
    {
        const int groupCount = 18;
        var names = Enumerable.Range(1, groupCount).Select(index => $"Group-{index}").ToArray();
        var nodes = Enumerable.Range(1, 24).Select(index => new Node($"Server-{index}", "Vless")).ToArray();
        string yaml = "proxy-groups:\n" + string.Join('\n', names.Select(name =>
            $"  - {{name: {name}, type: select, include-all: true}}")) +
            "\nrules:\n" + string.Join('\n', names.Select(name => $"  - DOMAIN,{name.ToLowerInvariant()}.test,{name}"));
        var source = new Profile(Guid.NewGuid(), "Тест прокрутки", null, yaml, nodes, nodes[0].Name);
        var servers = (ListBox)window.FindName("NodesList");
        servers.ItemsSource = new[] { new ServerChoice(source, nodes[0]) };
        servers.SelectedIndex = 0;
        ((RadioButton)window.FindName("RoutingGroupsTab")).IsChecked = true;

        var layout = (FrameworkElement)window.Content;
        var size = new Size(window.MinWidth, window.MinHeight);
        layout.Measure(size);
        layout.Arrange(new Rect(size));
        layout.UpdateLayout();
        var page = (ScrollViewer)window.FindName("PageScroll");
        var groups = (ListBox)window.FindName("RoutingSubscriptionGroups");
        page.ScrollToBottom();
        layout.UpdateLayout();
        if (groups.Items.Count != groupCount ||
            groups.ItemContainerGenerator.ContainerFromIndex(groupCount - 1) is not ListBoxItem lastGroup)
            throw new InvalidOperationException("The page did not reach the last subscription group.");
        VerifyFullyVisible(lastGroup);

        groups.SelectedIndex = groupCount - 1;
        layout.UpdateLayout();
        page.ScrollToBottom();
        layout.UpdateLayout();
        if (FindBorder(lastGroup, "GroupRoutes")?.Child is not ItemsControl routes ||
            routes.Items.Count != nodes.Length + 2 ||
            routes.ItemContainerGenerator.ContainerFromIndex(routes.Items.Count - 1) is not FrameworkElement lastRoute)
            throw new InvalidOperationException("The expanded group did not render the last route option.");
        VerifyFullyVisible(lastRoute);

        void VerifyFullyVisible(FrameworkElement element)
        {
            double top = element.TranslatePoint(new Point(0, 0), page).Y;
            if (element.ActualHeight <= 0 || top < 0 || top + element.ActualHeight > page.ViewportHeight + 1)
                throw new InvalidOperationException("The last item is clipped at the bottom of the routing page.");
        }
    }

    private static void VerifyServerRow(MainWindow window)
    {
        var list = (ListBox)window.FindName("NodesList");
        var row = (Grid)list.ItemTemplate.LoadContent();
        if (window.FindName("UnavailableSitesServerBox") is not null ||
            row.Children.OfType<Button>().SingleOrDefault() is not { Content: "Проверить" })
            throw new InvalidOperationException("Server selection must use the row, with a separate action only for the latency check.");
    }

    private static void VerifySubscriptionRulesSwitch(MainWindow window)
    {
        ((RadioButton)window.FindName("RoutingNav")).IsChecked = true;
        var profiles = (ComboBox)window.FindName("RoutingProfileBox");
        var enabled = RoutingProfile.Create("Включены");
        var disabled = RoutingProfile.Create("Выключены") with { UseSubscriptionRules = false };
        profiles.ItemsSource = new[] { enabled, disabled };
        var toggle = (CheckBox)window.FindName("RoutingSubscriptionToggle");
        profiles.SelectedItem = enabled;
        if (toggle.IsChecked != true || toggle.Visibility != Visibility.Visible ||
            (string)toggle.Content != "Правила подписки")
            throw new InvalidOperationException("Routing does not show the subscription rules switch as enabled.");
        profiles.SelectedItem = disabled;
        if (toggle.IsChecked != false)
            throw new InvalidOperationException("The subscription rules switch does not track the selected profile.");
    }

    private static void VerifyTrafficRow(MainWindow window)
    {
        var list = (ListBox)window.FindName("AppTrafficList");
        ((RadioButton)window.FindName("DiagnosticsNav")).IsChecked = true;
        list.ItemsSource = new[] { new TrafficRow("Тестовое приложение", 2048, 1024) };
        Render((FrameworkElement)window.Content);
        var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        var presenter = FindPresenter(item) ?? throw new InvalidOperationException("Traffic row was not rendered.");
        var icon = (Path)list.ItemTemplate.FindName("FallbackAppIcon", presenter);
        var action = (Button)list.ItemTemplate.FindName("AppTrafficAddRule", presenter);
        var row = (Grid)VisualTreeHelper.GetChild(presenter, 0);
        var labels = ((StackPanel)row.Children[1]).Children.OfType<TextBlock>().ToArray();
        if (icon.Visibility != Visibility.Visible || labels[0].Text != "Тестовое приложение" ||
            !labels[1].Text.Contains("2 КиБ", StringComparison.Ordinal))
            throw new InvalidOperationException("Application traffic lost its icon, label, or formatted traffic totals.");
        if (action.Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Traffic without an executable path offers to create an application rule.");

        list.ItemsSource = new[] { new TrafficRow("Тестовое приложение", 2048, 1024, ExecutablePaths: [@"C:\Test\App.exe"]) };
        Render((FrameworkElement)window.Content);
        item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0);
        presenter = FindPresenter(item) ?? throw new InvalidOperationException("Traffic row was not rendered.");
        if (list.ItemTemplate.FindName("AppTrafficAddRule", presenter) is not Button { Visibility: Visibility.Visible })
            throw new InvalidOperationException("Traffic with an executable path has no create-rule action.");

        static ContentPresenter? FindPresenter(DependencyObject parent)
        {
            if (parent is ContentPresenter presenter)
                return presenter;
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
                if (FindPresenter(VisualTreeHelper.GetChild(parent, index)) is { } child)
                    return child;
            return null;
        }
    }

    private static void VerifyCloseActionTheme(MainWindow main)
    {
        var body = new StackPanel();
        var dialog = main.CreateRoutingDialog(null, "Закрытие Linkway", body);
        try
        {
            var options = new[] { WindowCloseAction.Tray, WindowCloseAction.KeepVpn, WindowCloseAction.Disconnect }
                .Select(main.CreateCloseActionOption).ToArray();
            foreach (var option in options)
                body.Children.Add(option);
            options[1].IsChecked = true;
            Render((FrameworkElement)dialog.Content);
            var ink = ((SolidColorBrush)main.FindResource("Ink")).Color;
            foreach (var option in options)
            {
                var mark = (FrameworkElement)option.Template.FindName("OptionMark", option);
                if (((SolidColorBrush)option.Foreground).Color != ink ||
                    (mark.Visibility == Visibility.Visible) != (option == options[1]))
                    throw new InvalidOperationException("The close dialog lost its themed radio labels or selected marker.");
            }
        }
        finally { dialog.Close(); }
    }

    private static void VerifyRoutingDialogTheme(MainWindow main)
    {
        var body = new StackPanel();
        var dialog = main.CreateRoutingDialog(null, "Правило маршрутизации", body);
        try
        {
            var input = new TextBox { Text = "example.org" };
            var select = new ComboBox { Style = (Style)main.FindResource("RoutingSelect") };
            select.Items.Add("Домен");
            select.SelectedIndex = 0;
            var save = new Button { Style = (Style)main.FindResource("PrimaryButton"), Content = "Сохранить" };
            var cancel = new Button { Style = (Style)main.FindResource("RoutingAction"), Content = "Отмена" };
            foreach (var control in new Control[] { input, select, save, cancel })
                body.Children.Add(control);

            Render((FrameworkElement)dialog.Content);
            var dropdownSurface = FindBorder(select, "Field");
            CheckColor(input.Background, "Field");
            CheckColor(input.BorderBrush, "Line");
            CheckColor((dropdownSurface ?? throw new InvalidOperationException("Dropdown template was not rendered.")).Background, "Field");
            CheckColor(dropdownSurface?.BorderBrush, "Line");
            CheckColor(save.Background, "PrimaryFill");
            CheckColor(save.Foreground, "PrimaryInk");
            CheckColor(cancel.Background, "Hover");
        }
        finally { dialog.Close(); }

        void CheckColor(Brush? actual, string key)
        {
            if (actual is not SolidColorBrush brush || brush.Color != ((SolidColorBrush)main.FindResource(key)).Color)
                throw new InvalidOperationException($"Routing dialog did not resolve brush {key} from the active theme.");
        }
    }

    private static Border? FindBorder(DependencyObject parent, string name)
    {
        if (parent is Border border && border.Name == name)
            return border;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            if (FindBorder(VisualTreeHelper.GetChild(parent, index), name) is { } child)
                return child;
        return null;
    }

    private static void Render(FrameworkElement layout)
    {
        layout.Measure(new Size(1120, 765));
        layout.Arrange(new Rect(0, 0, 1120, 765));
        layout.UpdateLayout();
        var bitmap = new RenderTargetBitmap(1120, 765, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(layout);
    }

    private static void CapturePages(MainWindow window, string directory)
    {
        System.IO.Directory.CreateDirectory(directory);
        string[] names = ["Connection", "Profiles", "Cabinet", "Support", "Routing", "Diagnostics", "Settings"];
        var pages = names.Select(name => (FrameworkElement)window.FindName(name + "Page")).ToArray();
        var layout = (FrameworkElement)window.Content;
        var scroll = (ScrollViewer)window.FindName("PageScroll");
        ((RadioButton)window.FindName("ProxyMode")).IsChecked = true;
        ((CheckBox)window.FindName("BypassLan")).IsChecked = true;
        PumpUi(300);
        foreach (bool light in new[] { false, true })
        {
            window.ApplyTheme(light);
            string theme = light ? "light" : "dark";
            foreach (int width in new[] { 1360, 1120, 790 })
            {
                for (int index = 0; index < pages.Length; index++)
                {
                    ((RadioButton)window.FindName(names[index] + "Nav")).IsChecked = true;
                    foreach (var page in pages)
                        page.Visibility = page == pages[index] ? Visibility.Visible : Visibility.Collapsed;
                    if (names[index] == "Settings")
                        foreach (var section in ((SettingsColumns)window.FindName("SettingsSections")).Children.OfType<Expander>())
                            section.IsExpanded = section.Name is "ConnectionSection" or "AppearanceSection";
                    if (names[index] == "Settings")
                        PumpUi(300);
                    scroll.ScrollToTop();
                    if (names[index] == "Cabinet")
                        CabinetUiFixture.Apply(window);
                    if (names[index] == "Support")
                        SupportUiFixture.Apply(window);
                    Save(layout, width, 765, $"{theme}-{width}-{names[index]}");
                    if (names[index] == "Cabinet")
                    {
                        var history = (Expander)window.FindName("CabinetPaymentsSection");
                        history.IsExpanded = true;
                        layout.UpdateLayout();
                        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + history.TranslatePoint(new Point(), scroll).Y - 24);
                        Save(layout, width, 765, $"{theme}-{width}-Cabinet-PaymentHistory");
                        history.IsExpanded = false;
                        scroll.ScrollToEnd();
                        Save(layout, width, 765, $"{theme}-{width}-Cabinet-Wallet-Catalog");
                        CabinetUiFixture.Clear(window);
                    }
                    if (names[index] == "Support")
                        SupportUiFixture.Clear(window);
                    if (names[index] == "Settings")
                    {
                        var network = (FrameworkElement)window.FindName("NetworkSettings");
                        ((Expander)network).IsExpanded = true;
                        layout.UpdateLayout();
                        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + network.TranslatePoint(new Point(), scroll).Y - 24);
                        Save(layout, width, 765, $"{theme}-{width}-DNS");
                        ((Expander)network).IsExpanded = false;
                        var performance = (Expander)window.FindName("PerformanceSection");
                        performance.IsExpanded = true;
                        window.UpdatePerformanceControls(true, CoreKind.Mihomo);
                        ((ComboBox)window.FindName("MultiplexModeBox")).SelectedIndex = 2;
                        layout.UpdateLayout();
                        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + performance.TranslatePoint(new Point(), scroll).Y - 24);
                        Save(layout, width, 765, $"{theme}-{width}-Performance");
                        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + ((Button)window.FindName("SavePerformanceButton")).TranslatePoint(new Point(), scroll).Y - scroll.ViewportHeight + 70);
                        Save(layout, width, 765, $"{theme}-{width}-Performance-Bottom");
                        performance.IsExpanded = false;
                        ((Expander)window.FindName("UpdatesSection")).IsExpanded = true;
                        layout.UpdateLayout();
                        scroll.ScrollToEnd();
                        Save(layout, width, 765, $"{theme}-{width}-Updates");
                        var cores = (Expander)window.FindName("CoreVersionsSection");
                        cores.IsExpanded = true;
                        window.ShowCurrentCoreBuilds();
                        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + cores.TranslatePoint(new Point(), scroll).Y - 24);
                        Save(layout, width, 765, $"{theme}-{width}-CoreVersions");
                        cores.IsExpanded = false;
                    }
                }
            }

            window.ApplyAppearance(new AppearanceOptions { Mode = light ? AppearanceMode.Light : AppearanceMode.Dark });
            var themeEditor = window.CreateThemeEditor();
            try
            {
                Save((FrameworkElement)themeEditor.Content, 640, 710, $"{theme}-theme-editor");
            }
            finally { themeEditor.Close(); }
            ((RadioButton)window.FindName("SettingsNav")).IsChecked = true;
            foreach (MenuPosition position in Enum.GetValues<MenuPosition>())
            foreach (bool icons in new[] { false, true })
            {
                window.ApplyAppearance(new AppearanceOptions
                {
                    Mode = light ? AppearanceMode.Light : AppearanceMode.Dark, Menu = position, IconsOnly = icons, Accent = "#8575F5"
                });
                scroll.ScrollToTop();
                Save(layout, 1120, 765, $"{theme}-menu-{position}-{(icons ? "icons" : "labels")}");
            }
            window.ApplyAppearance(new AppearanceOptions { Mode = light ? AppearanceMode.Light : AppearanceMode.Dark });
            var body = new StackPanel { Margin = new Thickness(24) };
            var dialog = window.CreateRoutingDialog(null, "Оформление Linkway", body);
            try
            {
                body.Children.Add(new TextBlock { Text = "Правило маршрутизации", Style = (Style)window.FindResource("SectionTitle") });
                body.Children.Add(new TextBox { Text = "example.org", Margin = new Thickness(0, 0, 0, 12) });
                body.Children.Add(new PasswordBox { Password = "preview", Margin = new Thickness(0, 0, 0, 12) });
                var select = new ComboBox { ItemsSource = new[] { "Основной сервер", "Напрямую", "Блокировка" }, SelectedIndex = 0, Margin = new Thickness(0, 0, 0, 12) };
                body.Children.Add(select);
                body.Children.Add(new CheckBox { Content = "Применять правило", IsChecked = true, Margin = new Thickness(0, 0, 0, 12) });
                body.Children.Add(new CheckBox { Content = "Недоступная настройка", IsEnabled = false, Margin = new Thickness(0, 0, 0, 12) });
                var actions = new WrapPanel();
                actions.Children.Add(new Button { Content = "Сохранить", Style = (Style)window.FindResource("PrimaryButton"), Margin = new Thickness(0, 0, 8, 0) });
                actions.Children.Add(new Button { Content = "Отмена" });
                body.Children.Add(actions);
                Save((FrameworkElement)dialog.Content, 565, 410, $"{theme}-dialog");
            }
            finally { dialog.Close(); }
        }
        Console.WriteLine($"Saved preview screenshots: {System.IO.Path.GetFullPath(directory)}");

        void Save(FrameworkElement element, int width, int height, string name)
        {
            element.Measure(new Size(width, height));
            element.Arrange(new Rect(0, 0, width, height));
            element.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var drawing = background.RenderOpen())
                drawing.DrawRectangle((Brush)window.FindResource("Surface"), null, new Rect(0, 0, width, height));
            bitmap.Render(background);
            bitmap.Render(element);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = System.IO.File.Create(System.IO.Path.Combine(directory, name + ".png"));
            encoder.Save(output);
        }
    }
}
