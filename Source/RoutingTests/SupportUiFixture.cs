using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using VPNDesktop;

internal static class SupportUiFixture
{
    internal static void Apply(MainWindow window)
    {
        CabinetUiFixture.Apply(window);
        Set(window, "supportConfig", new CabinetApi.SupportConfig(true, "both", null, "support_fixture"));
        Set(window, "supportLoaded", true);
        window.ShowSupportTickets(new([new(9, "Не удаётся подключиться", "answered", DateTimeOffset.UtcNow, 2)], 1));
        window.ShowSupportThread(new(9, "Не удаётся подключиться", "answered", false, [
            new(1, "После обновления не могу подключиться к серверу. Прикрепляю снимок экрана.", false, true, DateTimeOffset.UtcNow.AddMinutes(-5),
                [new("photo", "fixture_image", "Снимок экрана.png", "fixture")]),
            new(2, "Здравствуйте! Проверьте выбранный тариф и обновите подписки. Если ошибка повторится, приложите журнал диагностики.", true, true, DateTimeOffset.UtcNow,
                [new("document", "fixture_document", "Инструкция.txt", "fixture")]) ]));
        Get<TextBlock>(window, "SupportStatus").Text = "Ответы и файлы из поддержки вашего кабинета.";
        Update(window);
    }
    internal static void Verify(MainWindow window)
    {
        foreach (bool light in new[] { false, true })
        {
            window.ApplyTheme(light);
            Apply(window);
            Get<RadioButton>(window, "SupportNav").IsChecked = true;
            Require(Get<StackPanel>(window, "SupportPage").Visibility == Visibility.Visible && Get<Button>(window, "SupportReplyButton").IsEnabled,
                "The dedicated support tab must show its selected conversation and enable a reply.");
            Require(Get<ItemsControl>(window, "SupportMessages").Items.Count == 2 && Get<Button>(window, "SupportContactButton").Visibility == Visibility.Visible,
                "Replies, file references and the configured support contact remain available.");
            Get<TextBox>(window, "SupportReplyText").Text = "Черновик";
            window.ShowSupportTickets(new([new(9, "VPN", "answered", DateTimeOffset.UtcNow, 2)], 1), 9);
            Require(Get<TextBox>(window, "SupportReplyText").Text == "Черновик", "Refreshing the same conversation must preserve a reply draft.");
            window.ShowSupportThread(new(9, "VPN", "closed", false, []));
            Update(window);
            Require(!Get<Button>(window, "SupportReplyButton").IsEnabled, "Closed tickets cannot be replied to.");
            window.ShowSupportThread(new(9, "VPN", "open", true, []));
            Update(window);
            Require(!Get<Button>(window, "SupportReplyButton").IsEnabled, "Server-blocked replies must stay blocked.");
            Set(window, "supportConfig", new CabinetApi.SupportConfig(false, "profile", null, "support_fixture"));
            Update(window);
            Require(Get<SettingsColumns>(window, "SupportContent").Visibility == Visibility.Collapsed
                && !Get<Button>(window, "SupportNewButton").IsEnabled
                && Get<Button>(window, "SupportContactButton").Visibility == Visibility.Visible, "Contact-only cabinets must not show unsupported ticket controls.");
        }
        Clear(window);
        Require(Get<ItemsControl>(window, "SupportMessages").Items.Count == 0 && Get<Button>(window, "SupportLoginButton").Visibility == Visibility.Visible,
            "Signing out clears conversation data and returns the sign-in action.");
        Console.WriteLine("PASS Support UI: separate tab, replies and files, closed/blocked/contact-only states, draft preservation and sign-out");
    }
    internal static void Clear(MainWindow window)
    {
        CabinetUiFixture.Clear(window);
        typeof(MainWindow).GetMethod("ClearSupport", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        Update(window);
    }
    private static void Update(MainWindow window) => typeof(MainWindow).GetMethod("UpdateSupportControls", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [true]);
    private static void Set(MainWindow window, string name, object? value) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, value);
    private static T Get<T>(MainWindow window, string name) => (T)window.FindName(name);
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); }
}
