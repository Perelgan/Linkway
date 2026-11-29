using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace VPNDesktop;

public partial class MainWindow
{
    private async void PurchaseCabinetClassic(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        var options = await CabinetReadAsync(token => cabinetApi.GetPurchaseOptionsAsync(null, token, lifetime.Token));
        if (options.SalesMode != "classic")
            throw new IOException("Режим покупки изменился. Обновите каталог.");
        var periods = options.Periods?.Where(p => p.IsAvailable && p.PeriodDays > 0).ToArray() ?? [];
        if (periods.Length == 0)
            throw new IOException("Нет доступных сроков подписки.");
        var editor = NewEditor(this, "Настройка подписки");
        var period = SelectField(editor, "Срок", periods.Select(p => new Choice<CabinetApi.ClassicPeriod>(p, p.Label)), periods[0]);
        var traffic = SelectField(editor, "Трафик", Array.Empty<Choice<int>>(), 0);
        var devices = TextField(editor, "Устройств", "1");
        var serversLabel = new TextBlock { Text = "Серверы", Style = (Style)FindResource("Label"), Margin = new Thickness(0, 16, 0, 8) };
        editor.Body.Children.Add(serversLabel);
        var servers = new StackPanel();
        editor.Body.Children.Add(servers);
        CabinetApi.ClassicDevices? limits = null;
        CabinetApi.ClassicServers? serverLimits = null;
        var checks = new List<(CheckBox Box, string Id)>();
        void UpdatePeriod()
        {
            var selected = Read<CabinetApi.ClassicPeriod>(period);
            var config = selected.Traffic ?? options.Traffic;
            var choices = config?.Options?.Where(o => o.IsAvailable).Select(o => new Choice<int>(o.Value, o.Label)).ToArray() ?? [];
            traffic.ItemsSource = choices;
            traffic.SelectedItem = choices.FirstOrDefault(p => p.Value == options.Selection?.TrafficValue) ?? choices.FirstOrDefault();
            traffic.IsEnabled = config?.Selectable == true;
            limits = selected.Devices ?? options.Devices;
            devices.Text = (limits?.Current > 0 ? limits.Current : limits?.Default ?? 1).ToString();
            serverLimits = selected.Servers ?? options.Servers;
            servers.Children.Clear();
            checks.Clear();
            foreach (var server in serverLimits?.Options?.Where(s => s.IsAvailable) ?? [])
            {
                var check = new CheckBox { Content = server.Name, IsChecked = (serverLimits?.Selected ?? serverLimits?.Default ?? []).Contains(server.Uuid), Margin = new Thickness(0, 4, 0, 4) };
                servers.Children.Add(check);
                checks.Add((check, server.Uuid));
            }
        }
        period.SelectionChanged += (_, _) => UpdatePeriod();
        UpdatePeriod();
        var selection = Finish(editor, "Рассчитать стоимость", () =>
        {
            var selected = Read<CabinetApi.ClassicPeriod>(period);
            if (traffic.SelectedItem is not Choice<int> pickedTraffic)
                throw new IOException("Кабинет не вернул доступный объём трафика.");
            if (!int.TryParse(devices.Text, out int count) || count < (limits?.Min ?? 1) || count > (limits?.Max ?? 100))
                throw new IOException($"Укажите число устройств от {limits?.Min ?? 1} до {limits?.Max ?? 100}.");
            string[] pickedServers = checks.Where(c => c.Box.IsChecked == true).Select(c => c.Id).ToArray();
            if (pickedServers.Length < (serverLimits?.Min ?? 0) || serverLimits is { Max: > 0 } && pickedServers.Length > serverLimits.Max)
                throw new IOException("Проверьте количество выбранных серверов.");
            return new CabinetApi.ClassicSelection(selected.Id, selected.PeriodDays, pickedTraffic.Value, pickedServers, count);
        });
        if (selection is null)
            return;
        var preview = await CabinetReadAsync(token => cabinetApi.PreviewClassicAsync(selection, options.SubscriptionId, token, lifetime.Token));
        if (!preview.CanPurchase || preview.TotalPriceKopeks is null or < 0)
            throw new IOException(preview.StatusMessage ?? "Кабинет не разрешил покупку. Проверьте баланс и параметры.");
        if (!ConfirmCabinetAction("Покупка подписки", $"Срок: {selection.PeriodDays} дн.\nТрафик: {(selection.TrafficValue == 0 ? "∞" : selection.TrafficValue)} ГБ\nУстройств: {selection.Devices}\nС баланса: {CabinetApi.Money(preview.TotalPriceKopeks.Value)}", "Купить"))
            return;
        await CabinetMutationAsync("Покупка подписки в конструкторе", token => cabinetApi.PurchaseClassicAsync(selection, options.SubscriptionId, token, lifetime.Token));
        await AfterCabinetMutationAsync("Подписка оформлена.");
    });
}
