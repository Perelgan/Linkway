using System.Text.Json;
using VPNDesktop;

internal static class DnsConfigChecks
{
    public static void Run()
    {
        var network = new NetworkOptions(Resolvers: "9.9.9.9\nhttps://dns.example:8443/custom-dns\ntls://dns.example:8853\n2001:4860:4860::8888",
            DomainResolvers: "example.org=tls://1.0.0.1\nsub.example.org=https://dns.example/dns-query");
        var dns = JsonSerializer.SerializeToElement(SingBoxDns.Build(network));
        var servers = dns.GetProperty("servers").EnumerateArray().ToArray();
        var rules = dns.GetProperty("rules").EnumerateArray().ToArray();
        Require(servers.Length == 7, "All configured DNS servers must be retained.");
        Require(servers[0].GetProperty("tag").GetString() == "bootstrap" && !servers[0].TryGetProperty("detour", out _),
            "Bootstrap resolution must remain independent of the VPN server.");
        Require(servers.Skip(1).All(server => server.GetProperty("detour").GetString() == RoutingConfig.Main),
            "User DNS queries must use the selected VPN route.");
        Require(servers.Skip(1).Any(server => server.GetProperty("type").GetString() == "https" &&
            server.GetProperty("server_port").GetInt32() == 8443 && server.GetProperty("path").GetString() == "/custom-dns"),
            "Custom DoH port and path were lost.");
        Require(servers.Any(server => server.GetProperty("type").GetString() == "tls" &&
            server.GetProperty("server_port").GetInt32() == 8853), "Custom DoT port was lost.");
        Require(servers.Any(server => server.GetProperty("server").GetString() == "2001:4860:4860::8888" &&
            server.GetProperty("type").GetString() == "udp"), "IPv6 DNS was not converted.");
        Require(rules[0].GetProperty("domain_suffix")[0].GetString() == "sub.example.org" &&
            rules[1].GetProperty("domain_suffix")[0].GetString() == "example.org", "Specific DNS overrides must precede parent domains.");
        Require(rules.Count(rule => rule.GetProperty("action").GetString() == "evaluate") == 4 &&
            rules.Count(rule => rule.TryGetProperty("race", out var race) && race.GetBoolean()) == 8,
            "Additional DNS servers must participate instead of being silently ignored.");
        var known = servers.Select(server => server.GetProperty("tag").GetString()).ToHashSet();
        Require(known.Contains(dns.GetProperty("final").GetString()) && rules.Where(rule => rule.TryGetProperty("server", out _))
            .All(rule => known.Contains(rule.GetProperty("server").GetString())), "A DNS rule references a missing server.");
        var defaults = JsonSerializer.SerializeToElement(SingBoxDns.Build(null));
        Require(defaults.GetProperty("servers").GetArrayLength() == 2 && defaults.GetProperty("rules").GetArrayLength() == 1,
            "Empty settings must keep the default DoH resolver.");
        bool rejected = false;
        try { _ = SingBoxDns.Build(new(Resolvers: "https://dns.example:0/dns-query")); }
        catch (System.IO.IOException) { rejected = true; }
        Require(rejected, "Invalid DNS ports must fail before connecting.");
        var pair = new NetworkOptions(Resolvers: "https://cloudflare-dns.com/dns-query\nhttps://dns.google/dns-query",
            DomainResolvers: "example.org=tls://one.one.one.one:853 | tls://dns.google:853");
        var parsed = pair.ParseDns("", RoutingConfig.Main);
        Require(parsed.Resolvers.Length == 2 && parsed.Policies["+.example.org"].Length == 2,
            "Both default and domain-specific pairs must retain both upstreams.");
        Require(JsonSerializer.Deserialize<NetworkOptions>(JsonSerializer.Serialize(pair)) == pair,
            "The DNS pair must survive settings persistence.");
        var pairDns = JsonSerializer.SerializeToElement(SingBoxDns.Build(pair));
        var pairRules = pairDns.GetProperty("rules").EnumerateArray().ToArray();
        Require(pairRules.Count(rule => rule.GetProperty("action").GetString() == "evaluate") == 4 &&
            pairRules.Count(rule => rule.TryGetProperty("race", out var race) && race.GetBoolean()) == 8 &&
            pairRules.Where(rule => rule.GetProperty("action").GetString() == "evaluate").Select(rule => rule.GetProperty("tag").GetString()).Distinct().Count() == 4,
            "Every member of both pairs must race with a distinct response tag.");
        foreach (string badPair in new[] { "example.org=tls://dns.google | ", "example.org=tls://dns.google | tls://bad.example#DIRECT" })
        {
            rejected = false;
            try { _ = (pair with { DomainResolvers = badPair }).ParseDns("", RoutingConfig.Main); }
            catch (System.IO.IOException) { rejected = true; }
            Require(rejected, "Invalid backup DNS must fail domain pair validation.");
        }
        var entries = new[] { "https", "tls", "quic", "udp", "tcp" }
            .Select(protocol => DnsEndpoint.Compose(protocol, "dns.example", "", "/custom-dns")).ToArray();
        var protocols = JsonSerializer.SerializeToElement(SingBoxDns.Build(new(Resolvers: string.Join('\n', entries))))
            .GetProperty("servers").EnumerateArray().Skip(1).ToArray();
        Require(protocols.Select(server => server.GetProperty("type").GetString()).SequenceEqual(new[] { "https", "tls", "quic", "udp", "tcp" }),
            "All five protocol choices must reach the sing-box adapter.");
        Require(protocols.Select(server => server.GetProperty("server_port").GetInt32()).SequenceEqual(new[] { 443, 853, 853, 53, 53 }),
            "Protocol default ports are incorrect.");
        Require(protocols[0].GetProperty("path").GetString() == "/custom-dns", "The DoH builder lost its path.");
        var ipv6 = new Uri(DnsEndpoint.Compose("tcp", "2001:4860:4860::8888", "5353", ""));
        Require(ipv6.Port == 5353 && ipv6.Host.Trim('[', ']') == "2001:4860:4860::8888", "IPv6 custom port was not preserved.");
        foreach (string port in new[] { "0", "65536", "-1", "abc" })
        {
            rejected = false;
            try { _ = DnsEndpoint.Compose("tls", "dns.example", port, ""); }
            catch (System.IO.IOException) { rejected = true; }
            Require(rejected, "The DNS builder accepted an invalid port: " + port);
        }
        Console.WriteLine("PASS sing-box DNS conversion: UDP, IPv6, DoH, DoT, domain overrides, multiple resolvers and validation (no core started)");
        Console.WriteLine("PASS DNS protocol builder: DoH, DoT, DoQ, UDP, TCP, default/custom ports and IPv6 (no core started)");
    }

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }
}
