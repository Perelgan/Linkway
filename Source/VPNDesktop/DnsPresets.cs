namespace VPNDesktop;

internal sealed record DnsPreset(string Label, string Protocol = "", string Address = "", int Port = 0, string Path = "");

internal static class DnsPresets
{
    // Provider documentation: dns.yandex.ru, developers.cloudflare.com/1.1.1.1,
    // developers.google.com/speed/public-dns/docs/secure-transports.
    public static DnsPreset[] All { get; } =
    [
        new("Свой DNS-сервер"),
        new("Cloudflare · 1.1.1.1", "udp", "1.1.1.1", 53),
        new("Cloudflare · 1.0.0.1", "udp", "1.0.0.1", 53),
        new("Cloudflare · DoH", "https", "cloudflare-dns.com", 443, "/dns-query"),
        new("Cloudflare · DoT", "tls", "one.one.one.one", 853),
        new("Google · 8.8.8.8", "udp", "8.8.8.8", 53),
        new("Google · 8.8.4.4", "udp", "8.8.4.4", 53),
        new("Google · DoH", "https", "dns.google", 443, "/dns-query"),
        new("Google · DoT", "tls", "dns.google", 853),
        new("Яндекс Базовый · 77.88.8.8", "udp", "77.88.8.8", 53),
        new("Яндекс Базовый · 77.88.8.1", "udp", "77.88.8.1", 53),
        new("Яндекс Базовый · DoH", "https", "common.dot.dns.yandex.net", 443, "/dns-query"),
        new("Яндекс Базовый · DoT", "tls", "common.dot.dns.yandex.net", 853)
    ];
}
