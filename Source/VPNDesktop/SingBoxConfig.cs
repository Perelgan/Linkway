using System.Text.Json;

namespace VPNDesktop;

internal static class SingBoxConfig
{
    internal const string Main = RoutingConfig.Main;
    internal const string Direct = "DIRECT";

    public static string Build(HostedConfiguration config, int port, int controller, string secret,
        IReadOnlyDictionary<string, string[]>? loadedRuleSets = null)
    {
        var plan = UnifiedRoutingPlan.Build(port, controller, secret, config.Source.Restore(), config.Node,
            config.Sources.Select(source => source.Restore()), config.Routing, config.BypassLan, config.Network);
        config.LocalProxy.Validate();
        var inbounds = new List<object> { new { type = "mixed", listen = "127.0.0.1", listen_port = port,
            users = new[] { new { username = config.LocalProxy.Username, password = config.LocalProxy.Password } } } };
        var performance = config.Network?.Performance ?? new();
        performance.Validate();
        if (config.Tun)
        {
            var tun = new Dictionary<string, object> { ["type"] = "tun", ["interface_name"] = RoutingConfig.TunDevice,
                ["address"] = new[] { "172.19.0.1/30", "fdfe:dcba:9876::1/126" }, ["auto_route"] = true,
                ["strict_route"] = true, ["stack"] = performance.StackName, ["dns_mode"] = "hijack" };
            if (performance.Mtu != 0) tun["mtu"] = performance.Mtu;
            tun["route_exclude_address"] = config.BypassLan ? LocalNetworkPolicy.Networks.ToArray() : Array.Empty<string>();
            inbounds.Add(tun);
        }
        var rules = SingBoxRouting.Rules(plan, config.Tun);
        var ruleSets = UnifiedRuleSets.Compile(plan, loadedRuleSets);
        return JsonSerializer.Serialize(new
        {
            log = new { level = "warn" },
            inbounds,
            dns = SingBoxDns.Build(config.Network),
            outbounds = SingBoxRouting.Outbounds(plan, performance),
            route = new { rules, final = Main, rule_set = ruleSets, find_process = true, auto_detect_interface = true, default_domain_resolver = "bootstrap" },
            experimental = new { clash_api = new { external_controller = $"127.0.0.1:{controller}", secret } }
        });
    }
}
