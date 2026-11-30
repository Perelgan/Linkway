using System.IO;
using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;


namespace VPNDesktop;

internal static class UnifiedRuleSets
{
    private const int MaxBytes = 16 * 1024 * 1024;
    private const int MaxRules = 1_000_000;
    private static readonly HttpClient Http = new(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(15) };

    public static Task<IReadOnlyDictionary<string, string[]>> LoadAsync(UnifiedRoutingPlan plan, CancellationToken token) =>
        LoadAsync(plan, token, Http, Path.Combine(ProfileStore.DirectoryPath, "converted-rules"));

    internal static async Task<IReadOnlyDictionary<string, string[]>> LoadAsync(UnifiedRoutingPlan plan, CancellationToken token,
        HttpClient http, string cacheDirectory)
    {
        var output = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (tag, provider) in plan.RuleSets)
        {
            string displayName = plan.Mihomo.ExpectedRuleProviders.GetValueOrDefault(tag) ?? tag;
            if (provider.TryGetProperty("payload", out var payload))
            {
                output.Add(tag, payload.EnumerateArray().Select(value => value.GetString()!).ToArray());
                continue;
            }
            string format = provider.TryGetProperty("format", out var formatValue) ? formatValue.GetString()! : "yaml";
            if (format is not ("yaml" or "text" or "mrs"))
                throw new IOException($"Набор «{displayName}» использует {format}. Для конвертации выберите YAML или text в подписке.");
            string path = provider.GetProperty("path").GetString()!.Replace("./", "");
            if (!plan.Mihomo.RemoteRuleFiles.TryGetValue(path, out var address))
                throw new IOException("Адрес набора правил отсутствует.");
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address.AbsoluteUri + "\n" + format + "\n" + provider.GetProperty("behavior").GetString())));
            Directory.CreateDirectory(cacheDirectory);
            string cache = Path.Combine(cacheDirectory, hash + ".txt");
            string? text = null;
            if (File.Exists(cache) && new FileInfo(cache).Length <= MaxBytes &&
                File.GetLastWriteTimeUtc(cache) > DateTime.UtcNow.AddHours(-1))
                text = await File.ReadAllTextAsync(cache, token);
            if (text is null)
            {
                try
                {
                    using var response = await http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token);
                    response.EnsureSuccessStatusCode();
                    if (response.RequestMessage?.RequestUri is not { Scheme: "https" } || response.Content.Headers.ContentLength > MaxBytes)
                        throw new IOException("Некорректный ответ источника правил.");
                    using var buffer = new MemoryStream();
                    await using var source = await response.Content.ReadAsStreamAsync(token);
                    byte[] bytes = new byte[65536];
                    int count;
                    while ((count = await source.ReadAsync(bytes, token)) > 0)
                    {
                        if (buffer.Length + count > MaxBytes)
                            throw new IOException("Набор правил слишком большой.");
                        buffer.Write(bytes, 0, count);
                    }
                    text = format == "mrs" ? await DecodeMrsAsync(buffer.ToArray(),
                        provider.GetProperty("behavior").GetString()!, cacheDirectory, token) :
                        Encoding.UTF8.GetString(buffer.ToArray()).TrimStart('\uFEFF');
                    _ = Read(text, format);
                    string temporary = cache + "." + Guid.NewGuid().ToString("N");
                    try
                    {
                        await File.WriteAllTextAsync(temporary, text, token);
                        File.Move(temporary, cache, overwrite: true);
                    }
                    finally { File.Delete(temporary); }
                }
                catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException && !token.IsCancellationRequested)
                {
                    if (!File.Exists(cache) || new FileInfo(cache).Length > MaxBytes)
                        throw new IOException($"Не удалось подготовить набор правил «{displayName}»: " + (error switch
                        {
                            HttpRequestException { StatusCode: { } status } => $"источник вернул HTTP {(int)status}.",
                            HttpRequestException => "источник недоступен.",
                            OperationCanceledException => "истекло время ожидания.",
                            _ => error.Message
                        }), error);
                    text = await File.ReadAllTextAsync(cache, token);
                }
            }
            output.Add(tag, Read(text, format));
        }
        return output;
    }

    private static async Task<string> DecodeMrsAsync(byte[] bytes, string behavior, string directory, CancellationToken token)
    {
        if (behavior is not ("domain" or "ipcidr"))
            throw new IOException("MRS поддерживает домены и IP-подсети.");
        string input = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".mrs");
        string output = input + ".txt";
        try
        {
            await File.WriteAllBytesAsync(input, bytes, token);
            var start = new ProcessStartInfo(MihomoVersions.Active.Executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string argument in new[] { "convert-ruleset", behavior, "mrs", input, output })
                start.ArgumentList.Add(argument);
            using var job = new ProcessJob();
            using var process = Process.Start(start) ?? throw new IOException("Не удалось преобразовать MRS.");
            job.Attach(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch { job.Dispose(); throw; }
            if (process.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length > MaxBytes)
                throw new IOException("Mihomo не смог преобразовать MRS в общий список правил.");
            return await File.ReadAllTextAsync(output, token);
        }
        finally
        {
            File.Delete(input);
            File.Delete(output);
        }
    }

    public static object[] Compile(UnifiedRoutingPlan plan, IReadOnlyDictionary<string, string[]>? loaded)
    {
        var conditions = new List<RoutingCondition>();
        var result = plan.RuleSets.Select(pair =>
        {
            string[] lines = loaded?.GetValueOrDefault(pair.Key) ??
                (pair.Value.TryGetProperty("payload", out var payload)
                    ? payload.EnumerateArray().Select(value => value.GetString()!).ToArray() : []);
            string behavior = pair.Value.GetProperty("behavior").GetString()!;
            var parsed = lines.Select(line => ParseProviderRule(line, behavior)).ToArray();
            conditions.AddRange(parsed.SelectMany(Flatten).Where(condition => condition.Kind is "GEOIP" or "GEOSITE"));
            var rules = MergeAlternatives(parsed.Select(SingBoxRouting.Condition));
            if (loaded is not null && rules.Length == 0)
                throw new IOException($"Набор «{pair.Key}» не содержит правил.");
            return (object)new { type = "inline", tag = pair.Key, rules };
        }).ToList();
        foreach (var condition in plan.Rules.Select(rule => rule.Condition).Concat(conditions).SelectMany(Flatten)
            .Where(condition => condition.Kind is "GEOIP" or "GEOSITE" &&
                !(condition.Kind == "GEOIP" && condition.Value.Equals("private", StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(condition => (condition.Kind, condition.Value.ToLowerInvariant())))
        {
            string value = condition.Value.ToLowerInvariant();
            if (value.Length == 0 || value.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '@')))
                throw new IOException("Некорректное имя категории GeoData.");
            string kind = condition.Kind.ToLowerInvariant();
            result.Add(new { type = "remote", tag = "Linkway-" + condition.Kind + "-" + value,
                format = "binary",
                url = $"https://raw.githubusercontent.com/MetaCubeX/meta-rules-dat/sing/geo/{kind}/{value}.srs",
                download_detour = RoutingConfig.Main });
        }
        return result.ToArray();
    }

    private static IEnumerable<RoutingCondition> Flatten(RoutingCondition condition) =>
        condition.Children.Length == 0 ? [condition] : condition.Children.SelectMany(Flatten);

    internal static RoutingCondition ParseProviderRule(string text, string behavior)
    {
        text = text.Trim();
        return behavior switch
        {
            "domain" when text.StartsWith("+.", StringComparison.Ordinal) =>
                new("DOMAIN-SUFFIX", text[2..], []),
            "domain" when text.StartsWith("*.", StringComparison.Ordinal) =>
                new("DOMAIN-REGEX", "^.+\\." + System.Text.RegularExpressions.Regex.Escape(text[2..]) + "$", []),
            "domain" => new("DOMAIN", text, []),
            "ipcidr" => new("IP-CIDR", text, []),
            "classical" => RoutingCondition.Parse(SubscriptionRouting.ParseRule((text.EndsWith(",no-resolve", StringComparison.Ordinal) ? text[..^11] : text) + ",DIRECT").Match),
            _ => throw new IOException("Неизвестный формат набора правил.")
        };
    }

    private static string[] Read(string text, string format)
    {
        var lines = format == "yaml" ? SubscriptionRouting.ReadRulePayload(text) :
            text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.StartsWith('#')).ToArray();
        if (lines.Length is 0 or > MaxRules)
            throw new IOException("Пустой или слишком большой набор правил.");
        return lines;
    }

    // A provider is an OR of all its entries. Merge only single-field array matches;
    // multi-field/compound conditions remain separate so AND/NOT semantics do not change.
    internal static Dictionary<string, object>[] MergeAlternatives(IEnumerable<Dictionary<string, object>> alternatives)
    {
        var result = new List<Dictionary<string, object>>();
        var buckets = new Dictionary<string, (Dictionary<string, object> Rule, List<string> Values)>(StringComparer.Ordinal);
        foreach (var fields in alternatives)
        {
            if (fields.Count == 1 && fields.First() is var field && field.Value is string[] values)
            {
                if (!buckets.TryGetValue(field.Key, out var bucket))
                {
                    bucket = (new Dictionary<string, object>(), new List<string>());
                    buckets.Add(field.Key, bucket);
                    result.Add(bucket.Rule);
                }
                bucket.Values.AddRange(values);
            }
            else
                result.Add(fields);
        }
        foreach (var (key, bucket) in buckets)
            bucket.Rule[key] = bucket.Values.ToArray();
        return result.ToArray();
    }
}
