using System.IO;

namespace VPNDesktop;

internal static class SingBoxRouting
{
    public static Dictionary<string, object> Condition(RoutingCondition condition)
    {
        var children = condition.Children;
        if (children.Length > 0)
        {
            var logical = new Dictionary<string, object>
            {
                ["type"] = "logical",
                ["mode"] = condition.Kind == "OR" ? "or" : "and",
                ["rules"] = children.Select(Condition).ToArray()
            };
            if (condition.Kind == "NOT")
                logical["invert"] = true;
            return logical;
        }
        string value = condition.Value;
        string field = condition.Kind switch
        {
            "DOMAIN" => "domain",
            "DOMAIN-SUFFIX" => "domain_suffix",
            "DOMAIN-KEYWORD" => "domain_keyword",
            "DOMAIN-REGEX" => "domain_regex",
            "IP-CIDR" or "IP-CIDR6" => "ip_cidr",
            "SRC-IP-CIDR" or "SRC-IP-CIDR6" => "source_ip_cidr",
            "PROCESS-NAME" => "process_name",
            "PROCESS-PATH" => "process_path",
            "PROCESS-PATH-REGEX" => "process_path_regex",
            "PROCESS-NAME-REGEX" => throw Unsupported(condition.Kind),
            "NETWORK" => "network",
            "IN-TYPE" => throw Unsupported(condition.Kind),
            "RULE-SET" => "rule_set",
            "GEOIP" or "GEOSITE" when !(condition.Kind == "GEOIP" && value.Equals("private", StringComparison.OrdinalIgnoreCase)) => "rule_set",
            "DST-PORT" => value.Contains('-') ? "port_range" : "port",
            "SRC-PORT" => value.Contains('-') ? "source_port_range" : "source_port",
            "GEOIP" when value.Equals("private", StringComparison.OrdinalIgnoreCase) => "ip_is_private",
            _ => throw Unsupported(condition.Kind)
        };
        object match = field switch
        {
            "port" or "source_port" => new[] { int.Parse(value) },
            "port_range" or "source_port_range" => new[] { value.Replace('-', ':') },
            "ip_is_private" => true,
            _ => new[] { condition.Kind is "GEOIP" or "GEOSITE" ?
                "Linkway-" + condition.Kind + "-" + value.ToLowerInvariant() : value }
        };
        return new() { [field] = match };
    }

    public static object[] Outbounds(UnifiedRoutingPlan plan, PerformanceOptions? performance = null)
    {
        var output = new List<object>();
        foreach (var (tag, server) in plan.Servers)
        {
            var proxy = ProxyParameters.Read(server.Source.Content, server.Node, performance);
            if (proxy.TryGetValue("transport", out var transport) &&
                System.Text.Json.JsonSerializer.SerializeToElement(transport).GetProperty("type").GetString() == "xhttp")
                throw Unsupported("транспорт XHTTP");
            proxy["tag"] = tag;
            proxy["domain_resolver"] = "bootstrap";
            (performance ?? new()).ApplySingBox(proxy);
            output.Add(proxy);
        }
        output.Add(new { type = "direct", tag = "DIRECT" });
        // A reject-only route action is used for rules, a block outbound also permits rejected selector members.
        output.Add(new { type = "block", tag = "REJECT" });
        foreach (var group in plan.Groups)
        {
            string[] members = group.Members.Select(tag => tag == "REJECT-DROP" ? "REJECT" : tag).ToArray();
            if (members.Length == 0)
                throw new IOException("Группа подписки не содержит маршрутов.");
            if (group.Strategy is "select" or "fallback")
                output.Add(new { type = "selector", tag = group.Tag, outbounds = members, @default = members[0] });
            else if (group.Strategy == "url-test")
                output.Add(new { type = "urltest", tag = group.Tag, outbounds = members,
                    url = group.TestUrl, interval = $"{Math.Max(1, group.Interval)}s", tolerance = group.Tolerance });
            else
                throw Unsupported($"группа {group.Strategy}");
        }
        return output.ToArray();
    }

    public static object[] Rules(UnifiedRoutingPlan plan, bool tun)
    {
        var output = new List<object>();
        if (tun)
            output.Add(new { protocol = "dns", action = "hijack-dns" });
        foreach (var rule in plan.Rules)
        {
            if (rule.Modifier.Split(',', StringSplitOptions.RemoveEmptyEntries).Any(value => value != "no-resolve"))
                throw Unsupported(rule.Modifier);
            var match = rule.Condition.Kind == "MATCH" ? new Dictionary<string, object>() : Condition(rule.Condition);
            if (rule.Destination is "REJECT" or "REJECT-DROP")
                match["action"] = "reject";
            else
            {
                match["action"] = "route";
                match["outbound"] = rule.Destination;
            }
            output.Add(match);
        }
        return output.ToArray();
    }

    private static IOException Unsupported(string value) =>
        new($"Правило или стратегия «{value}» не поддерживается адаптером sing-box. Измените его в подписке или выберите Mihomo.");
}
