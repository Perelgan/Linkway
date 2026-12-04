using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Linkway;

internal static class CabinetChecks
{
    internal static async Task RunLiveReadAsync()
    {
        var saved = CabinetSession.Load();
        if (saved is null)
        {
            Console.WriteLine("SKIP Cabinet live read: no saved sign-in.");
            return;
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var api = new CabinetApi();
        // Standard authentication refresh only. The rest of this check is GET-only.
        // Persist rotated credentials immediately without changing any other session fields.
        var tokens = await api.RefreshAsync(saved.RefreshToken, ct);
        if (string.IsNullOrWhiteSpace(tokens.AccessToken) || string.IsNullOrWhiteSpace(tokens.RefreshToken))
            throw new IOException("Cabinet did not return session tokens.");
        (saved with { RefreshToken = tokens.RefreshToken }).Save();
        var plans = await api.GetPlanListAsync(tokens.AccessToken, ct);
        _ = await api.GetBalanceAsync(tokens.AccessToken, ct);
        var methods = await api.GetPaymentMethodsAsync(tokens.AccessToken, ct);
        var catalog = await api.GetPurchaseOptionsAsync(null, tokens.AccessToken, ct);
        _ = await api.GetPendingPaymentsAsync(tokens.AccessToken, ct);
        _ = await api.GetTransactionsAsync(tokens.AccessToken, ct);
        var support = await api.GetSupportConfigAsync(tokens.AccessToken, ct);
        int supportTickets = 0;
        if (support.TicketsEnabled)
        {
            var tickets = await api.GetTicketsAsync(1, tokens.AccessToken, ct);
            supportTickets = tickets.Total;
            if (tickets.Items.FirstOrDefault() is { } ticket)
                _ = await api.GetTicketAsync(ticket.Id, tokens.AccessToken, ct);
        }
        Console.WriteLine($"PASS Support live GET-only: tickets enabled={support.TicketsEnabled}, contact available={support.ContactAddress is not null}, tickets={supportTickets}. No messages or files sent.");
        int verified = 0;
        foreach (var plan in plans.Subscriptions.Take(6))
        {
            _ = await api.GetPlanAsync(plan.Id, tokens.AccessToken, ct);
            _ = await api.GetRenewalsAsync(plan.Id, tokens.AccessToken, ct);
            verified++;
        }
        Console.WriteLine($"PASS Cabinet live GET-only: balance, {plans.Subscriptions.Length} subscriptions, {verified} detail/renewal checks, {methods.Length} payment methods, {catalog.Tariffs?.Length ?? 0} catalog tariffs, payments and history. No payment or purchase created.");
    }

    internal static async Task RunAsync()
    {
        await CheckSessionRejectionAsync();
        using var handler = new CabinetFixture();
        using var http = new HttpClient(handler);
        var api = new CabinetApi(http);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        const string token = "fixture-access-token";
        var list = await api.GetPlanListAsync(token, ct);
        Require(list.MultiTariffEnabled && list.Subscriptions.Length == 3
            && list.Subscriptions.Select(p => p.CanConnect).SequenceEqual([true, false, false]), "Active, expired and paused subscriptions remain distinct.");
        var plan = await api.GetPlanAsync(101, token, ct);
        Require(plan.Id == 101 && plan.TariffId == 7 && plan.DeviceLimit == 3, "The details belong to the requested subscription.");
        handler.WrongPlan = true;
        await FailsAsync(() => api.GetPlanAsync(101, token, ct), "Wrong subscription details must stop the operation.");
        handler.WrongPlan = false;
        Require(await api.GetBalanceAsync(token, ct) == 120050, "Money uses integer kopeks.");
        var methods = await api.GetPaymentMethodsAsync(token, ct);
        var method = methods.Single();
        var option = method.Options!.Single();
        Require((await api.GetTransactionsAsync(token, ct)).Items.Length == 1, "Wallet history uses the paginated items envelope.");
        var pending = (await api.GetPendingPaymentsAsync(token, ct)).Items.Single();
        var payment = await api.CreateTopUpAsync(50000, method, option, null, null, token, ct);
        Require(payment.PaymentId == "external-invoice-9" && payment.AmountKopeks == 50000, "Top-up returns an existing payment URL and provider identifier.");
        using (var body = JsonDocument.Parse(handler.LastBody!))
            Require(body.RootElement.GetProperty("amount_kopeks").GetInt64() == 50000
                && body.RootElement.GetProperty("payment_option").GetString() == "sbp", "Payment amount and selected provider option are sent unchanged.");
        Require((await api.CheckPaymentAsync(pending, token, ct)).Payment!.IsPaid, "Payment verification uses the local payment ID, not the provider invoice ID.");
        Require(handler.LastPath == "/api/cabinet/balance/pending-payments/platega/9/check", "The check targets the selected provider and payment.");
        var catalog = await api.GetPurchaseOptionsAsync(null, token, ct);
        var tariff = catalog.Tariffs!.Single();
        Require(tariff.AvailablePeriods.Single().PriceKopeks == 30000, "Catalog periods preserve server prices.");
        Require(await api.PreviewTariffAsync(tariff, 30, null, token, ct) is null, "Old servers can use fixed catalog prices when the new quote endpoint is absent.");
        handler.Quotes = true;
        var quote = await api.PreviewTariffAsync(tariff, 30, null, token, ct);
        var checkout = Guid.NewGuid();
        await api.PurchaseTariffAsync(7, 30, null, null, checkout, token, ct, quote, 3);
        using (var body = JsonDocument.Parse(handler.LastBody!))
            Require(body.RootElement.GetProperty("checkout_id").GetGuid() == checkout
                && body.RootElement.GetProperty("quote_id").GetString() == quote!.QuoteId
                && body.RootElement.GetProperty("subscription_id").ValueKind == JsonValueKind.Null, "A new purchase has an attempt ID and never borrows another subscription ID.");
        var renewals = await api.GetRenewalsAsync(101, token, ct);
        Require(renewals.Single().PeriodDays == 30, "Renewal options are read for the chosen subscription.");
        var operation = Guid.NewGuid();
        await api.RenewAsync(plan, 30, operation, token, ct);
        using (var body = JsonDocument.Parse(handler.LastBody!))
            Require(handler.LastPath == "/api/cabinet/subscription/renew?subscription_id=101"
                && body.RootElement.GetProperty("subscription_id").GetInt64() == 101
                && body.RootElement.GetProperty("operation_id").GetGuid() == operation
                && body.RootElement.GetProperty("expected_end_date").GetDateTimeOffset() == plan.EndDate,
                "Renewal sends the selected ID, expected expiry and operation ID.");
        await api.SetAutopayAsync(101, true, token, ct);
        Require(handler.LastMethod == HttpMethod.Patch && handler.LastPath.EndsWith("autopay?subscription_id=101") && handler.LastCsrf,
            "Autopay PATCH has CSRF protection and the subscription ID in the query.");
        using (var body = JsonDocument.Parse(handler.LastBody!))
            Require(body.RootElement.GetProperty("enabled").GetBoolean() && body.RootElement.EnumerateObject().Count() == 1,
                "Enabling autopay sends only the desired state without changing other settings.");
        await api.SetAutopayAsync(101, false, token, ct);
        using (var body = JsonDocument.Parse(handler.LastBody!))
            Require(!body.RootElement.GetProperty("enabled").GetBoolean(), "The same switch can disable autopay.");
        await api.SetPausedAsync(303, false, token, ct);
        Require(handler.LastPath.EndsWith("pause?subscription_id=303&paused=false"), "Daily resume names its target state and subscription.");
        var change = await api.PreviewSwitchAsync(101, 8, token, ct);
        Require(change.CanSwitch && change.NewTariffId == 8, "Tariff switch uses the server's quote.");
        await api.SwitchTariffAsync(101, 8, token, ct);
        Require(handler.LastPath.EndsWith("tariff/switch?subscription_id=101"), "Tariff change targets only the chosen subscription.");
        handler.EmptyMutation = true;
        await FailsAsync(() => api.PurchaseTariffAsync(7, 30, null, null, Guid.NewGuid(), token, ct), "An empty JSON response cannot confirm a charge.");
        handler.EmptyMutation = false;

        foreach (string bad in new[] { "0", "-1", "1,001", "1e4", "Infinity", "20000000.01" })
            Fails(() => CabinetApi.ParseAmount(bad), "Invalid amount accepted: " + bad);
        Require(CabinetApi.ParseAmount("10,25") == 1025 && CabinetApi.ParseAmount("10.25") == 1025, "Russian and decimal-point amounts have identical precision.");
        Fails(() => CabinetApi.ValidateTopUp(100, method, option), "Provider minimum must be enforced.");
        Fails(() => CabinetApi.ValidateTopUp(50000, method, null), "A required payment option cannot be omitted.");
        foreach (string bad in new[] { "http://pay.example/", "file:///c:/test", "javascript:alert(1)", "https://user:pass@pay.example/", "tg://invoice" })
            Fails(() => CabinetApi.PaymentAddress(bad), "Unsafe payment URL accepted.");
        Require(CabinetApi.PaymentAddress("https://pay.example/invoice/9").Host == "pay.example", "HTTPS provider URLs are accepted.");
        var selection = new CabinetApi.ClassicSelection("days:30", 30, 100, ["server-a"], 2);
        var classic = await api.PreviewClassicAsync(selection, 101, token, ct);
        Require(classic.CanPurchase && classic.TotalPriceKopeks == 30000, "Classic mode uses a server preview, not a local total.");
        await api.PurchaseClassicAsync(selection, 101, token, ct);
        Require(handler.LastPath.EndsWith("purchase?subscription_id=101"), "Classic checkout retains the subscription context.");
        await CheckOperationJournalAsync();
        CheckEncryptedSession();
        Require(handler.AllAuthorized && handler.AllCsrf, "Account calls retain bearer auth and CSRF on every write.");
        Console.WriteLine("PASS Cabinet: wallet, top-up, payment check, purchase, renewal, autopay, pause, tariff switch, classic checkout, DPAPI selection and single-attempt operations");
    }

    private static async Task CheckOperationJournalAsync()
    {
        foreach (Exception failure in new Exception[] { new IOException("connection lost"), new OperationCanceledException(), new CabinetApiException(HttpStatusCode.InternalServerError), new CabinetApiException(HttpStatusCode.RequestTimeout) })
        {
            string? pending = null;
            int writes = 0, refreshes = 0;
            await FailsAsync(() => CabinetOperation.ExecuteAsync("Purchase", () => { refreshes++; return Task.FromResult("new-token"); },
                _ => { writes++; return Task.FromException<int>(failure); }, value => pending = value), "Ambiguous mutation should require review.");
            Require(writes == 1 && refreshes == 1 && pending == "Purchase", "A failed financial request is never replayed and retains its journal.");
        }
        string? journal = null;
        int requests = 0;
        try
        {
            await CabinetOperation.ExecuteAsync("Purchase", () => Task.FromResult("token"),
                _ => { requests++; return Task.FromException<int>(new CabinetApiException(HttpStatusCode.Unauthorized)); }, value => journal = value);
            throw new InvalidOperationException("Expected 401.");
        }
        catch (CabinetApiException) { }
        Require(requests == 1 && journal is null, "401 on a write is not replayed; rejected operations clear their journal.");
        requests = 0;
        await FailsAsync(() => CabinetOperation.ExecuteAsync("Purchase", () => Task.FromResult("token"),
            _ => { requests++; return Task.FromResult(1); }, _ => throw new IOException("disk full")), "An unsaved journal cannot send a purchase.");
        Require(requests == 0, "Persistence failure must occur before sending the request.");
        var sequence = new List<string>();
        await CabinetOperation.ExecuteAsync("Purchase", () => { sequence.Add("refresh"); return Task.FromResult("token"); },
            _ => { sequence.Add("write"); return Task.FromResult(1); }, value => sequence.Add(value ?? "clear"));
        Require(sequence.SequenceEqual(["refresh", "Purchase", "write", "clear"]), "Journal ordering protects a crash between sending and receiving.");
    }

    private static async Task CheckSessionRejectionAsync()
    {
        using var handler = new SessionFixture();
        using var http = new HttpClient(handler);
        var api = new CabinetApi(http);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        async Task CheckFailure(Func<Task> action, HttpStatusCode status, bool expired)
        {
            handler.Status = status;
            try { await action(); }
            catch (CabinetApiException error)
            {
                Require(error.Status == status && (error is CabinetSessionExpiredException) == expired,
                    "Only a refresh-token 401 invalidates the saved sign-in.");
                return;
            }
            throw new InvalidOperationException("Expected cabinet rejection.");
        }
        await CheckFailure(() => api.RefreshAsync("fixture-refresh", ct), HttpStatusCode.Unauthorized, true);
        await CheckFailure(() => api.LoginAsync("fixture@example.test", "fixture", ct), HttpStatusCode.Unauthorized, false);
        await CheckFailure(() => api.GetPlanListAsync("fixture-access", ct), HttpStatusCode.Unauthorized, false);
        await CheckFailure(() => api.GetBalanceAsync("fixture-access", ct), HttpStatusCode.Unauthorized, false);
        await CheckFailure(() => api.GetSupportConfigAsync("fixture-access", ct), HttpStatusCode.Unauthorized, false);
        await CheckFailure(() => api.RefreshAsync("fixture-refresh", ct), HttpStatusCode.Forbidden, false);
        await CheckFailure(() => api.RefreshAsync("fixture-refresh", ct), HttpStatusCode.TooManyRequests, false);
        await CheckFailure(() => api.RefreshAsync("fixture-refresh", ct), HttpStatusCode.ServiceUnavailable, false);
        handler.Status = HttpStatusCode.OK;
        var tokens = await api.RefreshAsync("fixture-refresh", ct);
        Require(tokens.AccessToken == "rotated-access" && tokens.RefreshToken == "rotated-refresh",
            "Successful refresh still returns rotated credentials.");
        Console.WriteLine("PASS Cabinet session rejection: refresh 401 expires sign-in; login, subscriptions, balance, support 401 and refresh 403/429/503 do not");
    }

    private sealed class SessionFixture : HttpMessageHandler
    {
        internal HttpStatusCode Status;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent("""{"access_token":"rotated-access","refresh_token":"rotated-refresh"}""",
                    Encoding.UTF8, "application/json")
            });
    }

    private static void CheckEncryptedSession()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "cabinet-fixture-" + Guid.NewGuid().ToString("N") + ".bin");
        try
        {
            var saved = new CabinetSession(CabinetApi.Site.AbsoluteUri, "fixture@example.test", "fixture-refresh-secret", 303, "Review purchase", "https://pay.example/9");
            saved.Save(path);
            Require(CabinetSession.Load(path) == saved && !Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("fixture-refresh-secret"), "Selection, pending operations and payment links survive restart under DPAPI.");
            var legacy = JsonSerializer.Deserialize<CabinetSession>("""{"Site":"https://cabinet.iodtechnologies.store/","Account":"old","RefreshToken":"fixture"}""");
            Require(legacy is { SelectedPlanId: null, PendingOperation: null }, "Existing sign-in data migrates without a forced logout.");
        }
        finally { File.Delete(path); }
    }

    private static async Task FailsAsync(Func<Task> action, string message)
    {
        try { await action(); }
        catch (IOException) { return; }
        throw new InvalidOperationException(message);
    }
    private static void Fails(Action action, string message)
    {
        try { action(); }
        catch (IOException) { return; }
        throw new InvalidOperationException(message);
    }
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class CabinetFixture : HttpMessageHandler
    {
        internal bool WrongPlan, Quotes, EmptyMutation;
        internal string? LastBody;
        internal string LastPath = "";
        internal HttpMethod LastMethod = HttpMethod.Get;
        internal bool AllAuthorized = true, AllCsrf = true, LastCsrf;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastPath = request.RequestUri!.PathAndQuery;
            LastMethod = request.Method;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            AllAuthorized &= request.Headers.Authorization?.Parameter == "fixture-access-token";
            LastCsrf = request.Headers.TryGetValues("X-CSRF-Token", out var csrf)
                && request.Headers.TryGetValues("Cookie", out var cookie) && cookie.Single() == "csrf_token=" + csrf.Single();
            if (request.Method != HttpMethod.Get) AllCsrf &= LastCsrf;
            string path = request.RequestUri.AbsolutePath;
            string json = "{\"success\":true,\"message\":\"ok\",\"subscription_id\":101}";
            var status = HttpStatusCode.OK;
            if (path.EndsWith("/subscriptions")) json = """{"multi_tariff_enabled":true,"subscriptions":[{"id":101,"tariff_id":7,"tariff_name":"Стандарт","status":"active","end_date":"2099-01-01T00:00:00Z","device_limit":3},{"id":202,"tariff_id":8,"tariff_name":"Архив","status":"expired"},{"id":303,"status":"active","is_daily":true,"is_daily_paused":true}]}""";
            else if (path.EndsWith("/subscriptions/101")) json = $$"""{"id":{{(WrongPlan ? 202 : 101)}},"tariff_id":7,"tariff_name":"Стандарт","status":"active","end_date":"2099-01-01T00:00:00Z","device_limit":3} """;
            else if (path.EndsWith("/balance")) json = """{"balance_kopeks":120050,"balance_rubles":1200.50}""";
            else if (path.EndsWith("/payment-methods")) json = """[{"id":"platega","name":"СБП","min_amount_kopeks":10000,"max_amount_kopeks":10000000,"is_available":true,"options":[{"id":"sbp","name":"СБП","min_amount_kopeks":20000}]}]""";
            else if (path.EndsWith("/transactions")) json = """{"items":[{"id":1,"type":"topup","amount_kopeks":50000,"description":"Пополнение","is_completed":true,"created_at":"2026-11-29T12:00:00Z"}],"total":1}""";
            else if (path.EndsWith("/pending-payments")) json = """{"items":[{"id":9,"method":"platega","method_display":"СБП","amount_kopeks":50000,"status_text":"Ожидает оплаты","is_paid":false,"is_checkable":true,"payment_url":"https://pay.example/9"}],"total":1}""";
            else if (path.EndsWith("/topup")) json = """{"payment_id":"external-invoice-9","payment_url":"https://pay.example/9","amount_kopeks":50000,"status":"pending"}""";
            else if (path.EndsWith("/9/check")) json = """{"success":true,"payment":{"id":9,"method":"platega","amount_kopeks":50000,"is_paid":true}}""";
            else if (path.EndsWith("/purchase-options")) json = """{"sales_mode":"tariffs","tariffs":[{"id":7,"name":"Стандарт","is_available":true,"device_limit":3,"periods":[{"days":30,"label":"30 дней","price_kopeks":30000}]}],"balance_kopeks":120050}""";
            else if (path.EndsWith("/purchase-tariff/preview"))
            {
                status = Quotes ? HttpStatusCode.OK : HttpStatusCode.NotFound;
                json = """{"tariff_id":7,"period_days":30,"total_kopeks":30000,"quote_id":"33c04594-5c1f-4be2-9073-27718c5d23be","expires_at":"2099-01-01T00:00:00Z"}""";
            }
            else if (path.EndsWith("/purchase-preview")) json = """{"can_purchase":true,"total_price_kopeks":30000}""";
            else if (path.EndsWith("/renewal-options")) json = """[{"period_days":30,"price_kopeks":30000}]""";
            else if (path.EndsWith("/tariff/switch/preview")) json = """{"can_switch":true,"has_enough_balance":true,"new_tariff_id":8,"new_tariff_name":"Плюс","upgrade_cost_kopeks":10000}""";
            else if (path.EndsWith("/purchase-tariff") && EmptyMutation) json = "{}";
            return new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
