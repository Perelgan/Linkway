using System.IO;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using VPNDesktop;

internal static class TunControlChecks
{
    public static async Task RunAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        var requestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = new CancellationTokenSource();
        var server = Serve(TimeSpan.FromSeconds(13));
        await Mihomo.SendTunControlAsync(endpoint, new AuthenticationHeaderValue("Bearer", "fixture-secret"),
            new { enable = true }, limit.Token);
        await server;
        Console.WriteLine("PASS TUN configuration waits for a 13-second Wintun startup beyond the ordinary 12-second API timeout");

        requestSeen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server = Serve(TimeSpan.FromSeconds(1));
        var pending = Mihomo.SendTunControlAsync(endpoint, new AuthenticationHeaderValue("Bearer", "fixture-secret"),
            new { enable = true }, cancelled.Token);
        await requestSeen.Task.WaitAsync(limit.Token);
        cancelled.Cancel();
        try
        {
            await pending;
            throw new InvalidOperationException("TUN setup ignored caller cancellation.");
        }
        catch (OperationCanceledException) when (cancelled.IsCancellationRequested) { }
        await server;
        Console.WriteLine("PASS Long TUN startup timeout preserves authentication and caller cancellation");

        async Task Serve(TimeSpan delay)
        {
            using var socket = await listener.AcceptTcpClientAsync(limit.Token);
            using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            string? first = await reader.ReadLineAsync(limit.Token);
            bool authorized = false;
            bool chunked = false;
            int contentLength = 0;
            for (string? line = await reader.ReadLineAsync(limit.Token); !string.IsNullOrEmpty(line);
                 line = await reader.ReadLineAsync(limit.Token))
            {
                if (line.Equals("Authorization: Bearer fixture-secret", StringComparison.OrdinalIgnoreCase)) authorized = true;
                if (line.Equals("Transfer-Encoding: chunked", StringComparison.OrdinalIgnoreCase)) chunked = true;
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    contentLength = int.Parse(line.AsSpan("Content-Length:".Length));
            }
            var body = new StringBuilder();
            if (chunked)
            {
                while (true)
                {
                    int size = int.Parse((await reader.ReadLineAsync(limit.Token))!, System.Globalization.NumberStyles.HexNumber);
                    if (size == 0) { _ = await reader.ReadLineAsync(limit.Token); break; }
                    char[] part = new char[size];
                    await reader.ReadBlockAsync(part, limit.Token);
                    body.Append(part);
                    _ = await reader.ReadLineAsync(limit.Token);
                }
            }
            else
            {
                char[] part = new char[contentLength];
                await reader.ReadBlockAsync(part, limit.Token);
                body.Append(part);
            }
            using var json = JsonDocument.Parse(body.ToString());
            if (first != "PATCH /configs HTTP/1.1" || !authorized || !json.RootElement.GetProperty("tun").GetProperty("enable").GetBoolean())
                throw new InvalidOperationException("TUN control request lost its method, authentication or configuration.");
            requestSeen.TrySetResult();
            await Task.Delay(delay, limit.Token);
            try { await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"), limit.Token); }
            catch (IOException) when (cancelled.IsCancellationRequested) { }
        }
    }
}
