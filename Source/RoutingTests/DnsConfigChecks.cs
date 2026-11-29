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
        Require(rules.Count(rule => rule.GetProperty("action").GetString() == "evaluate") == 3 &&
            rules.Count(rule => rule.TryGetProperty("race", out var race) && race.GetBoolean()) == 3,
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
        Console.WriteLine("PASS sing-box DNS conversion: UDP, IPv6, DoH, DoT, domain overrides, multiple resolvers and validation (no core started)");
    }

    private static void Require(bool result, string message)
    {
        if (!result) throw new InvalidOperationException(message);
    }
}
