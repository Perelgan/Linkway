using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Mail;
using System.Windows;
using System.Windows.Controls;

namespace VPNDesktop;

public partial class MainWindow
{
    private CabinetApi.Plan[] cabinetPlans = [];
    private bool cabinetMultiTariff, cabinetCommerceLoaded;
    private long? cabinetBalance;
    private DateTimeOffset nextCabinetPaymentRefresh;
    private CabinetApi.Plan? CabinetSelectedPlan => CabinetPlansList?.SelectedItem as CabinetApi.Plan;
    private bool CabinetMutationAllowed => cabinetSession is { PendingOperation: null };

    private void SaveCabinetSession(CabinetSession value)
    {
        value.Save();
        cabinetSession = value;
    }

    private async Task<T> CabinetReadAsync<T>(Func<string, Task<T>> read)
    {
        if (cabinetSession is not { } saved)
            throw new IOException("Войдите в аккаунт.");
        cabinetAccessToken ??= await RefreshCabinetTokenAsync(cabinetApi, saved);
        try { return await read(cabinetAccessToken); }
        catch (CabinetApiException error) when (error.Status == HttpStatusCode.Unauthorized)
        {
            cabinetAccessToken = await RefreshCabinetTokenAsync(cabinetApi, cabinetSession!);
            return await read(cabinetAccessToken);
        }
    }

    // Refresh before writing. A POST/PATCH is sent once, including after a timeout or 401.
    // The encrypted journal survives an app restart until the user reviews the outcome.
    private async Task<T> CabinetMutationAsync<T>(string description, Func<string, Task<T>> write)
    {
        if (!CabinetMutationAllowed)
            throw new IOException("Сначала проверьте результат предыдущей операции в аккаунте.");
        return await CabinetOperation.ExecuteAsync(description, async () =>
        {
            cabinetAccessToken = await RefreshCabinetTokenAsync(cabinetApi, cabinetSession!);
            return cabinetAccessToken;
        }, write, pending => SaveCabinetSession(cabinetSession! with { PendingOperation = pending }));
    }

    private void UpdateCabinetCommerceControls(bool idle, bool signedIn)
    {
        // SelectionChanged can run while XAML is still being initialized.
        if (CabinetPurchaseButton is null || CabinetPendingPayments is null)
            return;
        var plan = CabinetSelectedPlan;
        bool writable = idle && signedIn && CabinetMutationAllowed;
        CabinetWalletRefresh.IsEnabled = CabinetCatalogRefresh.IsEnabled = idle && signedIn;
        CabinetTopUpForm.IsEnabled = writable;
        CabinetTopUpButton.IsEnabled = writable && CabinetPaymentMethod.SelectedItem is CabinetApi.PaymentMethod;
        CabinetPlansList.IsEnabled = idle && signedIn;
        CabinetUsePlanButton.IsEnabled = idle && signedIn && profilesReadable && !backgroundUnavailable && plan?.CanConnect == true;
        CabinetRenewButton.IsEnabled = writable && plan is { IsDaily: false, RequiresTariffSelection: false };
        CabinetAutopayButton.IsEnabled = writable && plan is { IsDaily: false, IsTrial: false, RequiresTariffSelection: false };
        CabinetAutopayButton.Content = plan?.AutopayEnabled == true ? "Автопродление включено…" : "Автопродление…";
        CabinetPauseButton.Visibility = plan?.IsDaily == true ? Visibility.Visible : Visibility.Collapsed;
        CabinetPauseButton.IsEnabled = writable && plan?.IsDaily == true;
        CabinetPauseButton.Content = plan?.IsDailyPaused == true ? "Возобновить…" : "Приостановить…";
        CabinetSwitchButton.IsEnabled = writable && plan is not null;
        CabinetPurchaseForm.IsEnabled = writable;
        CabinetClassicPurchaseButton.IsEnabled = writable;
        CabinetPurchaseButton.IsEnabled = writable && CabinetTariffBox.SelectedItem is CabinetApi.Tariff { IsAvailable: true, IsPurchased: false };
        CabinetPendingPayments.IsEnabled = idle && signedIn;
        var payment = CabinetPendingPayments.SelectedItem as CabinetApi.PendingPayment;
        CabinetOpenPaymentButton.IsEnabled = idle && signedIn && payment is { IsPaid: false, PaymentUrl: not null };
        CabinetCheckPaymentButton.IsEnabled = idle && signedIn && payment?.IsCheckable == true;
        CabinetLastPaymentButton.Visibility = signedIn && cabinetSession?.LastPaymentUrl is not null ? Visibility.Visible : Visibility.Collapsed;
        CabinetLastPaymentButton.IsEnabled = idle && signedIn;
        string? pending = cabinetSession?.PendingOperation;
        CabinetPendingOperation.Text = pending is null ? "" : $"Требует проверки: {pending}. Сверьте результат перед следующей операцией.";
        CabinetPendingOperation.Visibility = pending is null ? Visibility.Collapsed : Visibility.Visible;
        CabinetReviewOperationButton.Visibility = pending is null ? Visibility.Collapsed : Visibility.Visible;
        CabinetReviewOperationButton.IsEnabled = idle && signedIn;
        CabinetConnectionChoice.Text = cabinetSession?.SelectedPlanId is { } selected
            ? $"Для подключения: {cabinetPlans.FirstOrDefault(p => p.Id == selected)?.Title ?? $"подписка №{selected}"}."
            : "Выберите подписку для подключения. При работающем VPN переключение потребует переподключения.";
    }

    internal void ShowCabinetPlans(CabinetApi.PlanList list)
    {
        long? selected = CabinetSelectedPlan?.Id ?? cabinetSession?.SelectedPlanId;
        cabinetPlans = list.Subscriptions.Where(p => p.Id > 0).DistinctBy(p => p.Id).ToArray();
        cabinetMultiTariff = list.MultiTariffEnabled;
        CabinetPlansList.ItemsSource = cabinetPlans;
        CabinetPlansList.SelectedItem = cabinetPlans.FirstOrDefault(p => p.Id == selected) ?? cabinetPlans.FirstOrDefault();
        CabinetSubscriptionsNote.Text = cabinetPlans.Length == 0 ? "В аккаунте пока нет подписок. Выберите тариф в каталоге."
            : "Здесь показаны все подписки, включая истёкшие и приостановленные.";
    }

    private void ClearCabinetCommerce()
    {
        cabinetPlans = [];
        cabinetBalance = null;
        cabinetCommerceLoaded = false;
        CabinetPlansList.ItemsSource = CabinetTariffBox.ItemsSource = CabinetPaymentMethod.ItemsSource = null;
        CabinetPendingPayments.ItemsSource = CabinetTransactions.ItemsSource = null;
        CabinetBalanceLabel.Text = "Войдите в аккаунт";
        CabinetWalletStatus.Text = "";
        CabinetCatalogStatus.Text = "Войдите в аккаунт, чтобы увидеть доступные тарифы.";
        CabinetPaymentEmail.Clear();
        CabinetPaymentPhone.Clear();
        CabinetTopUpAmount.Clear();
        CabinetClassicPurchaseButton.Visibility = Visibility.Collapsed;
    }

    private async void LoadCabinetCommerceOnOpen()
    {
        if (cabinetSession is not null && !cabinetCommerceLoaded && !busy && !closing)
            await RunCabinetAsync(LoadCabinetCommerceAsync);
    }

    private async void RefreshCabinetPaymentOnActivate(object? sender, EventArgs e)
    {
        if (cabinetSession?.LastPaymentUrl is null || busy || closing || DateTimeOffset.UtcNow < nextCabinetPaymentRefresh)
            return;
        nextCabinetPaymentRefresh = DateTimeOffset.UtcNow.AddSeconds(15);
        await RunCabinetAsync(() => SyncCabinetAsync(refreshAccount: true));
    }

    private async Task LoadCabinetCommerceAsync()
    {
        await LoadCabinetWalletAsync();
        try { await LoadCabinetCatalogAsync(); }
        catch (Exception error) when (error is IOException || error is CabinetApiException { Status: not HttpStatusCode.Unauthorized })
        {
            CabinetCatalogStatus.Text = error.Message;
            CabinetTariffBox.ItemsSource = null;
        }
        cabinetCommerceLoaded = true;
    }

    private async void RefreshCabinetWallet(object sender, RoutedEventArgs e) => await RunCabinetAsync(LoadCabinetWalletAsync);
    private async Task LoadCabinetWalletAsync()
    {
        CabinetWalletStatus.Text = "Обновляем кошелёк…";
        cabinetBalance = null;
        CabinetBalanceLabel.Text = "Обновление…";
        try { cabinetBalance = await CabinetReadAsync(token => cabinetApi.GetBalanceAsync(token, lifetime.Token)); }
        catch (Exception error) when (OptionalCabinetFailure(error))
        {
            CabinetBalanceLabel.Text = "Баланс недоступен";
            CabinetWalletStatus.Text = error.Message;
            CabinetPaymentMethod.ItemsSource = null;
            throw;
        }
        CabinetBalanceLabel.Text = CabinetApi.Money(cabinetBalance.Value);
        var errors = new List<string>();
        try
        {
            string? method = (CabinetPaymentMethod.SelectedItem as CabinetApi.PaymentMethod)?.Id;
            string? option = (CabinetPaymentOption.SelectedItem as CabinetApi.PaymentOption)?.Id;
            var methods = await CabinetReadAsync(token => cabinetApi.GetPaymentMethodsAsync(token, lifetime.Token));
            CabinetPaymentMethod.ItemsSource = methods.Where(m => m.IsAvailable).ToArray();
            CabinetPaymentMethod.SelectedItem = CabinetPaymentMethod.Items.OfType<CabinetApi.PaymentMethod>().FirstOrDefault(m => m.Id == method)
                ?? CabinetPaymentMethod.Items.OfType<CabinetApi.PaymentMethod>().FirstOrDefault();
            if (option is not null)
                CabinetPaymentOption.SelectedItem = CabinetPaymentOption.Items.OfType<CabinetApi.PaymentOption>().FirstOrDefault(o => o.Id == option)
                    ?? CabinetPaymentOption.SelectedItem;
            if (CabinetPaymentMethod.Items.Count == 0)
                errors.Add("В кабинете нет доступных способов оплаты.");
        }
        catch (Exception error) when (OptionalCabinetFailure(error))
        {
            CabinetPaymentMethod.ItemsSource = null;
            errors.Add("Способы оплаты: " + error.Message);
        }
        try
        {
            var old = CabinetPendingPayments.SelectedItem as CabinetApi.PendingPayment;
            var payments = await CabinetReadAsync(token => cabinetApi.GetPendingPaymentsAsync(token, lifetime.Token));
            CabinetPendingPayments.ItemsSource = payments.Items ?? [];
            CabinetPendingPayments.SelectedItem = payments.Items?.FirstOrDefault(p => p.Id == old?.Id && p.Method == old.Method)
                ?? payments.Items?.FirstOrDefault(p => !p.IsPaid) ?? payments.Items?.FirstOrDefault();
            if (cabinetSession?.LastPaymentUrl is { } lastUrl && payments.Items?.Any(p => p.PaymentUrl == lastUrl
                    && (p.IsPaid || p.ExpiresAt < DateTimeOffset.UtcNow)) == true)
                SaveCabinetSession(cabinetSession with { LastPaymentUrl = null });
        }
        catch (Exception error) when (OptionalCabinetFailure(error))
        {
            CabinetPendingPayments.ItemsSource = null;
            errors.Add("Платежи: " + error.Message);
        }
        try
        {
            var history = await CabinetReadAsync(token => cabinetApi.GetTransactionsAsync(token, lifetime.Token));
            CabinetTransactions.ItemsSource = history.Items ?? [];
        }
        catch (Exception error) when (OptionalCabinetFailure(error))
        {
            CabinetTransactions.ItemsSource = null;
            errors.Add("История: " + error.Message);
        }
        CabinetWalletStatus.Text = string.Join("\n", errors);
    }

    private static bool OptionalCabinetFailure(Exception error) => error is IOException
        || error is CabinetApiException { Status: not HttpStatusCode.Unauthorized };

    private async void RefreshCabinetCatalog(object sender, RoutedEventArgs e) => await RunCabinetAsync(LoadCabinetCatalogAsync);
    private async Task LoadCabinetCatalogAsync()
    {
        CabinetCatalogStatus.Text = "Загружаем тарифы…";
        try
        {
            var options = await CabinetReadAsync(token => cabinetApi.GetPurchaseOptionsAsync(null, token, lifetime.Token));
            ShowCabinetCatalog(options);
        }
        catch (Exception error) when (OptionalCabinetFailure(error))
        {
            CabinetTariffBox.ItemsSource = null;
            CabinetClassicPurchaseButton.Visibility = Visibility.Collapsed;
            CabinetCatalogStatus.Text = error.Message;
            throw;
        }
    }

    internal void ShowCabinetCatalog(CabinetApi.PurchaseOptions options)
    {
        long? tariff = (CabinetTariffBox.SelectedItem as CabinetApi.Tariff)?.Id;
        int? days = (CabinetPeriodBox.SelectedItem as CabinetApi.Period)?.Days;
        var tariffs = options.Tariffs?.Where(t => t.Id > 0 && t.IsAvailable).ToArray() ?? [];
        CabinetTariffBox.ItemsSource = tariffs;
        CabinetTariffBox.SelectedItem = tariffs.FirstOrDefault(t => t.Id == tariff)
            ?? tariffs.FirstOrDefault(t => !t.IsPurchased) ?? tariffs.FirstOrDefault();
        if (days is { } period)
            CabinetPeriodBox.SelectedItem = CabinetPeriodBox.Items.OfType<CabinetApi.Period>().FirstOrDefault(p => p.Days == period)
                ?? CabinetPeriodBox.SelectedItem;
        CabinetCatalogStatus.Text = options.SalesMode == "classic"
            ? "Кабинет использует конструктор подписки. Настройте её по кнопке ниже."
            : tariffs.Length == 0 ? "Нет доступных тарифов для покупки."
            : "Выберите тариф и срок. Перед покупкой приложение покажет сумму списания.";
        CabinetClassicPurchaseButton.Visibility = options.SalesMode == "classic" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CabinetPlanChanged(object sender, SelectionChangedEventArgs e) => UpdateCabinetCommerceControls(!busy && !closing, cabinetSession is not null);
    private void CabinetPendingPaymentChanged(object sender, SelectionChangedEventArgs e) => UpdateCabinetCommerceControls(!busy && !closing, cabinetSession is not null);
    private void CabinetPaymentMethodChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CabinetPaymentOption is null)
            return;
        var method = CabinetPaymentMethod.SelectedItem as CabinetApi.PaymentMethod;
        CabinetPaymentOption.ItemsSource = method?.Options ?? [];
        CabinetPaymentOption.SelectedIndex = CabinetPaymentOption.Items.Count > 0 ? 0 : -1;
        CabinetPaymentOption.Visibility = CabinetPaymentOption.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CabinetPaymentEmailForm.Visibility = method?.Id == "antilopay" ? Visibility.Visible : Visibility.Collapsed;
        UpdateCabinetPaymentLimits();
        UpdateCabinetCommerceControls(!busy && !closing, cabinetSession is not null);
    }
    private void CabinetPaymentOptionChanged(object sender, SelectionChangedEventArgs e) => UpdateCabinetPaymentLimits();
    private void UpdateCabinetPaymentLimits()
    {
        if (CabinetPaymentLimits is null || CabinetPaymentPhoneForm is null)
            return;
        var method = CabinetPaymentMethod.SelectedItem as CabinetApi.PaymentMethod;
        var option = CabinetPaymentOption.SelectedItem as CabinetApi.PaymentOption;
        CabinetPaymentLimits.Text = method is null ? "Способы оплаты не загружены." :
            $"От {CabinetApi.Money(Math.Max(method.MinAmountKopeks, option?.MinAmountKopeks ?? 0))}"
            + (method.MaxAmountKopeks > 0 ? $" до {CabinetApi.Money(method.MaxAmountKopeks)}" : "")
            + (method.Description is { Length: > 0 } description ? "\n" + description : "");
        CabinetPaymentPhoneForm.Visibility = method?.Id == "payhot" && option?.Id == "sberpay" ? Visibility.Visible : Visibility.Collapsed;
    }
    private void CabinetTariffChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CabinetPeriodBox is null)
            return;
        var tariff = CabinetTariffBox.SelectedItem as CabinetApi.Tariff;
        CabinetPeriodBox.ItemsSource = tariff?.AvailablePeriods ?? [];
        CabinetPeriodBox.SelectedIndex = CabinetPeriodBox.Items.Count > 0 ? 0 : -1;
        CabinetTariffDescription.Text = tariff?.Summary ?? "";
        CabinetCustomTrafficForm.Visibility = tariff?.CustomTrafficEnabled == true ? Visibility.Visible : Visibility.Collapsed;
        CabinetCustomTrafficLabel.Text = tariff is null ? "" : $"Трафик: {tariff.MinTrafficGb}–{tariff.MaxTrafficGb} ГБ · {CabinetApi.Money(tariff.TrafficPricePerGbKopeks)} / ГБ";
        CabinetCustomTraffic.Text = tariff?.MinTrafficGb.ToString(CultureInfo.InvariantCulture) ?? "";
        UpdateCabinetCommerceControls(!busy && !closing, cabinetSession is not null);
    }

    private sealed record CabinetConfirmation;
    private bool ConfirmCabinetAction(string title, string text, string caption = "Подтвердить")
    {
        var editor = NewEditor(this, title);
        editor.Body.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        return Finish(editor, caption, () => new CabinetConfirmation()) is not null;
    }

    private async void TopUpCabinetWallet(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        if (CabinetPaymentMethod.SelectedItem is not CabinetApi.PaymentMethod method)
            throw new IOException("Выберите способ оплаты.");
        var option = CabinetPaymentOption.SelectedItem as CabinetApi.PaymentOption;
        long amount = CabinetApi.ParseAmount(CabinetTopUpAmount.Text);
        CabinetApi.ValidateTopUp(amount, method, option);
        string? email = null, phone = null;
        if (CabinetPaymentEmailForm.Visibility == Visibility.Visible)
        {
            if (!MailAddress.TryCreate(CabinetPaymentEmail.Text.Trim(), out var address) || address.DisplayName.Length > 0)
                throw new IOException("Введите email для чека.");
            email = address.Address;
        }
        if (CabinetPaymentPhoneForm.Visibility == Visibility.Visible)
        {
            phone = CabinetPaymentPhone.Text.Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(phone, @"\A\+7[0-9]{10}\z"))
                throw new IOException("Введите телефон банка в формате +7XXXXXXXXXX.");
        }
        if (!ConfirmCabinetAction("Пополнение кошелька", $"Аккаунт: {cabinetSession?.Account}\nСумма: {CabinetApi.Money(amount)}\nСпособ: {method.Name} {option?.Name}\n\nПлатёж будет создан в кабинете, страница оплаты откроется в браузере.", "Создать платёж"))
            return;
        var result = await CabinetMutationAsync($"Пополнение на {CabinetApi.Money(amount)}", async token =>
        {
            var payment = await cabinetApi.CreateTopUpAsync(amount, method, option, email, phone, token, lifetime.Token);
            // Retain the URL before clearing the operation journal or launching the browser.
            var address = CabinetApi.PaymentAddress(payment.PaymentUrl);
            SaveCabinetSession(cabinetSession! with { LastPaymentUrl = address.AbsoluteUri });
            return payment;
        });
        try { OpenPaymentAddress(CabinetApi.PaymentAddress(result.PaymentUrl)); }
        catch (Win32Exception)
        {
            SetCabinetStatus("Платёж создан, но браузер не открылся. Используйте кнопку «Открыть созданный платёж».");
            await LoadCabinetWalletAsync();
            return;
        }
        CabinetPaymentsSection.IsExpanded = true;
        SetCabinetStatus("Платёж создан. Завершите оплату в браузере; кнопка «Проверить платёж» находится в «Последних платежах».");
        await LoadCabinetWalletAsync();
    });

    private static void OpenPaymentAddress(Uri uri) => Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    private async void OpenCabinetPayment(object sender, RoutedEventArgs e) => await RunCabinetAsync(() =>
    {
        OpenPaymentAddress(CabinetApi.PaymentAddress((CabinetPendingPayments.SelectedItem as CabinetApi.PendingPayment)?.PaymentUrl));
        return Task.CompletedTask;
    });
    private async void OpenLastCabinetPayment(object sender, RoutedEventArgs e) => await RunCabinetAsync(() =>
    {
        OpenPaymentAddress(CabinetApi.PaymentAddress(cabinetSession?.LastPaymentUrl));
        return Task.CompletedTask;
    });
    private async void CheckCabinetPayment(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        if (CabinetPendingPayments.SelectedItem is not CabinetApi.PendingPayment { IsCheckable: true } payment)
            return;
        // This endpoint checks an existing payment; it never creates a payment or retries a purchase.
        string token = await RefreshCabinetTokenAsync(cabinetApi, cabinetSession!);
        cabinetAccessToken = token;
        var result = await cabinetApi.CheckPaymentAsync(payment, token, lifetime.Token);
        if (result.Payment?.IsPaid == true)
            SaveCabinetSession(cabinetSession! with { LastPaymentUrl = null });
        await SyncCabinetAsync(refreshAccount: true);
        SetCabinetStatus(result.Payment?.IsPaid == true ? "Платёж подтверждён, баланс и подписки обновлены."
            : result.Message ?? "Кабинет пока не подтвердил оплату.");
    });

    private async void UseCabinetPlan(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        if (CabinetSelectedPlan is not { CanConnect: true } plan || cabinetSession is null)
            throw new IOException("Выберите активную подписку.");
        bool reconnect = session is not null;
        if (reconnect && activeServer?.Source.CabinetPlanId == plan.Id)
        {
            SaveCabinetSession(cabinetSession with { SelectedPlanId = plan.Id });
            ConnectionNav.IsChecked = true;
            return;
        }
        if (reconnect && !ConfirmCabinetAction("Переключить подписку", $"Отключить текущий VPN и подключиться через «{plan.Title}»?", "Переключить"))
            return;
        if (profiles.All(p => p.CabinetPlanId != plan.Id))
            await SyncCabinetAsync();
        var source = profiles.FirstOrDefault(p => p.CabinetPlanId == plan.Id && p.Nodes.Any(n => n.IsServer))
            ?? throw new IOException("Серверы этой подписки не загрузились. Обновите подписки и проверьте доступ устройства в кабинете.");
        if (reconnect)
            await StopAsync();
        SaveCabinetSession(cabinetSession! with { SelectedPlanId = plan.Id });
        ShowProfiles(source.Id, preferSelected: true);
        ConnectionNav.IsChecked = true;
        if (reconnect)
            await ConnectSelectedAsync();
        else
            SetCabinetStatus($"Выбрана «{plan.Title}». Нажмите кнопку подключения.");
    });

    private async Task AfterCabinetMutationAsync(string message)
    {
        try { await SyncCabinetAsync(refreshAccount: true); }
        catch (Exception error) when (OptionalCabinetFailure(error))
        {
            SetCabinetStatus(message + " Не удалось обновить аккаунт: " + error.Message);
            return;
        }
        SetCabinetStatus(message);
    }

    private async void PurchaseCabinetTariff(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        if (CabinetTariffBox.SelectedItem is not CabinetApi.Tariff { IsAvailable: true, IsPurchased: false } tariff
            || CabinetPeriodBox.SelectedItem is not CabinetApi.Period period)
            throw new IOException("Выберите тариф и срок.");
        int? traffic = null;
        if (tariff.CustomTrafficEnabled)
        {
            if (!int.TryParse(CabinetCustomTraffic.Text, out int gb) || gb < tariff.MinTrafficGb || gb > tariff.MaxTrafficGb)
                throw new IOException($"Введите трафик от {tariff.MinTrafficGb} до {tariff.MaxTrafficGb} ГБ.");
            traffic = gb;
        }
        // Re-read prices just before confirmation, rather than use a catalog left open for hours.
        var latest = await CabinetReadAsync(token => cabinetApi.GetPurchaseOptionsAsync(null, token, lifetime.Token));
        tariff = latest.Tariffs?.FirstOrDefault(t => t.Id == tariff.Id && t.IsAvailable && !t.IsPurchased)
            ?? throw new IOException("Тариф больше недоступен. Обновите каталог.");
        period = tariff.AvailablePeriods.FirstOrDefault(p => p.Days == period.Days)
            ?? throw new IOException("Этот срок больше недоступен. Обновите каталог.");
        var quote = await CabinetReadAsync(token => cabinetApi.PreviewTariffAsync(tariff, period.Days, traffic, token, lifetime.Token));
        if (traffic is not null && quote is null)
            throw new IOException("Этот кабинет не предоставляет точный расчёт произвольного трафика приложению. Выберите тариф с фиксированным трафиком или оформите этот вариант в веб-кабинете.");
        long price = quote?.TotalKopeks ?? period.PriceKopeks!.Value;
        await CheckCabinetBalanceAsync(price);
        if (!ConfirmCabinetAction("Покупка тарифа", $"Аккаунт: {cabinetSession?.Account}\nТариф: {tariff.Name}\nСрок: {period.Label ?? $"{period.Days} дн."}\n"
            + (traffic is { } chosen ? $"Трафик: {chosen} ГБ\n" : "")
            + $"С баланса: {CabinetApi.Money(price)}"
            + (tariff.IsDaily ? "\nСуточный тариф автоматически списывает оплату каждый день, пока не приостановлен." : ""), "Купить"))
            return;
        await CabinetMutationAsync($"Покупка «{tariff.Name}» за {CabinetApi.Money(price)}", token =>
            cabinetApi.PurchaseTariffAsync(tariff.Id, period.Days, traffic, null, Guid.NewGuid(), token, lifetime.Token, quote, tariff.DeviceLimit));
        await AfterCabinetMutationAsync("Тариф куплен. Выберите подписку для подключения.");
    });

    private async Task CheckCabinetBalanceAsync(long price)
    {
        cabinetBalance = await CabinetReadAsync(token => cabinetApi.GetBalanceAsync(token, lifetime.Token));
        CabinetBalanceLabel.Text = CabinetApi.Money(cabinetBalance.Value);
        if (price < 0)
            throw new IOException("Кабинет вернул некорректную цену.");
        if (cabinetBalance < price)
            throw new IOException($"Недостаточно средств. Пополните кошелёк на {CabinetApi.Money(price - cabinetBalance.Value)}.");
    }

    private async void RenewCabinetPlan(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        if (CabinetSelectedPlan is not { IsDaily: false } plan)
            return;
        plan = await CabinetReadAsync(token => cabinetApi.GetPlanAsync(plan.Id, token, lifetime.Token));
        var options = await CabinetReadAsync(token => cabinetApi.GetRenewalsAsync(plan.Id, token, lifetime.Token));
        var periods = options.Where(p => p.PeriodDays > 0 && p.PriceKopeks is >= 0).Select(p => p.ToPeriod()).ToArray();
        if (periods.Length == 0)
            throw new IOException("Для этой подписки кабинет не предлагает продление. Проверьте её состояние или выберите тариф в каталоге.");
        var editor = NewEditor(this, "Продление подписки");
        editor.Body.Children.Add(new TextBlock { Text = plan.Title, TextWrapping = TextWrapping.Wrap });
        var field = SelectField(editor, "Срок и сумма списания", periods.Select(p => new Choice<CabinetApi.Period>(p, p.Display)), periods[0]);
        var selected = Finish(editor, "Далее", () => Read<CabinetApi.Period>(field));
        if (selected is null)
            return;
        await CheckCabinetBalanceAsync(selected.PriceKopeks!.Value);
        if (!ConfirmCabinetAction("Продлить подписку", $"{plan.Title}\nСрок: {selected.Days} дн.\nС баланса: {CabinetApi.Money(selected.PriceKopeks.Value)}", "Продлить"))
            return;
        await CabinetMutationAsync($"Продление «{plan.Title}» на {selected.Days} дн.", token =>
            cabinetApi.RenewAsync(plan, selected.Days, Guid.NewGuid(), token, lifetime.Token));
        await AfterCabinetMutationAsync("Подписка продлена.");
    });

    private async void ChangeCabinetAutopay(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        if (CabinetSelectedPlan is not { } plan)
            return;
        plan = await CabinetReadAsync(token => cabinetApi.GetPlanAsync(plan.Id, token, lifetime.Token));
        bool enabled = !plan.AutopayEnabled;
        var editor = NewEditor(this, "Автопродление с баланса");
        editor.Body.Children.Add(new TextBlock { Text = $"{plan.Title}\n\n" + (enabled
            ? "Кабинет будет автоматически продлевать подписку за средства кошелька. Это может заменить настроенную в кабинете автооплату через банк."
            : "Отключить автоматическое продление за средства кошелька?"), TextWrapping = TextWrapping.Wrap });
        var before = TextField(editor, "За сколько дней до окончания (1–30)", Math.Clamp(plan.AutopayDaysBefore, 1, 30).ToString());
        before.IsEnabled = enabled;
        var result = Finish(editor, enabled ? "Включить" : "Отключить", () =>
        {
            if (!int.TryParse(before.Text, out int days) || days is < 1 or > 30)
                throw new IOException("Укажите от 1 до 30 дней.");
            return new Choice<int>(days, "");
        });
        if (result is null)
            return;
        await CabinetMutationAsync($"Автопродление «{plan.Title}»", token =>
            cabinetApi.SetAutopayAsync(plan.Id, enabled, result.Value, token, lifetime.Token));
        await AfterCabinetMutationAsync(enabled ? "Автопродление с баланса включено." : "Автопродление с баланса отключено.");
    });

    private async void PauseCabinetPlan(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        if (CabinetSelectedPlan is not { IsDaily: true } plan)
            return;
        plan = await CabinetReadAsync(token => cabinetApi.GetPlanAsync(plan.Id, token, lifetime.Token));
        if (!plan.IsDaily)
            throw new IOException("Тип подписки изменился. Обновите список.");
        string action = plan.IsDailyPaused ? "Возобновить" : "Приостановить";
        if (!ConfirmCabinetAction(action + " подписку", $"{plan.Title}\n\n" + (plan.IsDailyPaused
            ? $"Стоимость суток: {(plan.DailyPriceKopeks is { } daily ? CabinetApi.Money(daily) : "по условиям тарифа в кабинете")}. Возобновление может сразу списать эту сумму с кошелька. Дальнейшие списания выполняет кабинет ежедневно."
            : "Подписка будет поставлена на паузу. Подключение через неё станет недоступно."), action))
            return;
        await CabinetMutationAsync($"{action} «{plan.Title}»", token => cabinetApi.SetPausedAsync(plan.Id, !plan.IsDailyPaused, token, lifetime.Token));
        await AfterCabinetMutationAsync(plan.IsDailyPaused ? "Подписка возобновлена." : "Подписка приостановлена.");
    });

    private async void SwitchCabinetTariff(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        if (CabinetSelectedPlan is not { } plan)
            return;
        var options = await CabinetReadAsync(token => cabinetApi.GetPurchaseOptionsAsync(plan.Id, token, lifetime.Token));
        var tariffs = options.Tariffs?.Where(t => t.Id != plan.TariffId && t.IsAvailable && (!cabinetMultiTariff || !t.IsPurchased)).ToArray() ?? [];
        if (tariffs.Length == 0)
            throw new IOException("Кабинет не предлагает другие тарифы для этой подписки.");
        var editor = NewEditor(this, "Смена тарифа");
        editor.Body.Children.Add(new TextBlock { Text = plan.Title, TextWrapping = TextWrapping.Wrap });
        var field = SelectField(editor, "Новый тариф", tariffs.Select(t => new Choice<CabinetApi.Tariff>(t, t.Name)), tariffs[0]);
        var selected = Finish(editor, "Рассчитать стоимость", () => Read<CabinetApi.Tariff>(field));
        if (selected is null)
            return;
        var preview = await CabinetReadAsync(token => cabinetApi.PreviewSwitchAsync(plan.Id, selected.Id, token, lifetime.Token));
        if (!preview.CanSwitch || !preview.HasEnoughBalance || preview.UpgradeCostKopeks is null or < 0 || preview.NewTariffId != selected.Id)
            throw new IOException("Кабинет не разрешил смену тарифа. Проверьте баланс и состояние подписки.");
        if (!ConfirmCabinetAction("Подтвердить смену тарифа", $"{plan.Title}\nНовый тариф: {preview.NewTariffName ?? selected.Name}\nС баланса: {CabinetApi.Money(preview.UpgradeCostKopeks.Value)}", "Сменить тариф"))
            return;
        await CabinetMutationAsync($"Смена тарифа подписки №{plan.Id}", token => cabinetApi.SwitchTariffAsync(plan.Id, selected.Id, token, lifetime.Token));
        await AfterCabinetMutationAsync("Тариф подписки изменён.");
    });

    private async void ReviewCabinetOperation(object sender, RoutedEventArgs e) => await RunCabinetAsync(async () =>
    {
        if (cabinetSession?.PendingOperation is not { } pending)
            return;
        await SyncCabinetAsync(refreshAccount: true);
        var summary = string.Join("\n", cabinetPlans.Select(p => p.Title + " · " + p.StateLabel + (p.EndDate is { } date ? $" · до {date.LocalDateTime:dd.MM.yyyy HH:mm}" : "")));
        if (ConfirmCabinetAction("Проверка результата", $"Операция: {pending}\nТекущий баланс: {(cabinetBalance is { } balance ? CabinetApi.Money(balance) : "не получен")}\n\n{summary}\n\nСверьте также историю кошелька и созданные платежи. Если операция ещё обрабатывается или результат неясен, нажмите «Отмена» и проверьте кабинет позже.\n\nРезультат проверен, разрешить следующие операции?", "Результат проверен"))
        {
            SaveCabinetSession(cabinetSession! with { PendingOperation = null });
            SetCabinetStatus("Проверка завершена. Следующие операции доступны.");
        }
    });
}
