using System.IO;
using System.Net;

namespace VPNDesktop;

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
        foreach (var (domain, resolver) in policies.OrderByDescending(pair => pair.Key.Length))
            rules.Add(new { domain_suffix = new[] { domain[2..] }, action = "route", server = Add(resolver) });
        string[] defaults = resolvers.Select(Add).Distinct(StringComparer.Ordinal).ToArray();
        // 1.14 race actions keep every configured upstream in use, accepting the first valid answer.
        foreach (string tag in defaults.SkipLast(1))
        {
            rules.Add(new { action = "evaluate", server = tag, tag, speculative = true });
            rules.Add(new { match_response = tag, response_rcode = new[] { "NOERROR", "NXDOMAIN" }, action = "respond", race = true });
        }
        rules.Add(new { action = "route", server = defaults[^1], speculative = defaults.Length > 1 });
        return new { servers, rules, final = defaults[0], independent_cache = true };

        string Add(string resolver)
        {
            if (tags.TryGetValue(resolver, out string? existing))
                return existing;
            string suffix = "#" + RoutingConfig.Main;
            if (!resolver.EndsWith(suffix, StringComparison.Ordinal))
                throw new IOException("Некорректный маршрут DNS sing-box.");
            string address = resolver[..^suffix.Length];
            string tag = "Linkway-DNS-" + tags.Count;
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
                if (uri.Scheme is not ("udp" or "https" or "tls"))
                    throw new IOException("Неподдерживаемый тип DNS sing-box.");
                int port = uri.Port < 0 ? uri.Scheme == "https" ? 443 : uri.Scheme == "tls" ? 853 : 53 : uri.Port;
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
