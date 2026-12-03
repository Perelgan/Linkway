using System.IO;
using System.Net;

namespace Linkway;

internal static class SingBoxDns
{
    public static object Build(NetworkOptions? options)
    {
        var (resolvers, policies) = (options ?? new()).ParseDns("https://1.1.1.1/dns-query", RoutingConfig.Main);
        var servers = new List<object>
        {
            new { type = "https", tag = "bootstrap", server = "1.1.1.1", path = "/dns-query" }
        };
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        var rules = new List<object>();
        foreach (var (domain, upstreams) in policies.OrderByDescending(pair => pair.Key.Length))
            AddRace(upstreams, domain[2..]);
        string[] defaults = AddRace(resolvers);
        return new { servers, rules, final = defaults[0], independent_cache = true };

        // 1.14 race actions keep every configured upstream in use, accepting the first valid answer.
        string[] AddRace(string[] upstreams, string? domain = null)
        {
            string[] upstreamTags = upstreams.Select(Add).Distinct(StringComparer.Ordinal).ToArray();
            if (upstreamTags.Length == 1)
            {
                AddRule(new() { ["action"] = "route", ["server"] = upstreamTags[0] });
                return upstreamTags;
            }
            foreach (string tag in upstreamTags)
            {
                string responseTag = "response-" + rules.Count;
                AddRule(new() { ["action"] = "evaluate", ["server"] = tag, ["tag"] = responseTag, ["speculative"] = true });
                foreach (string code in new[] { "NOERROR", "NXDOMAIN" })
                    AddRule(new() { ["match_response"] = responseTag, ["response_rcode"] = code, ["action"] = "respond", ["race"] = true });
            }
            // This waits for pending races and prevents a failed domain pair from using unrelated DNS.
            AddRule(new() { ["action"] = "predefined", ["rcode"] = "SERVFAIL" });
            return upstreamTags;

            void AddRule(Dictionary<string, object> rule)
            {
                if (domain is not null) rule["domain_suffix"] = new[] { domain };
                rules.Add(rule);
            }
        }

        string Add(string resolver)
        {
            if (tags.TryGetValue(resolver, out string? existing))
                return existing;
            string suffix = "#" + RoutingConfig.Main;
            if (!resolver.EndsWith(suffix, StringComparison.Ordinal))
                throw new IOException("Некорректный маршрут DNS sing-box.");
            string address = resolver[..^suffix.Length];
            string tag = "VPNDesktop-DNS-" + tags.Count;
            var server = new Dictionary<string, object> { ["tag"] = tag, ["detour"] = RoutingConfig.Main };
            if (IPAddress.TryParse(address, out var ip))
            {
                server["type"] = "udp";
                server["server"] = ip.ToString();
                server["server_port"] = 53;
            }
            else
            {
                var uri = new Uri(address, UriKind.Absolute);
                if (uri.Scheme is not ("udp" or "tcp" or "https" or "tls" or "quic"))
                    throw new IOException("Неподдерживаемый тип DNS sing-box.");
                int port = uri.Port < 0 ? DnsEndpoint.DefaultPort(uri.Scheme) : uri.Port;
                if (port is < 1 or > 65535)
                    throw new IOException("Некорректный порт DNS.");
                server["type"] = uri.Scheme;
                server["server"] = uri.IdnHost.Trim('[', ']');
                server["server_port"] = port;
                if (uri.Scheme == "https")
                    server["path"] = uri.AbsolutePath is "" or "/" ? "/dns-query" + uri.Query : uri.PathAndQuery;
            }
            tags.Add(resolver, tag);
            servers.Add(server);
            return tag;
        }
    }
}
