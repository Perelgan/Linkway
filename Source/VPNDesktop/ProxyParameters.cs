using System.IO;
using System.Globalization;
using System.Text.Json;
using System.Web;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace VPNDesktop;

internal static class ProxyParameters
{
    private const string Main = RoutingConfig.Main;
    internal static Dictionary<string, object> Read(string content, string name, PerformanceOptions? performance = null)
    {
        content = content.Trim().TrimStart('\uFEFF');
        if (ServerEndpoint.DecodeBase64(content) is { } decoded)
            content = decoded.Trim().TrimStart('\uFEFF');
        try
        {
            var mapping = SubscriptionRouting.ReadProxyMappings(content)
                .FirstOrDefault(proxy => Field(proxy, "name") == name);
            if (mapping is not null)
                return FromYaml(mapping, performance);
        }
        catch (YamlException) { throw Unsupported(); }

        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string line in content.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Uri.TryCreate(line, UriKind.Absolute, out var link) || link.Port < 1 || link.Host.Length == 0)
                continue;
            string label = link.Fragment.Length > 1 ? Uri.UnescapeDataString(link.Fragment[1..]) : $"{link.IdnHost}:{link.Port}";
            int occurrence = names.GetValueOrDefault(label);
            names[label] = occurrence + 1;
            if ((occurrence == 0 ? label : $"{label}-{occurrence:D2}") == name)
                return FromLink(link);
        }
        throw Unsupported();
    }

    private static Dictionary<string, object> FromYaml(YamlMappingNode proxy, PerformanceOptions? performance)
    {
        string Get(string key) => Field(proxy, key);
        string type = Get("type") switch
        {
            "ss" => "shadowsocks",
            "socks5" => "socks",
            "http" or "vless" or "vmess" or "trojan" or "hysteria2" => Get("type"),
            _ => throw Unsupported()
        };
        if (proxy.Children.Keys.OfType<YamlScalarNode>().Any(key => key.Value is not
            ("name" or "type" or "server" or "port" or "udp" or "uuid" or "flow" or "network" or "tls" or "servername" or
             "sni" or "skip-cert-verify" or "client-fingerprint" or "reality-opts" or "ws-opts" or "grpc-opts" or "xhttp-opts" or "alpn" or
             "username" or "password" or "cipher" or "alterId" or "packet-encoding" or "smux")) ||
            Get("packet-encoding") is not ("" or "xudp" or "packetaddr"))
            throw Unsupported();

        var result = Endpoint(type, Get("server"), Get("port"));
        if (Get("udp") == "false" && type is "vless" or "vmess" or "trojan" or "shadowsocks" or "hysteria2")
            result["network"] = "tcp";
        Credentials(result, type, Get);
        var reality = Child(proxy, "reality-opts") as YamlMappingNode;
        if (reality is not null && (Field(reality, "public-key").Length == 0 ||
            reality.Children.Keys.OfType<YamlScalarNode>().Any(key => key.Value is not ("public-key" or "short-id"))))
            throw Unsupported();
        var tls = Tls(Get("tls") == "true" || type is "trojan" or "hysteria2" || reality is not null,
            type == "vless" || type == "vmess" ? Get("servername") : Get("sni"), Get("skip-cert-verify") == "true",
            Get("client-fingerprint"), Field(reality, "public-key"), Field(reality, "short-id"));
        if (tls is not null)
        {
            if (Child(proxy, "alpn") is YamlSequenceNode alpn)
                tls["alpn"] = alpn.Children.OfType<YamlScalarNode>().Select(item => item.Value).ToArray();
            result["tls"] = tls;
        }
        var xhttp = Child(proxy, "xhttp-opts") as YamlMappingNode;
        if (xhttp is not null)
        {
            if (xhttp.Children.Keys.OfType<YamlScalarNode>().Any(key => key.Value is not ("host" or "path" or "mode" or "reuse-settings")))
                throw Unsupported();
            var xhttpTransport = new Dictionary<string, object> { ["type"] = "xhttp", ["host"] = Field(xhttp, "host"),
                ["path"] = Field(xhttp, "path"), ["mode"] = Field(xhttp, "mode") is { Length: > 0 } mode ? mode : "auto" };
            if (performance?.Multiplex is null or MultiplexMode.Subscription && Child(xhttp, "reuse-settings") is YamlMappingNode reuse)
                xhttpTransport["xmux"] = ReadMuxFields(reuse, xhttp: true);
            result["transport"] = xhttpTransport;
        }
        var ws = Child(proxy, "ws-opts") as YamlMappingNode;
        var grpc = Child(proxy, "grpc-opts") as YamlMappingNode;
        var headers = Child(ws, "headers") as YamlMappingNode;
        if (Field(ws, "max-early-data").Length != 0 || Field(ws, "early-data-header-name").Length != 0)
            throw Unsupported();
        if (Transport(Get("network") == "xhttp" ? "" : Get("network"), Field(ws, "path"), Field(headers, "Host"), Field(grpc, "grpc-service-name")) is { } transport)
            result["transport"] = transport;
        if (Get("network") == "xhttp" && xhttp is null)
            result["transport"] = new { type = "xhttp", host = "", path = "/", mode = "auto" };
        if (performance?.Multiplex is null or MultiplexMode.Subscription && Child(proxy, "smux") is YamlMappingNode smux)
            result["multiplex"] = ReadMuxFields(smux, xhttp: false);
        return result;
    }

    private static Dictionary<string, object> ReadMuxFields(YamlMappingNode mapping, bool xhttp)
    {
        var result = new Dictionary<string, object>();
        foreach (var pair in mapping.Children)
        {
            string key = (pair.Key as YamlScalarNode)?.Value ?? throw Unsupported();
            string value = (pair.Value as YamlScalarNode)?.Value ?? throw Unsupported();
            if (xhttp)
            {
                string target = key switch { "max-concurrency" => "maxConcurrency", "max-connections" => "maxConnections",
                    "c-max-reuse-times" => "cMaxReuseTimes", "h-max-request-times" => "hMaxRequestTimes",
                    "h-max-reusable-secs" => "hMaxReusableSecs", "h-keep-alive-period" => "hKeepAlivePeriod", _ => throw Unsupported() };
                result[target] = key == "h-keep-alive-period" ? int.Parse(value, CultureInfo.InvariantCulture) : value;
            }
            else
            {
                if (key is not ("enabled" or "protocol" or "max-connections" or "min-streams" or "max-streams" or "padding"))
                    throw Unsupported();
                result[key.Replace('-', '_')] = key is "enabled" or "padding" ? bool.Parse(value)
                    : key == "protocol" ? value : int.Parse(value, CultureInfo.InvariantCulture);
            }
        }
        return result;
    }

    private static Dictionary<string, object> FromLink(Uri link)
    {
        var query = HttpUtility.ParseQueryString(link.Query);
        if (link.Scheme is not ("vless" or "trojan") ||
            query.AllKeys.Any(key => key is not ("type" or "security" or "sni" or "fp" or "pbk" or "sid" or "spx" or
                "flow" or "path" or "host" or "serviceName" or "encryption" or "alpn" or "headerType" or "allowInsecure" or "mode")) ||
            query["encryption"] is not (null or "" or "none") || query["headerType"] is not (null or "" or "none"))
            throw Unsupported();
        string security = query["security"] ?? (link.Scheme == "trojan" ? "tls" : "none");
        if (security is not ("none" or "tls" or "reality") ||
            (security == "reality" && string.IsNullOrEmpty(query["pbk"])))
            throw Unsupported();
        string user = Uri.UnescapeDataString(link.UserInfo);
        var result = Endpoint(link.Scheme, link.IdnHost, link.Port.ToString(CultureInfo.InvariantCulture));
        Credentials(result, link.Scheme, key => key is "uuid" or "password" ? user : query[key] ?? "");
        if (Tls(security != "none", query["sni"] ?? "", query["allowInsecure"] is "1" or "true", query["fp"] ?? "",
            security == "reality" ? query["pbk"]! : "", query["sid"] ?? "") is { } tls)
        {
            if (query["alpn"] is { Length: > 0 } alpn)
                tls["alpn"] = alpn.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            result["tls"] = tls;
        }
        if (query["type"] == "xhttp")
            result["transport"] = new { type = "xhttp", host = query["host"] ?? "", path = query["path"] ?? "/", mode = query["mode"] ?? "auto" };
        if (Transport(query["type"] == "xhttp" ? "" : query["type"] ?? "", query["path"] ?? "", query["host"] ?? "", query["serviceName"] ?? "") is { } transport)
            result["transport"] = transport;
        return result;
    }

    private static Dictionary<string, object> Endpoint(string type, string host, string port)
    {
        var endpoint = ServerEndpoint.Create(host, port, type) ?? throw Unsupported();
        return new() { ["type"] = type, ["tag"] = Main, ["server"] = endpoint.Host, ["server_port"] = endpoint.Port };
    }

    private static void Credentials(Dictionary<string, object> result, string type, Func<string, string> get)
    {
        if (type is "vless" or "vmess")
        {
            if (!Guid.TryParse(get("uuid"), out var id))
                throw Unsupported();
            result["uuid"] = id;
            if (get("packet-encoding") is { Length: > 0 } encoding)
                result["packet_encoding"] = encoding;
        }
        if (type == "vless" && get("flow") is { Length: > 0 } flow)
            result["flow"] = flow;
        if (type == "vmess")
        {
            result["security"] = get("cipher") is { Length: > 0 } cipher ? cipher : "auto";
            if (int.TryParse(get("alterId"), out int alterId))
                result["alter_id"] = alterId;
        }
        if (type is "shadowsocks" or "trojan" or "hysteria2")
            result["password"] = get("password") is { Length: > 0 } password ? password : throw Unsupported();
        if (type == "shadowsocks")
            result["method"] = get("cipher") is { Length: > 0 } method ? method : throw Unsupported();
        if (type is "http" or "socks" && get("username") is { Length: > 0 } username)
        {
            result["username"] = username;
            result["password"] = get("password");
        }
    }

    private static Dictionary<string, object>? Tls(bool enabled, string serverName, bool insecure, string fingerprint,
        string publicKey, string shortId)
    {
        if (!enabled)
            return null;
        var tls = new Dictionary<string, object> { ["enabled"] = true };
        if (serverName.Length > 0)
            tls["server_name"] = serverName;
        if (insecure)
            tls["insecure"] = true;
        if (fingerprint.Length > 0 || publicKey.Length > 0)
            tls["utls"] = new { enabled = true, fingerprint = fingerprint.Length > 0 ? fingerprint : "chrome" };
        if (publicKey.Length > 0)
            tls["reality"] = new { enabled = true, public_key = publicKey, short_id = shortId };
        return tls;
    }

    private static object? Transport(string network, string path, string host, string service) => network switch
    {
        "" or "tcp" or "raw" => null,
        "ws" => new { type = "ws", path = path.Length > 0 ? path : "/", headers = host.Length > 0 ?
            new Dictionary<string, string> { ["Host"] = host } : new Dictionary<string, string>() },
        "grpc" => new { type = "grpc", service_name = service },
        _ => throw Unsupported()
    };

    private static YamlNode? Child(YamlMappingNode? map, string key) =>
        map is not null && map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;
    private static string Field(YamlMappingNode? map, string key) => (Child(map, key) as YamlScalarNode)?.Value ?? "";
    private static IOException Unsupported() => new("Не удалось преобразовать параметры выбранного сервера для выбранного ядра. Проверьте поддержку протокола и транспорта.");
}

