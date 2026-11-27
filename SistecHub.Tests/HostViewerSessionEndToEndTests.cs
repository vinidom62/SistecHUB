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
public sealed class HostViewerSessionEndToEndTests
{
    [Fact]
    public async Task HostAndViewer_EndToEnd_MeasuresBinaryLatency_AndTogglesBlockInputViaSystemHelperPipe()
    {
        var result = await RunHostViewerSessionAsync(dropBinaryOpPing: false, testBlockInputToggle: true);
        Assert.Null(result.Error);
        Assert.NotEqual("-- ms", result.LatencyText);
        Assert.EndsWith(" ms", result.LatencyText, StringComparison.Ordinal);
        Assert.True(result.BlockObservedOnHost);
        Assert.True(result.BlockObservedOnViewer);
        Assert.True(result.UnblockObservedOnHost);
    }

    [Fact]
    public async Task HostAndViewer_EndToEnd_MeasuresJsonLatencyFallback_WhenRelayDropsOpPing()
    {
        var result = await RunHostViewerSessionAsync(dropBinaryOpPing: true, testBlockInputToggle: false);
        Assert.Null(result.Error);
        Assert.NotEqual("-- ms", result.LatencyText);
        Assert.EndsWith(" ms", result.LatencyText, StringComparison.Ordinal);
    }

    private sealed record SessionRunResult(
        string LatencyText,
        bool BlockObservedOnHost,
        bool BlockObservedOnViewer,
        bool UnblockObservedOnHost,
        string? Error);

    private static async Task<SessionRunResult> RunHostViewerSessionAsync(bool dropBinaryOpPing, bool testBlockInputToggle)
    {
        var originalPipe = AcessoRemotoSystemHelper.ActivePipeName;
        var testPipeName = $"SistecHub.Test.E2E.{Guid.NewGuid():N}";
        AcessoRemotoSystemHelper.ActivePipeName = testPipeName;
        AcessoRemotoSystemHelper.ResetBlockInputClientLocked();

        using var helperCts = new CancellationTokenSource();
        var helperTask = Task.Run(() => AcessoRemotoSystemHelper.ServerLoop(helperCts.Token));

        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Task? hostAgentTask = null;
        Task? relayTask = null;
        AcessoRemotoViewerWindow? window = null;
        var dispatcher = WpfTestThread.EnsureDispatcher();

        try
        {
            await Task.Delay(150, cts.Token);

            // 1. Accept host WebSocket on relay and start real AcessoRemotoAgentService session
            var acceptHostRelayTask = Task.Run(async () =>
            {
                var tcp = await tcpListener.AcceptTcpClientAsync(cts.Token);
                return await AcceptRawWebSocketAsync(tcp.GetStream(), cts.Token);
            }, cts.Token);
            var hostClientWs = new ClientWebSocket();
            await hostClientWs.ConnectAsync(new Uri(wsUrl), cts.Token);
            var hostRelayWs = await acceptHostRelayTask;

            hostAgentTask = Task.Run(() =>
                AcessoRemotoAgentService.RunAgentSessionForTestAsync(hostClientWs, "123456789", "secret", cts.Token));

            // 2. Prepare relay task to accept viewer and bridge frames between hostRelayWs and viewerRelayWs
            var relayReadyError = (string?)null;
            relayTask = Task.Run(async () =>
            {
                try
                {
                    using var viewerTcp = await tcpListener.AcceptTcpClientAsync(cts.Token);
                    using var viewerRelayWs = await AcceptRawWebSocketAsync(viewerTcp.GetStream(), cts.Token);

                    // Read viewer's connect_viewer handshake
                    var buf = new byte[64 * 1024];
                    var first = await ReceiveFullMessageAsync(viewerRelayWs, buf, cts.Token);
                    Assert.Equal(WebSocketMessageType.Text, first.Type);

                    var connectedJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        type = "viewer_connected",
                        status = "ok",
                        unattended = true,
                        session_token = "e2e-token"
                    }));
                    await viewerRelayWs.SendAsync(connectedJson, WebSocketMessageType.Text, true, cts.Token);

                    var sessionStartedJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        type = AcessoRemotoProtocol.TypeSessionStarted,
                        unattended = true,
                        technician_name = "Tester",
                        session_token = "e2e-token"
                    }));
                    await hostRelayWs.SendAsync(sessionStartedJson, WebSocketMessageType.Text, true, cts.Token);

                    var viewerToHost = RelayPumpAsync(viewerRelayWs, hostRelayWs, dropBinaryOpPing, cts.Token);
                    var hostToViewer = RelayPumpAsync(hostRelayWs, viewerRelayWs, dropBinaryOpPing: false, cts.Token);
                    await Task.WhenAny(viewerToHost, hostToViewer);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    relayReadyError = ex.ToString();
                }
            }, cts.Token);

            // 3. Launch real AcessoRemotoViewerWindow and verify latency & block_input end-to-end
            var tcs = new TaskCompletionSource<SessionRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            await dispatcher.InvokeAsync(() =>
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

                string observedLatency = "-- ms";
                bool blockSent = false;
                bool blockObservedOnHost = false;
                bool blockObservedOnViewer = false;
                bool unblockSent = false;
                bool unblockObservedOnHost = false;

                var pollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(50), DispatcherPriority.Background, (_, _) =>
                {
                    var txt = window.LblLatencyText?.Text ?? "-- ms";
                    if (!string.Equals(txt, "-- ms", StringComparison.Ordinal) && txt.EndsWith(" ms", StringComparison.Ordinal))
                    {
                        observedLatency = txt;
                    }

                    if (observedLatency == "-- ms")
                        return;

                    if (!testBlockInputToggle)
                    {
                        tcs.TrySetResult(new SessionRunResult(observedLatency, false, false, false, relayReadyError));
                        window.Close();
                        return;
                    }

                    if (!blockSent && window.BtnBlockInput.IsEnabled)
                    {
                        blockSent = true;
                        window.BtnBlockInput.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        return;
                    }

                    if (blockSent && !unblockSent)
                    {
                        if (AcessoRemotoPhysicalInputBlocker.IsBlockingActive)
                            blockObservedOnHost = true;

                        var tip = window.BtnBlockInput.ToolTip as string ?? "";
                        if (tip.Contains("atualmente bloqueada", StringComparison.OrdinalIgnoreCase))
                            blockObservedOnViewer = true;

                        if (blockObservedOnHost && blockObservedOnViewer)
                        {
                            unblockSent = true;
                            window.BtnBlockInput.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        }
                        return;
                    }

                    if (unblockSent)
                    {
                        var tip = window.BtnBlockInput.ToolTip as string ?? "";
                        if (!AcessoRemotoPhysicalInputBlocker.IsBlockingActive
                            && tip.Contains("Bloquear teclado", StringComparison.OrdinalIgnoreCase))
                        {
                            unblockObservedOnHost = true;
                            tcs.TrySetResult(new SessionRunResult(observedLatency, blockObservedOnHost, blockObservedOnViewer, unblockObservedOnHost, relayReadyError));
                            window.Close();
                        }
                    }
                }, dispatcher);

                var timeoutTimer = new DispatcherTimer(TimeSpan.FromSeconds(12), DispatcherPriority.Background, (_, _) =>
                {
                    tcs.TrySetResult(new SessionRunResult(
                        observedLatency,
                        blockObservedOnHost,
                        blockObservedOnViewer,
                        unblockObservedOnHost,
                        $"TIMEOUT(status={window.LblStatusText?.Text}, latency={window.LblLatencyText?.Text}, tip={window.BtnBlockInput.ToolTip}, relayErr={relayReadyError})"));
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
            });

            return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(15), cts.Token);
        }
        finally
        {
            cts.Cancel();
            helperCts.Cancel();
            tcpListener.Stop();

            if (window != null)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    try { window.Close(); } catch { }
                });
            }

            if (hostAgentTask != null)
                await Task.WhenAny(hostAgentTask, Task.Delay(1500));
            if (relayTask != null)
                await Task.WhenAny(relayTask, Task.Delay(1000));
            await Task.WhenAny(helperTask, Task.Delay(1500));

            AcessoRemotoPhysicalInputBlocker.SetBlocked(false);
            AcessoRemotoSystemHelper.ResetBlockInputClientLocked();
            AcessoRemotoSystemHelper.ActivePipeName = originalPipe;
        }
    }

    private static async Task RelayPumpAsync(WebSocket src, WebSocket dst, bool dropBinaryOpPing, CancellationToken ct)
    {
        var buf = new byte[512 * 1024];
        while (!ct.IsCancellationRequested && src.State == WebSocketState.Open && dst.State == WebSocketState.Open)
        {
            var (msgType, payload) = await ReceiveFullMessageAsync(src, buf, ct);
            if (msgType == WebSocketMessageType.Close)
                break;

            if (dropBinaryOpPing
                && msgType == WebSocketMessageType.Binary
                && payload.Length > 0
                && payload[0] == AcessoRemotoProtocol.OpPing)
            {
                continue;
            }

            await dst.SendAsync(payload, msgType, endOfMessage: true, ct);
        }
    }

    private static async Task<(WebSocketMessageType Type, byte[] Payload)> ReceiveFullMessageAsync(
        WebSocket ws,
        byte[] buf,
        CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, ct);
            if (r.MessageType == WebSocketMessageType.Close)
                return (WebSocketMessageType.Close, Array.Empty<byte>());
            if (r.Count > 0)
                ms.Write(buf, 0, r.Count);
            if (r.EndOfMessage)
                return (r.MessageType, ms.ToArray());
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
}
