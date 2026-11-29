using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Text.Json.Serialization;

namespace VPNDesktop;

internal sealed partial class CabinetApi
{
    public sealed record Balance(long? BalanceKopeks);
    public sealed record Page<T>(T[] Items, int Total, [property: JsonPropertyName("page")] int PageNumber = 1, int Pages = 1);
    public sealed record Transaction(long Id, string Type, long AmountKopeks, string? Description,
        bool IsCompleted, DateTimeOffset CreatedAt)
    {
        public string Label => $"{CreatedAt.LocalDateTime:dd.MM.yyyy HH:mm} · {Money(AmountKopeks)} · {Description ?? Type}"
            + (IsCompleted ? "" : " · Ожидает подтверждения");
    }
    public sealed record PaymentOption(string Id, string Name, long MinAmountKopeks = 0);
    public sealed record PaymentMethod(string Id, string Name, string? Description, long MinAmountKopeks,
        long MaxAmountKopeks, bool IsAvailable, PaymentOption[]? Options);
    public sealed record TopUp(string PaymentId, string? PaymentUrl, long AmountKopeks, string? Status);
    private sealed record StarsInvoice(string? InvoiceUrl, long? AmountKopeks);
    public sealed record PendingPayment(long Id, string Method, string? MethodDisplay, long AmountKopeks,
        string? StatusText, bool IsPaid, bool IsCheckable, string? PaymentUrl, DateTimeOffset? ExpiresAt)
    {
        public string Label => $"{MethodDisplay ?? Method} · {Money(AmountKopeks)} · {StatusText ?? (IsPaid ? "Оплачен" : "Ожидает оплаты")}";
    }
    public sealed record PaymentCheck(bool Success, string? Message, PendingPayment? Payment);
    public sealed record Period(int Days, long? PriceKopeks, string? Label = null)
    {
        public string Display => $"{Label ?? $"{Days} дн."} · {(PriceKopeks is { } amount ? Money(amount) : "Цена недоступна")}";
    }
    public sealed record Renewal(int PeriodDays, long? PriceKopeks)
    {
        public Period ToPeriod() => new(PeriodDays, PriceKopeks);
    }
    public sealed record Tariff(long Id, string Name, string? Description, bool IsAvailable,
        Period[]? Periods, decimal TrafficLimitGb, int DeviceLimit, bool IsDaily = false,
        long? DailyPriceKopeks = null, bool IsPurchased = false, bool CustomTrafficEnabled = false,
        int MinTrafficGb = 0, int MaxTrafficGb = 0, long TrafficPricePerGbKopeks = 0)
    {
        public string Summary => (string.IsNullOrWhiteSpace(Description) ? "" : Description + "\n")
            + $"Трафик: {(TrafficLimitGb == 0 ? "∞" : TrafficLimitGb.ToString("0.##"))} ГБ · устройств: {DeviceLimit}"
            + (IsPurchased ? "\nУже есть в аккаунте — продление в разделе подписок." : "");
        public Period[] AvailablePeriods => IsDaily
            ? DailyPriceKopeks is >= 0 ? [new(1, DailyPriceKopeks, "За сутки")] : []
            : (Periods ?? []).Where(p => p.Days > 0 && p.PriceKopeks is >= 0).ToArray();
    }
    public sealed record ClassicTrafficOption(int Value, string Label, bool IsAvailable);
    public sealed record ClassicTraffic(bool Selectable, ClassicTrafficOption[]? Options);
    public sealed record ClassicServer(string Uuid, string Name, bool IsAvailable);
    public sealed record ClassicServers(ClassicServer[]? Options, int Min, int Max, string[]? Selected, string[]? Default);
    public sealed record ClassicDevices(int Min, int Max, int Current, int Default);
    public sealed record ClassicPeriod(string Id, int PeriodDays, string Label, bool IsAvailable,
        ClassicTraffic? Traffic, ClassicServers? Servers, ClassicDevices? Devices);
    public sealed record ClassicSelection(string? PeriodId, int PeriodDays, int TrafficValue, string[] Servers, int Devices);
    public sealed record ClassicPreview(long? TotalPriceKopeks, bool CanPurchase, string? StatusMessage);
    public sealed record PurchaseOptions(string? SalesMode, Tariff[]? Tariffs, long? BalanceKopeks,
        ClassicPeriod[]? Periods = null, ClassicTraffic? Traffic = null, ClassicServers? Servers = null,
        ClassicDevices? Devices = null, ClassicSelection? Selection = null, long? SubscriptionId = null);
    public sealed record MutationResult(bool? Success, string? Message, long? SubscriptionId = null);
    public sealed record SwitchPreview(bool CanSwitch, long NewTariffId, string? NewTariffName,
        long? UpgradeCostKopeks, long? BalanceKopeks, bool HasEnoughBalance);
    public sealed record TariffQuote(string? QuoteId, DateTimeOffset? ExpiresAt, long? TotalKopeks,
        long TariffId, int PeriodDays, bool RecurrentCheckoutPending = false);

    public async Task<long> GetBalanceAsync(string token, CancellationToken ct) =>
        (await ReadAsync<Balance>(HttpMethod.Get, "balance", null, token, ct)).BalanceKopeks
        ?? throw new IOException("Кабинет не вернул баланс.");
    public Task<PaymentMethod[]> GetPaymentMethodsAsync(string token, CancellationToken ct) =>
        ReadAsync<PaymentMethod[]>(HttpMethod.Get, "balance/payment-methods", null, token, ct);
    public Task<Page<Transaction>> GetTransactionsAsync(string token, CancellationToken ct) =>
        ReadAsync<Page<Transaction>>(HttpMethod.Get, "balance/transactions?per_page=20", null, token, ct);
    public Task<Page<PendingPayment>> GetPendingPaymentsAsync(string token, CancellationToken ct) =>
        ReadAsync<Page<PendingPayment>>(HttpMethod.Get, "balance/pending-payments?per_page=20", null, token, ct);
    public async Task<TopUp> CreateTopUpAsync(long amount, PaymentMethod method, PaymentOption? option,
        string? email, string? phone, string token, CancellationToken ct)
    {
        ValidateTopUp(amount, method, option);
        if (method.Id == "telegram_stars")
        {
            var invoice = await ReadAsync<StarsInvoice>(HttpMethod.Post, "balance/stars-invoice", new { amount_kopeks = amount }, token, ct);
            return new("stars-invoice", invoice.InvoiceUrl, invoice.AmountKopeks ?? amount, "pending");
        }
        var result = await ReadAsync<TopUp>(HttpMethod.Post, "balance/topup", new
        {
            amount_kopeks = amount, payment_method = method.Id, payment_option = option?.Id,
            customer_email = email, payment_phone = phone, language = "ru"
        }, token, ct);
        if (string.IsNullOrWhiteSpace(result.PaymentId) || result.AmountKopeks != amount)
            throw new IOException("Кабинет не подтвердил параметры созданного платежа.");
        return result;
    }
    public Task<PaymentCheck> CheckPaymentAsync(PendingPayment payment, string token, CancellationToken ct) =>
        ReadAsync<PaymentCheck>(HttpMethod.Post,
            $"balance/pending-payments/{Uri.EscapeDataString(payment.Method)}/{payment.Id.ToString(CultureInfo.InvariantCulture)}/check",
            null, token, ct);
    public Task<PurchaseOptions> GetPurchaseOptionsAsync(long? planId, string token, CancellationToken ct) =>
        ReadAsync<PurchaseOptions>(HttpMethod.Get, ForPlan("subscription/purchase-options", planId), null, token, ct);
    public Task<Renewal[]> GetRenewalsAsync(long planId, string token, CancellationToken ct) =>
        ReadAsync<Renewal[]>(HttpMethod.Get, ForPlan("subscription/renewal-options", planId), null, token, ct);
    public Task<MutationResult> PurchaseTariffAsync(long tariffId, int days, int? trafficGb, long? planId,
        Guid checkoutId, string token, CancellationToken ct, TariffQuote? quote = null, int? devices = null) =>
        WriteAsync(HttpMethod.Post, "subscription/purchase-tariff", new
        {
            tariff_id = tariffId, period_days = days, traffic_gb = trafficGb,
            subscription_id = planId, checkout_id = checkoutId,
            quote_id = quote?.QuoteId, selected_device_limit = quote is null ? (int?)null : devices
        }, token, ct);
    public async Task<TariffQuote?> PreviewTariffAsync(Tariff tariff, int days, int? trafficGb, string token, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "subscription/purchase-tariff/preview", new
        {
            tariff_id = tariff.Id, period_days = days, traffic_gb = trafficGb, selected_device_limit = tariff.DeviceLimit
        }, token, ct);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
            return null; // Older deployments quote fixed periods in purchase-options instead.
        var quote = Read<TariffQuote>(response);
        if (quote.TariffId != tariff.Id || quote.PeriodDays != days || quote.TotalKopeks is null or < 0
            || !Guid.TryParse(quote.QuoteId, out _) || quote.ExpiresAt is null || quote.ExpiresAt <= DateTimeOffset.UtcNow || quote.RecurrentCheckoutPending)
            throw new IOException("Кабинет не подтвердил стоимость покупки. Обновите тарифы и проверьте незавершённые операции.");
        return quote;
    }
    public Task<MutationResult> RenewAsync(Plan plan, int days, Guid operationId, string token, CancellationToken ct) =>
        WriteAsync(HttpMethod.Post, ForPlan("subscription/renew", plan.Id), new
        {
            period_days = days, subscription_id = plan.Id, operation_id = operationId, expected_end_date = plan.EndDate
        }, token, ct);
    public Task<MutationResult> SetAutopayAsync(long planId, bool enabled, string token, CancellationToken ct) =>
        WriteAsync(HttpMethod.Patch, ForPlan("subscription/autopay", planId), new { enabled }, token, ct);
    public Task<MutationResult> SetPausedAsync(long planId, bool paused, string token, CancellationToken ct) =>
        WriteAsync(HttpMethod.Post, ForPlan("subscription/pause", planId) + "&paused=" + (paused ? "true" : "false"), null, token, ct);
    public Task<SwitchPreview> PreviewSwitchAsync(long planId, long tariffId, string token, CancellationToken ct) =>
        ReadAsync<SwitchPreview>(HttpMethod.Post, ForPlan("subscription/tariff/switch/preview", planId),
            new { tariff_id = tariffId, period_days = 30 }, token, ct);
    public Task<ClassicPreview> PreviewClassicAsync(ClassicSelection selection, long? planId, string token, CancellationToken ct) =>
        ReadAsync<ClassicPreview>(HttpMethod.Post, ForPlan("subscription/purchase-preview", planId), new { selection }, token, ct);
    public Task<MutationResult> PurchaseClassicAsync(ClassicSelection selection, long? planId, string token, CancellationToken ct) =>
        WriteAsync(HttpMethod.Post, ForPlan("subscription/purchase", planId), new { selection }, token, ct);
    public Task<MutationResult> SwitchTariffAsync(long planId, long tariffId, string token, CancellationToken ct) =>
        WriteAsync(HttpMethod.Post, ForPlan("subscription/tariff/switch", planId), new { tariff_id = tariffId, period_days = 30 }, token, ct);

    private async Task<MutationResult> WriteAsync(HttpMethod method, string route, object? body, string token, CancellationToken ct)
    {
        var result = await ReadAsync<MutationResult>(method, route, body, token, ct);
        if (result.Success == false)
            throw new IOException(result.Message ?? "Кабинет не подтвердил выполнение операции.");
        if (result.Success is null && string.IsNullOrWhiteSpace(result.Message) && result.SubscriptionId is null)
            throw new IOException("Кабинет не подтвердил результат операции.");
        return result;
    }

    internal static string ForPlan(string route, long? id) => id is { } value
        ? value > 0 ? $"{route}?subscription_id={value.ToString(CultureInfo.InvariantCulture)}"
            : throw new IOException("Не выбрана подписка.") : route;
    internal static string Money(long kopeks) => (kopeks / 100m).ToString("N2", CultureInfo.GetCultureInfo("ru-RU")) + " ₽";
    internal static long ParseAmount(string value)
    {
        string normalized = value.Trim().Replace(',', '.');
        if (!decimal.TryParse(normalized, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
            || amount <= 0 || amount > 20_000_000m || decimal.Round(amount, 2) != amount)
            throw new IOException("Введите сумму в рублях, не более двух цифр после запятой.");
        return decimal.ToInt64(amount * 100);
    }
    internal static void ValidateTopUp(long amount, PaymentMethod method, PaymentOption? option)
    {
        if (!method.IsAvailable || string.IsNullOrWhiteSpace(method.Id)
            || option is not null && !(method.Options ?? []).Any(o => o.Id == option.Id)
            || method.Options is { Length: > 0 } && option is null)
            throw new IOException("Выберите доступный способ оплаты.");
        long minimum = Math.Max(1, Math.Max(method.MinAmountKopeks, option?.MinAmountKopeks ?? 0));
        long maximum = method.MaxAmountKopeks > 0 ? Math.Min(method.MaxAmountKopeks, 2_000_000_000) : 2_000_000_000;
        if (amount < minimum || amount > maximum)
            throw new IOException($"Допустимая сумма: от {Money(minimum)} до {Money(maximum)}.");
    }
    internal static Uri PaymentAddress(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
        ? uri : throw new IOException("Кабинет не вернул безопасную ссылку для оплаты. Проверьте платёж в кабинете.");
}
