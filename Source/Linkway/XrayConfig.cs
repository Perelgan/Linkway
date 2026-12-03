using System.IO;
using System.Text.Json;

namespace Linkway;

internal static class XrayConfig
{
    public static string Build(HostedConfiguration config, int port, int metrics,
        IReadOnlyDictionary<string, string[]>? ruleSets = null)
    {
        var plan = UnifiedRoutingPlan.Build(port, metrics, "", config.Source.Restore(), config.Node,
            config.Sources.Select(source => source.Restore()), config.Routing, config.BypassLan, config.Network);
        var groups = plan.Groups.ToDictionary(group => group.Tag, StringComparer.Ordinal);
        var performance = config.Network?.Performance ?? new();
        performance.Validate();
        var outbounds = plan.Servers.Select(pair => Outbound(pair.Key,
            ProxyParameters.Read(pair.Value.Source.Content, pair.Value.Node, performance), performance)).ToList();
        outbounds.Add(new { tag = "DIRECT", protocol = "freedom", settings = new { } });
        outbounds.Add(new { tag = "REJECT", protocol = "blackhole", settings = new { } });
        outbounds.Add(new { tag = "VPNDesktop-DNS", protocol = "dns", settings = new { } });
        var rules = new List<Dictionary<string, object>>();
        if (config.Tun)
            rules.Add(new() { ["type"] = "field", ["port"] = "53", ["outboundTag"] = "VPNDesktop-DNS" });
        var balancers = new Dictionary<string, object>();
        var observed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in plan.Rules)
        {
            string destination = Resolve(rule.Destination);
            bool balanced = groups.TryGetValue(destination, out var group) && group.Strategy != "select";
            if (balanced && !balancers.ContainsKey(destination))
            {
                if (group!.Strategy is not ("url-test" or "load-balance"))
                    throw Unsupported("автоматическая группа " + group.Strategy);
                var members = group.Members.Select(Resolve).ToArray();
                if (members.Any(member => groups.ContainsKey(member)))
                    throw Unsupported("вложенная автоматическая группа");
                observed.UnionWith(members);
                balancers.Add(destination, new { tag = destination, selector = members.Select(tag => tag + "-xray").ToArray(),
                    fallbackTag = "REJECT", strategy = new { type = group.Strategy == "url-test" ? "leastPing" : "roundRobin" } });
            }
            foreach (var fields in Conditions(rule.Condition, plan, ruleSets, 0))
            {
                fields["type"] = "field";
                if (fields.Count == 1)
                    fields["network"] = "tcp,udp";
                fields[balanced ? "balancerTag" : "outboundTag"] =
                    balanced || destination is "DIRECT" or "REJECT" or "VPNDesktop-DNS" ? destination : destination + "-xray";
                rules.Add(fields);
                if (rules.Count > 200000)
                    throw new IOException("Слишком много правил для Xray.");
            }
        }
        config.LocalProxy.Validate();
        var inbounds = new List<object>
        {
            new { tag = "Linkway-HTTP", listen = "127.0.0.1", port, protocol = "http", settings = new { accounts = new[] { new { user = config.LocalProxy.Username, pass = config.LocalProxy.Password } } },
                sniffing = new { enabled = true, destOverride = new[] { "http", "tls", "quic" }, routeOnly = true } }
        };
        if (config.Tun)
            inbounds.Add(new { tag = "Linkway-TUN", protocol = "tun", settings = new
            {
                name = RoutingConfig.TunDevice, mtu = performance.Mtu == 0 ? 1500 : performance.Mtu,
                gateway = new[] { "172.19.0.1/30", "fdfe:dcba:9876::1/126" },
                dns = new[] { "1.1.1.1" }, autoSystemRoutingTable = new[] { "0.0.0.0/0", "::/0" },
                autoOutboundsInterface = "auto", autoSystemWfpBlockLeak = new[] { "dns", "misconfigtun" }
            }, sniffing = new { enabled = true, destOverride = new[] { "http", "tls", "quic" }, routeOnly = true } });
        var output = new Dictionary<string, object>
        {
            ["log"] = new { loglevel = "warning" },
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
            ["routing"] = new { domainStrategy = "IPIfNonMatch", rules, balancers = balancers.Values.ToArray() },
            ["dns"] = new { servers = new[] { "https://1.1.1.1/dns-query" } },
            ["stats"] = new { },
            ["policy"] = new { system = new { statsInboundUplink = true, statsInboundDownlink = true,
                statsOutboundUplink = true, statsOutboundDownlink = true } },
            ["metrics"] = new { listen = $"127.0.0.1:{metrics}" }
        };
        if (observed.Count > 0)
            output["observatory"] = new { subjectSelector = observed.Select(tag => tag + "-xray").ToArray(),
                probeURL = "https://www.gstatic.com/generate_204", probeInterval = "30s", enableConcurrency = true };
        return JsonSerializer.Serialize(output);

        string Resolve(string destination)
        {
            if (destination == "REJECT-DROP")
                return "REJECT";
            for (int depth = 0; depth < 64 && groups.TryGetValue(destination, out var group) && group.Strategy == "select"; depth++)
            {
                if (group.Members.Length != 1)
                    throw Unsupported("группа с несколькими ручными назначениями");
                destination = group.Members[0];
            }
            return destination;
        }
    }

    private static IEnumerable<Dictionary<string, object>> Conditions(RoutingCondition condition, UnifiedRoutingPlan plan,
        IReadOnlyDictionary<string, string[]>? loaded, int depth)
    {
        if (depth > 32)
            throw new IOException("Слишком глубокое условие Xray.");
        if (condition.Kind == "RULE-SET")
        {
            var provider = plan.RuleSets[condition.Value];
            string[] lines = loaded?.GetValueOrDefault(condition.Value) ??
                (provider.TryGetProperty("payload", out var payload) ? payload.EnumerateArray().Select(item => item.GetString()!).ToArray() : []);
            return UnifiedRuleSets.MergeAlternatives(lines.SelectMany(line => Conditions(
                UnifiedRuleSets.ParseProviderRule(line, provider.GetProperty("behavior").GetString()!), plan, loaded, depth + 1)));
        }
        if (condition.Kind == "OR")
            return condition.Children.SelectMany(child => Conditions(child, plan, loaded, depth + 1)).ToArray();
        if (condition.Kind == "AND")
        {
            var result = new List<Dictionary<string, object>> { new() };
            foreach (var child in condition.Children)
            {
                var next = new List<Dictionary<string, object>>();
                foreach (var prefix in result)
                foreach (var suffix in Conditions(child, plan, loaded, depth + 1))
                {
                    if (next.Count >= 200000)
                        throw new IOException("Слишком сложное условие Xray.");
                    var fields = new Dictionary<string, object>(prefix);
                    foreach (var (key, fieldValue) in suffix)
                        if (!fields.TryAdd(key, fieldValue))
                            throw Unsupported("AND с повторяющимся типом условия");
                    next.Add(fields);
                }
                result = next;
            }
            return result;
        }
        string value = condition.Value;
        var match = new Dictionary<string, object>();
        switch (condition.Kind)
        {
            case "MATCH": break;
            case "DOMAIN": match["domain"] = new[] { "full:" + value }; break;
            case "DOMAIN-SUFFIX": match["domain"] = new[] { "domain:" + value }; break;
            case "DOMAIN-KEYWORD": match["domain"] = new[] { value }; break;
            case "DOMAIN-REGEX": match["domain"] = new[] { "regexp:" + value }; break;
            case "GEOSITE": match["domain"] = new[] { "geosite:" + value }; break;
            case "GEOIP": match["ip"] = new[] { "geoip:" + value }; break;
            case "IP-CIDR":
            case "IP-CIDR6": match["ip"] = new[] { value }; break;
            case "SRC-IP-CIDR":
            case "SRC-IP-CIDR6": match["source"] = new[] { value }; break;
            case "DST-PORT": match["port"] = value; break;
            case "SRC-PORT": match["sourcePort"] = value; break;
            case "NETWORK": match["network"] = value; break;
            case "PROCESS-NAME": match["process"] = new[] { System.IO.Path.GetFileNameWithoutExtension(value) }; break;
            case "PROCESS-PATH": match["process"] = new[] { value.Replace('\\', '/') }; break;
            default: throw Unsupported(condition.Kind);
        }
        return [match];
    }

    private static object Outbound(string tag, Dictionary<string, object> source, PerformanceOptions performance)
    {
        var proxy = JsonSerializer.SerializeToElement(source);
        string Read(string name, string fallback = "") => proxy.TryGetProperty(name, out var value) ? value.ToString() : fallback;
        string type = Read("type");
        if (Read("network") == "tcp")
            throw Unsupported("отключение UDP в параметрах этого сервера");
        if (Read("packet_encoding") is not ("" or "xudp"))
            throw Unsupported("режим пакетирования " + Read("packet_encoding"));
        string server = Read("server");
        int port = proxy.GetProperty("server_port").GetInt32();
        object settings = type switch
        {
            "vless" or "vmess" => new { vnext = new[] { new { address = server, port, users = new[] {
                new Dictionary<string, object> { ["id"] = Read("uuid"),
                    [type == "vless" ? "encryption" : "security"] = type == "vless" ? "none" : Read("security", "auto"),
                    [type == "vless" ? "flow" : "alterId"] = type == "vless" ? (object)Read("flow") :
                        proxy.TryGetProperty("alter_id", out var alter) ? alter.GetInt32() : 0 }
            } } } },
            "trojan" => new { servers = new[] { new { address = server, port, password = Read("password") } } },
            "shadowsocks" => new { servers = new[] { new { address = server, port,
                method = Read("method"), password = Read("password") } } },
            "http" or "socks" => new { servers = new[] { new { address = server, port,
                users = Read("username").Length > 0 ? new[] { new { user = Read("username"), pass = Read("password") } } : [] } } },
            _ => throw Unsupported("протокол " + type)
        };
        var stream = new Dictionary<string, object> { ["network"] = "raw" };
        if (proxy.TryGetProperty("tls", out var tls))
        {
            string TlsValue(string key, string fallback = "") => tls.TryGetProperty(key, out var value) ? value.ToString() : fallback;
            string fingerprint = tls.TryGetProperty("utls", out var utls) ? utls.GetProperty("fingerprint").GetString()! : "chrome";
            if (tls.TryGetProperty("reality", out var reality))
            {
                stream["security"] = "reality";
                stream["realitySettings"] = new { serverName = TlsValue("server_name"),
                    fingerprint, password = reality.GetProperty("public_key").GetString(),
                    shortId = reality.GetProperty("short_id").GetString() };
            }
            else
            {
                stream["security"] = "tls";
                stream["tlsSettings"] = new { serverName = TlsValue("server_name"),
                    allowInsecure = tls.TryGetProperty("insecure", out var insecure) && insecure.GetBoolean(), fingerprint,
                    alpn = tls.TryGetProperty("alpn", out var alpn) ? alpn.EnumerateArray().Select(item => item.GetString()).ToArray() : [] };
            }
        }
        if (proxy.TryGetProperty("transport", out var transport))
        {
            string network = transport.GetProperty("type").GetString()!;
            stream["network"] = network;
            if (network == "ws")
                stream["wsSettings"] = new { path = transport.GetProperty("path").GetString(), headers = transport.GetProperty("headers") };
            else if (network == "xhttp")
            {
                var xhttp = new Dictionary<string, object> { ["path"] = transport.GetProperty("path").GetString()!,
                    ["host"] = transport.GetProperty("host").GetString()!, ["mode"] = transport.GetProperty("mode").GetString()! };
                if (transport.TryGetProperty("xmux", out var xmux)) xhttp["xmux"] = xmux;
                stream["xhttpSettings"] = xhttp;
            }
            else if (network == "grpc")
                stream["grpcSettings"] = new { serviceName = transport.GetProperty("service_name").GetString() };
            else
                throw Unsupported("транспорт " + network);
        }
        var outbound = new Dictionary<string, object> { ["tag"] = tag + "-xray", ["protocol"] = type,
            ["settings"] = settings, ["streamSettings"] = stream };
        performance.ApplyXray(outbound, stream, proxy);
        return outbound;
    }

    private static IOException Unsupported(string value) => new($"Адаптер Xray пока не поддерживает «{value}». Выберите другое ядро или измените правило.");
}
