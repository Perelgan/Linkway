using System.IO;
using System.Text.Json;

namespace VPNDesktop;

// Shared resolved routing graph. A backend keeps rule order and group semantics.
internal sealed record RoutingCondition(string Kind, string Value, RoutingCondition[] Children)
{
    public static RoutingCondition Parse(string text, int depth = 0)
    {
        if (depth > 32)
            throw new IOException("Слишком глубокая вложенность условий маршрутизации.");
        int comma = text.IndexOf(',');
        string kind = comma < 0 ? text : text[..comma];
        string value = comma < 0 ? "" : text[(comma + 1)..];
        if (kind is not ("AND" or "OR" or "NOT"))
            return new(kind, value, []);
        var children = new List<RoutingCondition>();
        string body = value.Trim();
        if (body.Length < 2 || body[0] != '(' || body[^1] != ')')
            throw new IOException("Некорректное составное правило подписки.");
        body = body[1..^1];
        int level = 0, start = -1;
        for (int index = 0; index < body.Length; index++)
        {
            if (body[index] == '(' && level++ == 0)
                start = index + 1;
            else if (body[index] == ')' && --level == 0 && start >= 0)
                children.Add(Parse(body[start..index], depth + 1));
        }
        if (level != 0 || children.Count == 0 || kind == "NOT" && children.Count != 1)
            throw new IOException("Некорректное составное правило подписки.");
        return new(kind, "", children.ToArray());
    }
}

internal sealed record UnifiedRoutingRule(RoutingCondition Condition, string Destination, string Modifier);
internal sealed record UnifiedRoutingGroup(string Tag, string Strategy, string[] Members, string? TestUrl, int Interval, int Tolerance);

internal sealed class UnifiedRoutingPlan
{
    public RoutingConfig Mihomo { get; }
    public UnifiedRoutingRule[] Rules { get; }
    public UnifiedRoutingGroup[] Groups { get; }
    public IReadOnlyDictionary<string, (Profile Source, string Node)> Servers => Mihomo.ResolvedServers;
    public Dictionary<string, JsonElement> RuleSets { get; } = new(StringComparer.Ordinal);

    public static UnifiedRoutingPlan Build(int port, int controller, string secret, Profile primary, string node,
        IEnumerable<Profile> sources, RoutingProfile? profile, bool bypassLan, NetworkOptions? network = null,
        string? automaticTestUrl = null) =>
        new(RoutingConfig.Build(port, controller, secret, primary, node, sources, profile, bypassLan, network, automaticTestUrl));

    private UnifiedRoutingPlan(RoutingConfig compiled)
    {
        Mihomo = compiled;
        Rules = compiled.Rules.Select(text =>
        {
            var rule = SubscriptionRouting.ParseRule(text);
            return new UnifiedRoutingRule(RoutingCondition.Parse(rule.Match), rule.Destination, rule.Modifier);
        }).ToArray();
        using var json = JsonDocument.Parse(compiled.Payload(false));
        var root = json.RootElement;
        Groups = root.GetProperty("proxy-groups").EnumerateArray().Where(group => !group.TryGetProperty("use", out _))
            .Select(group => new UnifiedRoutingGroup(group.GetProperty("name").GetString()!,
                group.GetProperty("type").GetString()!,
                group.GetProperty("proxies").EnumerateArray().Select(item => item.GetString()!).ToArray(),
                group.TryGetProperty("url", out var url) ? url.GetString() : null,
                group.TryGetProperty("interval", out var interval) ? interval.GetInt32() : 120,
                group.TryGetProperty("tolerance", out var tolerance) ? tolerance.GetInt32() : 50)).ToArray();
        if (root.TryGetProperty("rule-providers", out var providers))
            foreach (var provider in providers.EnumerateObject())
                RuleSets.Add(provider.Name, provider.Value.Clone());
    }
}
