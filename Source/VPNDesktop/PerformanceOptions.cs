using System.IO;
using System.Text.Json;

namespace VPNDesktop;

internal enum TunStack { Mixed, System, Gvisor }
internal enum MultiplexMode { Subscription, Disabled, Enabled }
internal enum MultiplexProtocol { H2mux, Smux, Yamux }

internal sealed record PerformanceOptions(TunStack Stack = TunStack.Mixed, int Mtu = 0,
    MultiplexMode Multiplex = MultiplexMode.Subscription, MultiplexProtocol Protocol = MultiplexProtocol.H2mux,
    int Streams = 8)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Stack) || !Enum.IsDefined(Multiplex) || !Enum.IsDefined(Protocol))
            throw new IOException("Неизвестный режим TUN или мультиплексирования.");
        if (Mtu != 0 && Mtu is < 1280 or > 9000)
            throw new IOException("MTU должен быть от 1280 до 9000. Оставьте поле пустым для значения по умолчанию.");
        if (Streams is < 1 or > 128)
            throw new IOException("Число потоков должно быть от 1 до 128.");
    }

    public string StackName => Stack.ToString().ToLowerInvariant();
    public string ProtocolName => Protocol.ToString().ToLowerInvariant();

    // Provider expressions run after Mihomo decodes YAML/Base64/URI subscriptions.
    // They preserve credentials, names and all unrelated transport options.
    public Dictionary<string, object>? MihomoOverride()
    {
        Validate();
        if (Multiplex == MultiplexMode.Subscription) return null;
        const string xhttp = ".type == \"vless\" and .network == \"xhttp\"";
        const string supported = "(.type == \"vless\" or .type == \"vmess\" or .type == \"trojan\" or .type == \"ss\") and (.flow == null or .flow == \"\") and (.network == null or .network == \"tcp\" or .network == \"ws\" or .network == \"grpc\" or .network == \"h2\")";
        string[] expressions = Multiplex == MultiplexMode.Disabled
            ? [".smux = {\"enabled\":false}", $"(select({xhttp}) | .xhttp-opts.reuse-settings) = null"]
            : [$"(select({supported}) | .smux) = {{\"enabled\":true,\"protocol\":\"{ProtocolName}\",\"max-streams\":{Streams}}}",
               $"(select({xhttp}) | .smux) = {{\"enabled\":false}}",
               "(select(.flow != null and .flow != \"\") | .smux) = {\"enabled\":false}",
               $"(select({xhttp}) | .xhttp-opts.reuse-settings) = {{\"max-concurrency\":\"{Streams}\"}}"];
        return new() { ["override-expr"] = expressions };
    }

    public void ApplySingBox(Dictionary<string, object> proxy)
    {
        Validate();
        if (Multiplex == MultiplexMode.Subscription) return;
        proxy.Remove("multiplex");
        string type = proxy["type"].ToString()!;
        if (Multiplex == MultiplexMode.Enabled && type is "vless" or "vmess" or "trojan" or "shadowsocks" &&
            (!proxy.TryGetValue("flow", out var flow) || string.IsNullOrEmpty(flow.ToString())))
            proxy["multiplex"] = new { enabled = true, protocol = ProtocolName, max_streams = Streams };
    }

    public void ApplyXray(Dictionary<string, object> outbound, Dictionary<string, object> stream, JsonElement source)
    {
        Validate();
        if (Multiplex == MultiplexMode.Subscription)
        {
            if (source.TryGetProperty("multiplex", out var mux) && mux.TryGetProperty("enabled", out var enabled) && enabled.GetBoolean())
                throw new IOException("Подписка использует sing-mux, несовместимый с Mux.Cool Xray. Выберите Mihomo/sing-box или задайте мультиплексирование в настройках Linkway.");
            return;
        }
        if (stream.TryGetValue("xhttpSettings", out var settings))
        {
            var xhttp = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(settings))!;
            xhttp["xmux"] = JsonSerializer.SerializeToElement(Multiplex == MultiplexMode.Enabled
                ? (object)new { maxConcurrency = Streams }
                : new { maxConcurrency = 1, cMaxReuseTimes = 1 });
            stream["xhttpSettings"] = xhttp;
            // XHTTP already multiplexes at the transport layer; never add Mux.Cool.
            outbound["mux"] = new { enabled = false };
            return;
        }
        string type = source.GetProperty("type").GetString()!;
        bool vision = source.TryGetProperty("flow", out var flow) && !string.IsNullOrEmpty(flow.GetString());
        if (type is "vless" or "vmess")
            outbound["mux"] = new { enabled = Multiplex == MultiplexMode.Enabled && !vision, concurrency = Streams,
                xudpConcurrency = -1, xudpProxyUDP443 = "skip" };
    }
}
