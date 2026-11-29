using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Web;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace VPNDesktop;

internal static class SingBoxConfig
{
    internal const string Main = "VPN";
    internal const string Direct = "DIRECT";

    public static string Build(HostedConfiguration config, int port, int controller, string secret)
    {

        if (config.Network is { RuleSets.Length: > 0 })
            throw new IOException("Пользовательские наборы правил требуют Mihomo. Очистите их перед использованием sing-box.");

        var server = new RouteServer(RouteServer.SourceKey(config.Source.Restore()), config.Node);
        var proxy = ReadOutbound(config.Source.Profile.Content, config.Node);
        var rules = new List<object>();
        if (config.Tun)
            rules.Add(new { protocol = "dns", action = "hijack-dns" });
        var inbounds = new List<object> { new { type = "mixed", listen = "127.0.0.1", listen_port = port } };
        if (config.Tun)
            inbounds.Add(new { type = "tun", interface_name = RoutingConfig.TunDevice,
                address = new[] { "172.19.0.1/30", "fdfe:dcba:9876::1/126" },
                auto_route = true, strict_route = true, stack = "mixed", dns_mode = "hijack" });
        proxy["domain_resolver"] = "bootstrap";
        if (config.BypassLan)
            rules.Add(new { ip_is_private = true, outbound = Direct });

        string final = Main;
        if (config.Routing is { } profile)
        {
            foreach (var rule in profile.Rules.Where(rule => rule.Enabled))
            {
                var match = rule.Match switch
                {
                    RouteMatch.Application => new Dictionary<string, object> { ["process_path"] = new[] { rule.Value } },
                    RouteMatch.Domain => new() { ["domain"] = new[] { rule.Value } },
                    RouteMatch.DomainSuffix => new() { ["domain_suffix"] = new[] { rule.Value } },
                    RouteMatch.Address or RouteMatch.Subnet => new() { ["ip_cidr"] = new[] { rule.Value } },
                    RouteMatch.Port when int.TryParse(rule.Value, out int number) => new() { ["port"] = new[] { number } },
                    RouteMatch.Port => new() { ["port_range"] = new[] { rule.Value.Replace('-', ':') } },
                    _ => throw new IOException("Выбранный профиль содержит условие GeoIP или GeoSite, для которого нужен Mihomo.")
                };
                if (rule.Protocol != RouteProtocol.Any)
                    match["network"] = new[] { rule.Protocol == RouteProtocol.Tcp ? "tcp" : "udp" };
                if (rule.Target.Kind == RouteKind.Reject)
                    match["action"] = "reject";
                else
                    match["outbound"] = Target(rule.Target, server);
                rules.Add(match);
            }
            final = Target(profile.Default, server);
        }

        return JsonSerializer.Serialize(new
        {
            log = new { level = "warn" },
            inbounds,
            dns = new { servers = new object[] {
                new { type = "https", tag = "bootstrap", server = "1.1.1.1", path = "/dns-query" },
                new { type = "https", tag = "remote", server = "1.1.1.1", path = "/dns-query", detour = Main }
            }, final = "remote" },
            outbounds = new object[] { proxy, new { type = "direct", tag = Direct } },
            route = new { rules, final, find_process = true, auto_detect_interface = true, default_domain_resolver = "bootstrap" },
            experimental = new { clash_api = new { external_controller = $"127.0.0.1:{controller}", secret } }
        });

        static string Target(RouteTarget target, RouteServer server) => target.Kind switch
        {
            RouteKind.Main => Main,
            RouteKind.Direct => Direct,
            RouteKind.Server when target.Server == server => Main,
            _ => throw new IOException("Этот профиль маршрутизации требует Mihomo. Для sing-box выберите основной сервер или прямой маршрут.")
        };
    }

    private static Dictionary<string, object> ReadOutbound(string content, string name)
    {
        content = content.Trim().TrimStart('\uFEFF');
        if (ServerEndpoint.DecodeBase64(content) is { } decoded)
            content = decoded.Trim().TrimStart('\uFEFF');
        try
        {
            var mapping = SubscriptionRouting.ReadProxyMappings(content)
                .FirstOrDefault(proxy => Field(proxy, "name") == name);
            if (mapping is not null)
                return FromYaml(mapping);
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

    private static Dictionary<string, object> FromYaml(YamlMappingNode proxy)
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
             "sni" or "skip-cert-verify" or "client-fingerprint" or "reality-opts" or "ws-opts" or "grpc-opts" or "alpn" or
             "username" or "password" or "cipher" or "alterId" or "packet-encoding")) ||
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
        var ws = Child(proxy, "ws-opts") as YamlMappingNode;
        var grpc = Child(proxy, "grpc-opts") as YamlMappingNode;
        var headers = Child(ws, "headers") as YamlMappingNode;
        if (Field(ws, "max-early-data").Length != 0 || Field(ws, "early-data-header-name").Length != 0)
            throw Unsupported();
        if (Transport(Get("network"), Field(ws, "path"), Field(headers, "Host"), Field(grpc, "grpc-service-name")) is { } transport)
            result["transport"] = transport;
        return result;
    }

    private static Dictionary<string, object> FromLink(Uri link)
    {
        var query = HttpUtility.ParseQueryString(link.Query);
        if (link.Scheme is not ("vless" or "trojan") ||
            query.AllKeys.Any(key => key is not ("type" or "security" or "sni" or "fp" or "pbk" or "sid" or "spx" or
                "flow" or "path" or "host" or "serviceName" or "encryption" or "alpn" or "headerType" or "allowInsecure")) ||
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
        if (Transport(query["type"] ?? "", query["path"] ?? "", query["host"] ?? "", query["serviceName"] ?? "") is { } transport)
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
    private static IOException Unsupported() => new("Не удалось преобразовать параметры выбранного сервера для sing-box. Для этого узла выберите Mihomo.");
}

