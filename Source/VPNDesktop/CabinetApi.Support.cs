using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace VPNDesktop;

internal sealed partial class CabinetApi
{
    public sealed record SupportConfig(bool TicketsEnabled, string? SupportType, string? SupportUrl, string? SupportUsername)
    {
        public Uri? ContactAddress
        {
            get
            {
                if (Uri.TryCreate(SupportUrl, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps && url.UserInfo.Length == 0)
                    return url;
                string username = SupportUsername?.Trim().TrimStart('@') ?? "";
                return Regex.IsMatch(username, @"\A[A-Za-z0-9_]{5,32}\z") ? new Uri("https://t.me/" + username) : null;
            }
        }
    }
    public sealed record SupportMedia(string Type, string FileId, string? Caption = null, string? Token = null)
    {
        [JsonIgnore]
        public string Label => Caption is { Length: > 0 } ? Caption : Type == "photo" ? "Фото" : Type == "video" ? "Видео" : "Файл";
    }
    public sealed record SupportUpload(string? MediaType, string? FileId);
    public sealed record SupportMessage(long Id, string? MessageText, bool IsFromAdmin, bool HasMedia, DateTimeOffset CreatedAt,
        SupportMedia[]? MediaItems = null, string? MediaType = null, string? MediaFileId = null, string? MediaToken = null, string? MediaCaption = null)
    {
        public string Author => IsFromAdmin ? "Поддержка" : "Вы";
        public string TimeLabel => CreatedAt.LocalDateTime.ToString("dd.MM.yyyy HH:mm");
        public string Body => MessageText ?? "";
        public SupportMedia[] Attachments => MediaItems is { Length: > 0 } ? MediaItems
            : MediaFileId is { Length: > 0 } ? [new(MediaType ?? "document", MediaFileId, MediaCaption, MediaToken)] : [];
    }
    public sealed record SupportTicket(long Id, string? Title, string? Status, DateTimeOffset UpdatedAt, int MessagesCount)
    {
        public string DisplayTitle => $"№{Id} · {Title ?? "Обращение"}";
        public string Summary => $"{TicketState(Status)} · {UpdatedAt.LocalDateTime:dd.MM.yyyy HH:mm}";
    }
    public sealed record SupportDetail(long Id, string? Title, string? Status, bool IsReplyBlocked, SupportMessage[]? Messages)
    {
        public bool CanReply => Id > 0 && !IsReplyBlocked && Status is "open" or "pending" or "answered" or "in_progress";
    }
    internal static string TicketState(string? status) => status switch
    {
        "open" => "Открыто", "pending" => "Ожидает ответа", "answered" => "Есть ответ",
        "in_progress" => "В работе", "closed" => "Закрыто", _ => "Состояние не определено"
    };
    public Task<SupportConfig> GetSupportConfigAsync(string token, CancellationToken ct) =>
        ReadAsync<SupportConfig>(HttpMethod.Get, "info/support-config", null, token, ct);
    public async Task<Page<SupportTicket>> GetTicketsAsync(int page, string token, CancellationToken ct)
    {
        if (page < 1) throw new IOException("Некорректная страница обращений.");
        var result = await ReadAsync<Page<SupportTicket>>(HttpMethod.Get,
            "tickets?per_page=20&page=" + page.ToString(CultureInfo.InvariantCulture), null, token, ct);
        return result.Items is not null ? result : throw new IOException("Кабинет не вернул список обращений.");
    }
    public async Task<SupportDetail> GetTicketAsync(long id, string token, CancellationToken ct)
    {
        var result = await ReadAsync<SupportDetail>(HttpMethod.Get, TicketRoute(id), null, token, ct);
        return result.Id == id && result.Messages is not null ? result
            : throw new IOException("Кабинет вернул данные другого обращения или неполную переписку.");
    }
    public async Task<SupportDetail> CreateTicketAsync(string title, string message, string token, CancellationToken ct, SupportMedia[]? media = null)
    {
        title = title.Trim();
        media = media is { Length: > 0 } ? media : null;
        ValidateSupportMedia(media);
        message = ValidateSupportMessage(message, media is { Length: > 0 });
        if (title.Length is < 3 or > 255)
            throw new IOException("Тема обращения должна содержать от 3 до 255 символов.");
        var result = await ReadAsync<SupportDetail>(HttpMethod.Post, "tickets", new { title, message, media_items = media }, token, ct);
        return result.Id > 0 && result.Messages is not null ? result : throw new IOException("Кабинет не подтвердил создание обращения. Обновите список перед повторной отправкой.");
    }
    public async Task<SupportMessage> ReplyTicketAsync(long id, string message, string token, CancellationToken ct, SupportMedia[]? media = null)
    {
        media = media is { Length: > 0 } ? media : null;
        ValidateSupportMedia(media);
        message = ValidateSupportMessage(message, media is { Length: > 0 });
        var result = await ReadAsync<SupportMessage>(HttpMethod.Post, TicketRoute(id) + "/messages", new { message, media_items = media }, token, ct);
        return result.Id > 0 ? result : throw new IOException("Кабинет не подтвердил сообщение. Обновите переписку перед повторной отправкой.");
    }
    internal static string ValidateSupportMessage(string value, bool hasMedia = false)
    {
        string message = value.Trim();
        return message.Length <= 4000 && (message.Length > 0 || hasMedia) ? message : throw new IOException("Введите сообщение до 4000 символов или прикрепите файл.");
    }
    internal const long SupportMaxFileBytes = 10 * 1024 * 1024;
    internal static (string Type, string Mime) SupportFileType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => ("photo", "image/jpeg"), ".png" => ("photo", "image/png"),
        ".gif" => ("photo", "image/gif"), ".webp" => ("photo", "image/webp"),
        ".mp4" => ("video", "video/mp4"), ".mov" => ("video", "video/quicktime"),
        ".html" or ".htm" or ".xhtml" or ".shtml" or ".mhtml" or ".svg" or ".xml" or ".js" or ".mjs" or ".htc"
            => throw new IOException("Кабинет не принимает этот тип файла."),
        _ => ("document", "application/octet-stream")
    };
    public async Task<SupportMedia> UploadSupportFileAsync(string path, string token, CancellationToken ct)
    {
        var kind = SupportFileType(path);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length is <= 0 or > SupportMaxFileBytes)
            throw new IOException("Размер вложения должен быть от 1 байта до 10 МБ.");
        using var form = new MultipartFormDataContent();
        var content = new StreamContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue(kind.Mime);
        form.Add(content, "file", Path.GetFileName(path));
        form.Add(new StringContent(kind.Type), "media_type");
        var result = await ReadAsync<SupportUpload>(HttpMethod.Post, "media/upload", form, token, ct);
        if (result.MediaType is not ("photo" or "video" or "document") || !ValidMediaId(result.FileId))
            throw new IOException("Кабинет не подтвердил загрузку вложения.");
        return new(result.MediaType, result.FileId!, Path.GetFileName(path));
    }
    internal static Uri SupportMediaAddress(SupportMedia media)
    {
        if (!ValidMediaId(media.FileId)) throw new IOException("Некорректное вложение.");
        return new Uri(Site, "api/cabinet/media/" + Uri.EscapeDataString(media.FileId)
            + (string.IsNullOrEmpty(media.Token) ? "" : "?token=" + Uri.EscapeDataString(media.Token)));
    }
    private static bool ValidMediaId(string? id) => id is { Length: > 0 and <= 512 } && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]+\z");
    private static void ValidateSupportMedia(SupportMedia[]? media)
    {
        if (media is { Length: > 10 } || media?.Any(m => !ValidMediaId(m.FileId) || m.Type is not ("photo" or "video" or "document")) == true)
            throw new IOException("Можно прикрепить до 10 файлов.");
    }
    private static string TicketRoute(long id) => id > 0 ? "tickets/" + id.ToString(CultureInfo.InvariantCulture)
        : throw new IOException("Выберите обращение.");
}
