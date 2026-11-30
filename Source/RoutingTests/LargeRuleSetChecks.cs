using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using VPNDesktop;

internal static class LargeRuleSetChecks
{
    public static async Task RunAsync(string mrs, string singBox, string xray)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = limit.Token;
        string scratch = Path.Combine(Path.GetTempPath(), "Linkway-large-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            await using var origin = new HttpEndpoint(IPAddress.Loopback, "large-rule-match");
            string content = $$"""
                proxies:
                  - {name: Fixture, type: http, server: 127.0.0.1, port: {{origin.Port}}}
                rule-providers:
                  Large:
                    type: http
                    behavior: domain
                    format: mrs
                    url: https://rules.invalid/large.mrs
                rules: ['RULE-SET,Large,Fixture', 'MATCH,REJECT']
                """;
            var profile = new Profile(Guid.NewGuid(), "Large rules fixture", null, content, [new Node("Fixture", "Http")], "Fixture");
            var routing = RoutingProfile.Create("Large rules fixture") with { Default = new(RouteKind.Reject) };
            var plan = UnifiedRoutingPlan.Build(1, 2, "fixture", profile, "Fixture", [profile], routing, false);
            using var feed = new RuleFeed(await File.ReadAllBytesAsync(mrs, token));
            using var downloader = new HttpClient(feed);
            var loaded = await UnifiedRuleSets.LoadAsync(plan, token, downloader, scratch);
            string tag = plan.RuleSets.Keys.Single();
            string[] lines = loaded[tag];
            Require(lines.Length > 200000 && lines.All(line => line.StartsWith("+.", StringComparison.Ordinal)),
                "Real MRS with more than 200000 suffixes loads without truncation");
            var cached = await UnifiedRuleSets.LoadAsync(plan, token, downloader, scratch);
            Require(feed.Requests == 1 && cached[tag].SequenceEqual(lines), "Large converted MRS is reused from cache in full");
            Console.WriteLine($"PASS Real MRS conversion and cache retain all {lines.Length} rules");

            VerifyCompounds();
            foreach (bool sing in new[] { true, false })
            {
                var (port, metrics) = Mihomo.GetPorts();
                var hostedSource = HostedSource.From(profile);
                var config = new HostedConfiguration(hostedSource, "Fixture", [hostedSource], routing, null,
                    false, false, false, sing ? CoreKind.SingBox : CoreKind.Xray);
                string payload = sing ? SingBoxConfig.Build(config, port, metrics, "fixture", loaded)
                    : XrayConfig.Build(config, port, metrics, loaded);
                using (var json = JsonDocument.Parse(payload))
                {
                    var values = sing ? json.RootElement.GetProperty("route").GetProperty("rule_set")[0].GetProperty("rules")[0].GetProperty("domain_suffix")
                        : json.RootElement.GetProperty("routing").GetProperty("rules").EnumerateArray().First(rule =>
                            rule.TryGetProperty("domain", out var domains) && domains.GetArrayLength() == lines.Length).GetProperty("domain");
                    Require(values.GetArrayLength() == lines.Length && values.EnumerateArray().Select(value => value.GetString()).SequenceEqual(
                        lines.Select(line => (sing ? "" : "domain:") + line[2..])), "Every source suffix survives backend compilation");
                    if (sing)
                        Require(json.RootElement.GetProperty("route").GetProperty("rule_set")[0].GetProperty("rules").GetArrayLength() == 1,
                            "sing-box compiles suffixes into one array instead of one object per domain");
                    else
                        Require(json.RootElement.GetProperty("routing").GetProperty("rules").GetArrayLength() < 10,
                            "Xray compiles the full provider without exceeding its expanded-rule guard");
                }
                string configPath = Path.Combine(scratch, sing ? "sing.json" : "xray.json");
                await File.WriteAllTextAsync(configPath, payload, token);
                var start = new ProcessStartInfo(sing ? singBox : xray)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(sing ? singBox : xray)!
                };
                foreach (string argument in new[] { "run", "-c", configPath }) start.ArgumentList.Add(argument);
                using var job = new ProcessJob();
                using var process = Process.Start(start) ?? throw new IOException("Fixture core did not start.");
                job.Attach(process);
                var stdout = process.StandardOutput.ReadToEndAsync(token);
                var stderr = process.StandardError.ReadToEndAsync(token);
                try
                {
                    using var browser = new HttpClient(new HttpClientHandler { Proxy = config.LocalProxy.Proxy(port), UseProxy = true })
                        { Timeout = TimeSpan.FromSeconds(2) };
                    browser.DefaultRequestHeaders.Add("Proxy-Authorization", config.LocalProxy.Authorization);
                    string[] probes = new[] { lines[0][2..], lines[lines.Length / 2][2..], lines[^1][2..] };
                    for (int attempt = 0; ; attempt++)
                    {
                        if (process.HasExited)
                            throw new IOException($"Fixture core rejected large rule set: {await stderr}");
                        try
                        {
                            Require(await browser.GetStringAsync("http://probe." + probes[0] + "/", token) == "large-rule-match", "First suffix routes through fixture");
                            break;
                        }
                        catch (HttpRequestException) when (attempt < 50) { await Task.Delay(150, token); }
                    }
                    foreach (string suffix in probes.Skip(1))
                        Require(await browser.GetStringAsync("http://probe." + suffix + "/", token) == "large-rule-match", "Middle and final suffixes route through fixture");
                    bool blocked;
                    try
                    {
                        using var rejected = await browser.GetAsync("http://not-in-large-rule-set.invalid/", token);
                        blocked = !rejected.IsSuccessStatusCode;
                    }
                    catch (HttpRequestException) { blocked = true; }
                    Require(blocked && !process.HasExited, "Unmatched hostname remains rejected by the running core");
                    Console.WriteLine($"PASS {(sing ? "sing-box" : "Xray")} starts with {lines.Length} rules and routes first/middle/last entries; unmatched traffic stays rejected");
                }
                finally
                {
                    job.Dispose();
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(token);
                    _ = await stdout;
                    _ = await stderr;
                }
            }
        }
        finally
        {
            // This unique scratch directory contains only this fixture's generated files.
            foreach (string file in Directory.EnumerateFiles(scratch)) File.Delete(file);
            Directory.Delete(scratch);
        }
    }

    private static void VerifyCompounds()
    {
        var compound = new Dictionary<string, object> { ["domain"] = new[] { "inside.test" }, ["network"] = "tcp" };
        var result = UnifiedRuleSets.MergeAlternatives([
            new() { ["domain"] = new[] { "first.test" } }, compound,
            new() { ["ip"] = new[] { "192.0.2.0/24" } }, new() { ["domain"] = new[] { "last.test" } }]);
        Require(result.Length == 3 && result.Contains(compound) && ((string[])result[0]["domain"]).SequenceEqual(["first.test", "last.test"]),
            "OR compaction leaves compound AND conditions and different fields separate");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class RuleFeed(byte[] bytes) : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes), RequestMessage = request });
        }
    }
}
