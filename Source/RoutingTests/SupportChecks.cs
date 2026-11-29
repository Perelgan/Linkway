using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using VPNDesktop;

internal static class SupportChecks
{
    internal static async Task RunAsync()
    {
        using var handler = new Fixture();
        using var http = new HttpClient(handler);
        var api = new CabinetApi(http);
        var ct = CancellationToken.None;
        const string token = "support-fixture-token";
        var config = await api.GetSupportConfigAsync(token, ct);
        Require(config.TicketsEnabled && config.ContactAddress?.Host == "t.me", "Support configuration preserves the cabinet's contact.");
        var tickets = await api.GetTicketsAsync(2, token, ct);
        Require(tickets.PageNumber == 2 && tickets.Pages == 3 && tickets.Items.Single().Id == 9, "Ticket pagination reads the real page field.");
        var detail = await api.GetTicketAsync(9, token, ct);
        Require(detail.CanReply && detail.Messages!.Length == 2 && detail.Messages[1].Attachments.Single().Token == "signed.fixture",
            "Native threads include replies and signed media references.");
        Require(!(detail with { Status = "closed" }).CanReply && !(detail with { IsReplyBlocked = true }).CanReply,
            "Closed and reply-blocked tickets cannot be replied to.");
        handler.WrongId = true;
        await FailsAsync(() => api.GetTicketAsync(9, token, ct));
        handler.WrongId = false;
        var created = await api.CreateTicketAsync("  Не работает VPN  ", "Текст\nсообщения", token, ct);
        Require(created.Id == 9, "Creating a ticket accepts its detail response.");
        using (var json = JsonDocument.Parse(handler.LastBody!))
            Require(json.RootElement.GetProperty("title").GetString() == "Не работает VPN"
                && json.RootElement.GetProperty("message").GetString() == "Текст\nсообщения", "Ticket text and newlines are preserved.");
        await api.ReplyTicketAsync(9, "Ответ", token, ct);
        Require(handler.LastPath == "/api/cabinet/tickets/9/messages", "Replies target the selected ticket.");
        string file = Path.Combine(AppContext.BaseDirectory, "support-upload-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            await File.WriteAllBytesAsync(file, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLbtAAAAABJRU5ErkJggg=="));
            var media = await api.UploadSupportFileAsync(file, token, ct);
            Require(handler.UploadWasMultipart && handler.UploadBytes > 0 && handler.UploadKind == "photo"
                && media.FileId == "fixture_file_1", "Attachments use an authenticated multipart upload with the actual file bytes.");
            await api.CreateTicketAsync("Скриншот", "", token, ct, [media]);
            using (var json = JsonDocument.Parse(handler.LastBody!))
                Require(json.RootElement.GetProperty("message").GetString() == ""
                    && json.RootElement.GetProperty("media_items")[0].GetProperty("file_id").GetString() == media.FileId,
                    "A ticket can contain only attachments and sends their uploaded IDs.");
            await api.ReplyTicketAsync(9, "", token, ct, [media]);
            using (var json = JsonDocument.Parse(handler.LastBody!))
                Require(json.RootElement.GetProperty("media_items").GetArrayLength() == 1, "Replies support attachments without text too.");
            using (var large = new FileStream(file, FileMode.Open, FileAccess.Write)) large.SetLength(CabinetApi.SupportMaxFileBytes + 1);
            int requests = handler.Requests;
            await FailsAsync(() => api.UploadSupportFileAsync(file, token, ct));
            Require(handler.Requests == requests, "Oversized files are rejected before any upload request.");
        }
        finally { File.Delete(file); }
        var address = CabinetApi.SupportMediaAddress(new("document", "fixture_file_1", Token: "token&other=value"));
        Require(address.Host == CabinetApi.Site.Host && address.AbsolutePath == "/api/cabinet/media/fixture_file_1"
            && address.Query.Contains("%26other%3D"), "Attachments stay on the cabinet origin and encode signed tokens.");
        Fails(() => CabinetApi.SupportMediaAddress(new("document", "../../other")));
        Require(new CabinetApi.SupportConfig(false, "url", "javascript:alert(1)", null).ContactAddress is null,
            "Support contacts cannot open script or local-file URLs.");
        Require(new CabinetApi.SupportMessage(2, "", true, true, DateTimeOffset.UtcNow,
            MediaFileId: "legacy_file", MediaToken: "signed").Attachments.Length == 1, "Legacy single-file replies are retained.");
        int before = handler.Requests;
        await FailsAsync(() => api.CreateTicketAsync("x", "text", token, ct));
        await FailsAsync(() => api.ReplyTicketAsync(9, " ", token, ct));
        await FailsAsync(() => api.ReplyTicketAsync(9, "text", token, ct, Enumerable.Repeat(new CabinetApi.SupportMedia("document", "file"), 11).ToArray()));
        Fails(() => CabinetApi.SupportFileType("active.svg"));
        Require(before == handler.Requests, "Invalid drafts do not send any request.");
        handler.FailPost = true;
        before = handler.Requests;
        try { await api.ReplyTicketAsync(9, "text", token, ct); throw new InvalidOperationException("Expected rejected reply."); }
        catch (CabinetApiException) { }
        Require(handler.Requests == before + 1, "A rejected message is never automatically replayed.");
        Require(handler.AllAuthorized && handler.AllCsrf, "Ticket and upload calls retain bearer authentication and CSRF.");
        Console.WriteLine("PASS Support: configuration, pagination, thread ownership, create/reply, multipart attachments, attachment-only messages, signed links and no replay");
    }
    private static void Require(bool ok, string text) { if (!ok) throw new InvalidOperationException(text); }
    private static async Task FailsAsync(Func<Task> run)
    {
        try { await run(); } catch (IOException) { return; }
        throw new InvalidOperationException("Expected validation failure.");
    }
    private static void Fails(Action run)
    {
        try { run(); } catch (IOException) { return; }
        throw new InvalidOperationException("Expected validation failure.");
    }
    private sealed class Fixture : HttpMessageHandler
    {
        internal int Requests, UploadBytes;
        internal bool WrongId, FailPost, UploadWasMultipart, AllAuthorized = true, AllCsrf = true;
        internal string? LastBody, UploadKind;
        internal string LastPath = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            LastPath = request.RequestUri!.PathAndQuery;
            AllAuthorized &= request.Headers.Authorization?.Parameter == "support-fixture-token";
            if (request.Method != HttpMethod.Get)
                AllCsrf &= request.Headers.TryGetValues("X-CSRF-Token", out var csrf) && request.Headers.TryGetValues("Cookie", out var cookies)
                    && cookies.Single() == "csrf_token=" + csrf.Single();
            string path = request.RequestUri.AbsolutePath;
            if (request.Content is MultipartFormDataContent form)
            {
                UploadWasMultipart = true;
                foreach (var part in form)
                {
                    if (part.Headers.ContentDisposition?.Name?.Trim('"') == "file") UploadBytes = (await part.ReadAsByteArrayAsync(ct)).Length;
                    else if (part.Headers.ContentDisposition?.Name?.Trim('"') == "media_type") UploadKind = await part.ReadAsStringAsync(ct);
                }
            }
            else LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            if (FailPost && request.Method == HttpMethod.Post) return Reply("{}", HttpStatusCode.Unauthorized);
            if (path.EndsWith("support-config")) return Reply("""{"tickets_enabled":true,"support_type":"both","support_username":"@support_fixture"}""");
            if (path.EndsWith("media/upload")) return Reply("""{"media_type":"photo","file_id":"fixture_file_1"}""", HttpStatusCode.Created);
            if (path.EndsWith("/messages")) return Reply("""{"id":3,"message_text":"Ответ","is_from_admin":false,"created_at":"2026-11-29T12:00:00Z"}""");
            if (request.Method == HttpMethod.Get && path.EndsWith("/tickets")) return Reply("""{"items":[{"id":9,"title":"VPN","status":"answered","updated_at":"2026-11-29T12:00:00Z","messages_count":2}],"page":2,"pages":3,"total":50}""");
            return Reply($$"""{"id":{{(WrongId ? 10 : 9)}},"title":"VPN","status":"answered","is_reply_blocked":false,"messages":[{"id":1,"message_text":"Не подключается","is_from_admin":false,"created_at":"2026-11-29T12:00:00Z"},{"id":2,"message_text":"Пришлите журнал","is_from_admin":true,"has_media":true,"media_items":[{"type":"document","file_id":"fixture_file_1","caption":"Инструкция.txt","token":"signed.fixture"}],"created_at":"2026-11-29T12:01:00Z"}]}""");
        }
        private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
