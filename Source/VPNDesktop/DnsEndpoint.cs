using System.Globalization;
using System.IO;
using System.Net;

namespace VPNDesktop;

internal static class DnsEndpoint
{
    public static Uri Identity(string input)
    {
        string normalized = Normalize(input);
        if (IPAddress.TryParse(normalized, out _)) return new Uri(Compose("udp", normalized, "53", ""));
        var uri = new Uri(normalized);
        int port = uri.Port < 0 ? DefaultPort(uri.Scheme) : uri.Port;
        return new Uri(Compose(uri.Scheme, uri.IdnHost, port.ToString(CultureInfo.InvariantCulture), uri.PathAndQuery));
    }

    public static int DefaultPort(string protocol) => protocol switch
    {
        "udp" or "tcp" => 53,
        "https" => 443,
        "tls" or "quic" => 853,
        _ => throw new IOException("Выберите DNS (UDP), DNS (TCP), DoH, DoT или DoQ.")
    };

    public static string Compose(string protocol, string host, string portText, string path)
    {
        host = host.Trim().Trim('[', ']');
        if (host.Length == 0 || host.Contains('%') || host.Any(char.IsWhiteSpace) ||
            Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new IOException("Введите IP-адрес или доменное имя DNS-сервера без префикса и пути.");
        int port = DefaultPort(protocol);
        if ((portText.Trim().Length > 0 && !int.TryParse(portText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port)) || port is < 1 or > 65535)
            throw new IOException("Порт DNS должен быть числом от 1 до 65535.");
        string authority = host.Contains(':') ? $"[{host}]" : host;
        path = path.Trim();
        if (protocol == "https")
        {
            if (path.Length == 0) path = "/dns-query";
            if (!path.StartsWith('/') || path.Any(char.IsWhiteSpace) || path.Contains('#'))
                throw new IOException("Путь DoH должен начинаться с / и не содержать пробелов или #.");
        }
        else path = "";
        return Normalize($"{protocol}://{authority}:{port}{path}");
    }

    public static string Normalize(string input)
    {
        input = input.Trim();
        if (!input.Contains('%') && IPAddress.TryParse(input, out var ip))
            return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"udp://[{ip}]:53" : ip.ToString();
        if (!input.Any(char.IsWhiteSpace) && Uri.TryCreate(input, UriKind.Absolute, out var uri) &&
            uri.Scheme is "udp" or "tcp" or "https" or "tls" or "quic" &&
            uri.Host.Length > 0 && !uri.Host.Contains('%') && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
            Uri.CheckHostName(uri.IdnHost.Trim('[', ']')) != UriHostNameType.Unknown && uri.Port != 0)
        {
            if (uri.Scheme == "https") return uri.AbsoluteUri;
            if (uri.AbsolutePath is "" or "/" && uri.Query.Length == 0)
                return uri.GetLeftPart(UriPartial.Authority);
        }
        throw new IOException("Укажите IP-адрес либо адрес udp://, tcp://, https:// (DoH), tls:// (DoT) или quic:// (DoQ).");
    }
}
