using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using SistecHub.Modulos.AcessoRemoto;
using Xunit;

namespace SistecHub.Tests;

[Collection("InputBlockerSequential")]
public sealed class LatencyEndToEndTests
{
    [Fact]
    public void Protocol_LatencyPingPongMessage_SerializesTimestamp()
    {
        var msg = new AcessoRemotoMessage
        {
            Type = AcessoRemotoProtocol.TypeLatencyPing,
            Timestamp = 123456789L,
        };

        var json = JsonSerializer.Serialize(msg);
        var roundTrip = JsonSerializer.Deserialize<AcessoRemotoMessage>(json);

        Assert.NotNull(roundTrip);
        Assert.Equal(AcessoRemotoProtocol.TypeLatencyPing, roundTrip!.Type);
        Assert.Equal(123456789L, roundTrip.Timestamp);
    }

    [Fact]
    public async Task ViewerWindow_DisplaysLatency_WhenHostEchoesBinaryOpPong()
    {
        var latencyText = await RunViewerLatencyScenarioAsync(echoBinaryOpPong: true, echoJsonLatencyPong: false);
        Assert.NotEqual("-- ms", latencyText);
        Assert.EndsWith(" ms", latencyText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ViewerWindow_DisplaysLatency_ViaJsonFallback_WhenBinaryOpPingIsDropped()
    {
        var latencyText = await RunViewerLatencyScenarioAsync(echoBinaryOpPong: false, echoJsonLatencyPong: true);
        Assert.NotEqual("-- ms", latencyText);
        Assert.EndsWith(" ms", latencyText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ViewerWindow_KeepsDashMs_WhenHostDoesNotRespondToPing()
    {
        var latencyText = await RunViewerLatencyScenarioAsync(echoBinaryOpPong: false, echoJsonLatencyPong: false, timeoutSeconds: 2);
        Assert.StartsWith("TIMEOUT(status=Conectado", latencyText, StringComparison.Ordinal);
        Assert.Contains("latency=-- ms", latencyText, StringComparison.Ordinal);
    }

    private static async Task<string> RunViewerLatencyScenarioAsync(bool echoBinaryOpPong, bool echoJsonLatencyPong, int timeoutSeconds = 6)
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        string? serverError = null;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var tcpClient = await tcpListener.AcceptTcpClientAsync(serverCts.Token);
                using var netStream = tcpClient.GetStream();
                using var ws = await AcceptRawWebSocketAsync(netStream, serverCts.Token);

                var buf = new byte[64 * 1024];
                var recv = await ws.ReceiveAsync(buf, serverCts.Token);
                Assert.Equal(WebSocketMessageType.Text, recv.MessageType);

                var connectedJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    type = "viewer_connected",
                    status = "ok",
                    unattended = true,
                    session_token = "test-token"
                }));
                await ws.SendAsync(connectedJson, WebSocketMessageType.Text, true, serverCts.Token);

                var monitorsJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    type = "monitors_list",
                    monitor_index = 0,
                    supports_tiles = true,
                    supports_binary_files = true,
                    monitors = new[] { new { index = 0, name = "Monitor 1", x = 0, y = 0, width = 1920, height = 1080, primary = true } }
                }));
                await ws.SendAsync(monitorsJson, WebSocketMessageType.Text, true, serverCts.Token);

                while (!serverCts.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    WebSocketReceiveResult r;
                    try
                    {
                        r = await ws.ReceiveAsync(buf, serverCts.Token);
                    }
                    catch
                    {
                        break;
                    }

                    if (r.MessageType == WebSocketMessageType.Close)
                        break;

                    if (r.MessageType == WebSocketMessageType.Binary && r.Count >= 9 && buf[0] == AcessoRemotoProtocol.OpPing)
                    {
                        if (echoBinaryOpPong)
                        {
                            var pong = new byte[9];
                            pong[0] = AcessoRemotoProtocol.OpPong;
                            Buffer.BlockCopy(buf, 1, pong, 1, 8);
                            await ws.SendAsync(pong, WebSocketMessageType.Binary, true, serverCts.Token);
                        }
                    }
                    else if (r.MessageType == WebSocketMessageType.Text && r.Count > 0)
                    {
                        var text = Encoding.UTF8.GetString(buf, 0, r.Count);
                        using var doc = JsonDocument.Parse(text);
                        if (doc.RootElement.TryGetProperty("type", out var tProp)
                            && string.Equals(tProp.GetString(), AcessoRemotoProtocol.TypeLatencyPing, StringComparison.Ordinal)
                            && echoJsonLatencyPong)
                        {
                            long ts = doc.RootElement.TryGetProperty("ts", out var tsProp) ? tsProp.GetInt64() : 0;
                            var pongBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                            {
                                type = AcessoRemotoProtocol.TypeLatencyPong,
                                ts
                            }));
                            await ws.SendAsync(pongBytes, WebSocketMessageType.Text, true, serverCts.Token);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                serverError = ex.ToString();
            }
        }, serverCts.Token);

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatcher = WpfTestThread.EnsureDispatcher();
        AcessoRemotoViewerWindow? window = null;

        await dispatcher.InvokeAsync(() =>
        {
            try
            {
                window = new AcessoRemotoViewerWindow(wsUrl, "123456789", "secret")
                {
                    ShowActivated = false,
                    WindowState = WindowState.Normal,
                    Left = -32000,
                    Top = -32000,
                    ShowInTaskbar = false,
                    Width = 400,
                    Height = 300,
                };

                var pollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) =>
                {
                    var txt = window.LblLatencyText?.Text ?? "-- ms";
                    if (!string.Equals(txt, "-- ms", StringComparison.Ordinal)
                        && txt.EndsWith(" ms", StringComparison.Ordinal))
                    {
                        tcs.TrySetResult(txt);
                        window.Close();
                    }
                }, dispatcher);

                var timeoutTimer = new DispatcherTimer(TimeSpan.FromSeconds(timeoutSeconds), DispatcherPriority.Background, (_, _) =>
                {
                    tcs.TrySetResult($"TIMEOUT(status={window.LblStatusText?.Text}, latency={window.LblLatencyText?.Text}, serverErr={serverError})");
                    window.Close();
                }, dispatcher);

                window.Closed += (_, _) =>
                {
                    pollTimer.Stop();
                    timeoutTimer.Stop();
                };

                pollTimer.Start();
                timeoutTimer.Start();
                window.Show();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        try
        {
            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            serverCts.Cancel();
            tcpListener.Stop();
            await Task.WhenAny(serverTask, Task.Delay(1000));
            if (window != null)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    try { window.Close(); } catch { }
                });
            }
        }
    }

    private static async Task<WebSocket> AcceptRawWebSocketAsync(Stream stream, CancellationToken ct)
    {
        var headerBytes = new List<byte>(1024);
        var single = new byte[1];
        while (true)
        {
            int n = await stream.ReadAsync(single, ct);
            if (n <= 0)
                throw new EndOfStreamException("EOF during WebSocket handshake.");
            headerBytes.Add(single[0]);
            int c = headerBytes.Count;
            if (c >= 4
                && headerBytes[c - 4] == '\r' && headerBytes[c - 3] == '\n'
                && headerBytes[c - 2] == '\r' && headerBytes[c - 1] == '\n')
            {
                break;
            }
        }

        var headersText = Encoding.ASCII.GetString(headerBytes.ToArray());
        string? secKey = null;
        foreach (var line in headersText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            {
                secKey = line.Substring("Sec-WebSocket-Key:".Length).Trim();
                break;
            }
        }

        if (string.IsNullOrEmpty(secKey))
            throw new InvalidOperationException("Missing Sec-WebSocket-Key.");

        var acceptBytes = SHA1.HashData(Encoding.ASCII.GetBytes(secKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
        var acceptKey = Convert.ToBase64String(acceptBytes);

        var response =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Connection: Upgrade\r\n" +
            "Upgrade: websocket\r\n" +
            $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";
        var respBytes = Encoding.ASCII.GetBytes(response);
        await stream.WriteAsync(respBytes, ct);
        await stream.FlushAsync(ct);

        return WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(10));
    }

    private static int GetFreeTcpPort()
    {
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }
}
