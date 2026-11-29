namespace VPNDesktop;

internal sealed record DnsPreset(string Key, string Label, string Address = "");

internal static class DnsPresets
{
    // Official endpoints: developers.cloudflare.com/1.1.1.1/encryption,
    // developers.google.com/speed/public-dns/docs/secure-transports, dns.yandex.ru.
    public static DnsPreset[] ForProtocol(string protocol) => protocol switch
    {
        "udp" or "tcp" =>
        [
            new("custom", "Свой DNS-сервер"),
            new("cloudflare", "Cloudflare · 1.1.1.1", "1.1.1.1"),
            new("cloudflare-secondary", "Cloudflare · 1.0.0.1", "1.0.0.1"),
            new("google", "Google · 8.8.8.8", "8.8.8.8"),
            new("google-secondary", "Google · 8.8.4.4", "8.8.4.4"),
            new("yandex", "Яндекс Базовый · 77.88.8.8", "77.88.8.8"),
            new("yandex-secondary", "Яндекс Базовый · 77.88.8.1", "77.88.8.1")
        ],
        "https" or "tls" =>
        [
            new("custom", "Свой DNS-сервер"),
            new("cloudflare", "Cloudflare", protocol == "https" ? "cloudflare-dns.com" : "one.one.one.one"),
            new("google", "Google", "dns.google"),
            new("yandex", "Яндекс Базовый", "common.dot.dns.yandex.net")
        ],
        // DoQ support must be confirmed by the operator.
        _ => [new("custom", "Свой DNS-сервер")]
    };
}
