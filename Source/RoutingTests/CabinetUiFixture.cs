using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VPNDesktop;

internal static class CabinetUiFixture
{
    internal static void Apply(MainWindow window, bool pending = false)
    {
        Set(window, "cabinetSession", new CabinetSession(CabinetApi.Site.AbsoluteUri, "preview@example.test", "fixture", 101,
            pending ? "Покупка тарифа — требуется проверка" : null));
        Set(window, "cabinetCommerceLoaded", true);
        Set(window, "profilesReadable", true);
        Get<ListBox>(window, "CabinetPlansList").SelectedItem = null;
        window.ShowCabinetPlans(new([
            new(101, "active", "Стандартный", null, DateTimeOffset.UtcNow.AddDays(20), true, false, false, false, 7, 100, 25.5m, 3),
            new(202, "expired", "Семейный", null, DateTimeOffset.UtcNow.AddDays(-2), false, true, false, false, 8, 200, 135, 5),
            new(303, "active", "Суточный", null, DateTimeOffset.UtcNow.AddDays(1), false, false, false, true, 9, 50, 10, 2, true)
        ], true));
        window.ShowCabinetCatalog(new("tariffs", [new(10, "Премиум", "Все доступные страны, ежемесячное обновление трафика.", true,
            [new(30, 30000, "30 дней"), new(90, 81000, "90 дней")], 200, 5)], 120050));
        Get<TextBlock>(window, "CabinetBalanceLabel").Text = CabinetApi.Money(120050);
        Get<ComboBox>(window, "CabinetPaymentMethod").ItemsSource = new[] {
            new CabinetApi.PaymentMethod("platega", "СБП и банковские карты", "Оплата через существующий кабинет.", 10000, 10000000, true,
                [new("sbp", "Система быстрых платежей", 20000), new("card", "Банковская карта")]) };
        Get<ComboBox>(window, "CabinetPaymentMethod").SelectedIndex = 0;
        Get<TextBox>(window, "CabinetTopUpAmount").Text = "500";
        Get<ComboBox>(window, "CabinetPendingPayments").ItemsSource = new[] {
            new CabinetApi.PendingPayment(9, "platega", "СБП", 50000, "Ожидает оплаты", false, true, "https://pay.example/9", DateTimeOffset.UtcNow.AddHours(1)) };
        Get<ComboBox>(window, "CabinetPendingPayments").SelectedIndex = 0;
        Get<ItemsControl>(window, "CabinetTransactions").ItemsSource = new[] {
            new CabinetApi.Transaction(1, "topup", 120050, "Пополнение кошелька", true, DateTimeOffset.UtcNow) };
        Update(window);
    }

    internal static void Verify(MainWindow window)
    {
        foreach (bool light in new[] { false, true })
        {
            window.ApplyTheme(light);
            Apply(window);
            Get<RadioButton>(window, "CabinetNav").IsChecked = true;
            var plans = Get<ListBox>(window, "CabinetPlansList");
            Require(plans.Items.Count == 3 && plans.SelectedItem is CabinetApi.Plan { Id: 101 }, "All subscriptions must be visible, and the saved subscription selected.");
            Require(Get<Button>(window, "CabinetUsePlanButton").IsEnabled && Get<Button>(window, "CabinetPurchaseButton").IsEnabled,
                "Active subscriptions and available catalog items must be actionable.");
            Require(Get<Button>(window, "CabinetAddTariffButton").IsEnabled
                && window.FindName("CabinetSwitchButton") is null
                && !PlanToggle(window, 101).IsChecked!.Value && PlanToggle(window, 101).IsEnabled,
                "Adding a tariff uses the plus button; each tariff has its own autopay switch.");
            var selectedPlan = (CabinetApi.Plan)plans.SelectedItem;
            window.ShowCabinetPlans(new(plans.Items.Cast<CabinetApi.Plan>().Select(p =>
                p.Id == selectedPlan.Id ? p with { AutopayEnabled = true } : p).ToArray()));
            Require(PlanToggle(window, 101).IsChecked == true && PlanToggle(window, 202).IsChecked == false,
                "Each row reflects only its own subscription's autopay state.");
            plans.SelectedIndex = 1;
            Require(!Get<Button>(window, "CabinetUsePlanButton").IsEnabled && Get<Button>(window, "CabinetRenewButton").IsEnabled,
                "An expired subscription can be renewed but cannot be selected for VPN.");
            plans.SelectedIndex = 2;
            Require(Get<Button>(window, "CabinetPauseButton").Visibility == Visibility.Visible
                && Equals(Get<Button>(window, "CabinetPauseButton").Content, "Возобновить…")
                && !Get<Button>(window, "CabinetRenewButton").IsEnabled && !PlanToggle(window, 303).IsEnabled,
                "Paused daily subscriptions offer resume instead of periodic renewal or balance autopay.");
            Apply(window, pending: true);
            Require(!Get<Button>(window, "CabinetPurchaseButton").IsEnabled && !Get<Button>(window, "CabinetTopUpButton").IsEnabled
                && Get<Button>(window, "CabinetCheckPaymentButton").IsEnabled
                && Get<Button>(window, "CabinetReviewOperationButton").Visibility == Visibility.Visible
                && !PlanToggle(window, 101).IsEnabled,
                "Unconfirmed operations block new charges but allow checking existing payments.");
            var layout = (FrameworkElement)window.Content;
            layout.Measure(new Size(790, 765));
            layout.Arrange(new Rect(0, 0, 790, 765));
            layout.UpdateLayout();
        }
        Clear(window);
        Console.WriteLine("PASS Cabinet controls: active/expired/paused states, pending-charge protection and both themes");
    }

    internal static void Clear(MainWindow window)
    {
        Set(window, "cabinetSession", null);
        Set(window, "profilesReadable", false);
        typeof(MainWindow).GetMethod("ClearCabinetCommerce", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        Update(window);
    }
    private static void Update(MainWindow window) => typeof(MainWindow).GetMethod("UpdateCabinetControls", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [true, false]);
    private static CheckBox PlanToggle(MainWindow window, long id)
    {
        var layout = (FrameworkElement)window.Content;
        layout.Measure(new Size(1120, 765));
        layout.Arrange(new Rect(0, 0, 1120, 765));
        layout.UpdateLayout();
        var list = Get<ListBox>(window, "CabinetPlansList");
        var plan = list.Items.Cast<CabinetApi.Plan>().Single(p => p.Id == id);
        list.ScrollIntoView(plan);
        list.UpdateLayout();
        var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(plan);
        return FindToggle(row) ?? throw new InvalidOperationException("The tariff row is missing its autopay switch.");
    }
    private static CheckBox? FindToggle(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is CheckBox { Name: "PlanAutopayToggle" } toggle) return toggle;
            if (FindToggle(child) is { } nested) return nested;
        }
        return null;
    }
    private static void Set(MainWindow window, string name, object? value) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(window, value);
    private static T Get<T>(MainWindow window, string name) => (T)window.FindName(name);
    private static void Require(bool condition, string text)
    {
        if (!condition) throw new InvalidOperationException(text);
    }
}
