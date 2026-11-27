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
public sealed class ConnectionStatusOverlayTests
{
    [Fact]
    public async Task ViewerWindow_ShowsReconnectingOverlay_AndResumesSession_AfterTransientDrop()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var sawReconnectingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondAcceptTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            // Conexão 1: aceita sessão e fecha bruscamente para simular queda
            using (var conn1 = await AcceptViewerMainConnectionAsync(tcpListener, serverCts.Token))
            {
                await Task.Delay(250, serverCts.Token);
                conn1.Tcp.Client.Close();
            }

            // Aguarda o viewer entrar no estado de reconexão antes de aceitar a 2ª conexão
            await allowSecondAcceptTcs.Task.WaitAsync(serverCts.Token);
            await Task.Delay(120, serverCts.Token);

            // Conexão 2: restaura sessão
            using var conn2 = await AcceptViewerMainConnectionAsync(tcpListener, serverCts.Token);
            var buf = new byte[4096];
            while (!serverCts.IsCancellationRequested && conn2.Ws.State == WebSocketState.Open)
            {
                try
                {
                    var res = await conn2.Ws.ReceiveAsync(buf, serverCts.Token);
                    if (res.MessageType == WebSocketMessageType.Close)
                        break;
                }
                catch
                {
                    break;
                }
            }
        });

        var dispatcher = WpfTestThread.EnsureDispatcher();
        AcessoRemotoViewerWindow? window = null;
        var resumedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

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
                MaxReconnectAttempts = 5,
                ReconnectAttemptIntervalMs = 150,
            };

            bool sawReconnecting = false;
            var pollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(30), DispatcherPriority.Background, (_, _) =>
            {
                if (window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.Reconnecting
                    && window.ConnectionStatusOverlay.Visibility == Visibility.Visible)
                {
                    sawReconnecting = true;
                    sawReconnectingTcs.TrySetResult(true);
                    allowSecondAcceptTcs.TrySetResult(true);
                }
                else if (sawReconnecting
                    && window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.Hidden
                    && window.ConnectionStatusOverlay.Visibility == Visibility.Collapsed
                    && (window.LblStatusText.Text?.Contains("Conectado", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    resumedTcs.TrySetResult(true);
                }
            }, dispatcher);

            window.Closed += (_, _) => pollTimer.Stop();
            pollTimer.Start();
            window.Show();
        });

        try
        {
            Assert.True(await sawReconnectingTcs.Task.WaitAsync(TimeSpan.FromSeconds(8)));
            var completed = await Task.WhenAny(resumedTcs.Task, Task.Delay(TimeSpan.FromSeconds(8)));
            if (completed != resumedTcs.Task)
            {
                string diag = await dispatcher.InvokeAsync(() =>
                    $"state={window!.CurrentConnectionOverlayState}, vis={window.ConnectionStatusOverlay.Visibility}, status={window.LblStatusText.Text}, title={window.LblConnOverlayTitle.Text}, detail={window.LblConnOverlayDetail.Text}");
                Assert.Fail($"Timeout waiting for resume: {diag}");
            }
            Assert.True(await resumedTcs.Task);
        }
        finally
        {
            serverCts.Cancel();
            tcpListener.Stop();
            await Task.WhenAny(serverTask, Task.Delay(1000));
            if (window != null)
            {
                await dispatcher.InvokeAsync(() => { try { window.Close(); } catch { } });
            }
        }
    }

    [Fact]
    public async Task ViewerWindow_ShowsConnectionDroppedOverlay_WhenReconnectAttemptsExhausted()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            using var conn1 = await AcceptViewerMainConnectionAsync(tcpListener, serverCts.Token);
            await Task.Delay(250, serverCts.Token);
            conn1.Tcp.Client.Close();
            tcpListener.Stop();
        });

        var dispatcher = WpfTestThread.EnsureDispatcher();
        AcessoRemotoViewerWindow? window = null;
        var resultTcs = new TaskCompletionSource<(bool SawReconnecting, string Title, Visibility RetryVis, bool IsLoaded)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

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
                MaxReconnectAttempts = 2,
                ReconnectAttemptIntervalMs = 80,
            };

            bool sawReconnecting = false;
            var pollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(30), DispatcherPriority.Background, (_, _) =>
            {
                if (window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.Reconnecting)
                {
                    sawReconnecting = true;
                }
                else if (window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.ConnectionDropped
                    && window.ConnectionStatusOverlay.Visibility == Visibility.Visible)
                {
                    resultTcs.TrySetResult((
                        sawReconnecting,
                        window.LblConnOverlayTitle.Text,
                        window.BtnConnOverlayRetry.Visibility,
                        window.IsLoaded));
                }
            }, dispatcher);

            window.Closed += (_, _) => pollTimer.Stop();
            pollTimer.Start();
            window.Show();
        });

        try
        {
            var res = await resultTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(res.SawReconnecting);
            Assert.Equal("Queda na conexão remota", res.Title);
            Assert.Equal(Visibility.Visible, res.RetryVis);
            Assert.True(res.IsLoaded);
        }
        finally
        {
            serverCts.Cancel();
            try { tcpListener.Stop(); } catch { }
            await Task.WhenAny(serverTask, Task.Delay(1000));
            if (window != null)
            {
                await dispatcher.InvokeAsync(() => { try { window.Close(); } catch { } });
            }
        }
    }

    [Fact]
    public async Task ViewerWindow_ShowsEndedByUserOverlay_WhenHostSendsSessionEnded()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int acceptedConnections = 0;

        var serverTask = Task.Run(async () =>
        {
            using var conn1 = await AcceptViewerMainConnectionAsync(tcpListener, serverCts.Token, () => Interlocked.Increment(ref acceptedConnections));

            await Task.Delay(250, serverCts.Token);
            var endedJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeSessionEnded,
                message = "A sessão remota foi finalizada pelo cliente."
            }));
            await conn1.Ws.SendAsync(endedJson, WebSocketMessageType.Text, true, serverCts.Token);
            await conn1.Ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "User ended", serverCts.Token);
        });

        var dispatcher = WpfTestThread.EnsureDispatcher();
        AcessoRemotoViewerWindow? window = null;
        var resultTcs = new TaskCompletionSource<(string Title, string Detail, bool IsLoaded)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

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

            var pollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(30), DispatcherPriority.Background, (_, _) =>
            {
                if (window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.EndedByUser
                    && window.ConnectionStatusOverlay.Visibility == Visibility.Visible)
                {
                    resultTcs.TrySetResult((
                        window.LblConnOverlayTitle.Text,
                        window.LblConnOverlayDetail.Text,
                        window.IsLoaded));
                }
            }, dispatcher);

            window.Closed += (_, _) => pollTimer.Stop();
            pollTimer.Start();
            window.Show();
        });

        try
        {
            var res = await resultTcs.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await Task.Delay(200);
            Assert.Equal("Conexão finalizada pelo usuário", res.Title);
            Assert.Equal("A sessão remota foi finalizada pelo cliente.", res.Detail);
            Assert.True(res.IsLoaded);
            Assert.Equal(1, Volatile.Read(ref acceptedConnections));
        }
        finally
        {
            serverCts.Cancel();
            tcpListener.Stop();
            await Task.WhenAny(serverTask, Task.Delay(1000));
            if (window != null)
            {
                await dispatcher.InvokeAsync(() => { try { window.Close(); } catch { } });
            }
        }
    }

    [Fact]
    public async Task ViewerWindow_ShowsOnlyRemainingTimeWithoutAttemptsOrRemoteComputerText_WhileReconnecting()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var serverTask = Task.Run(async () =>
        {
            using (var conn1 = await AcceptViewerMainConnectionAsync(tcpListener, serverCts.Token))
            {
                await Task.Delay(200, serverCts.Token);
                conn1.Tcp.Client.Close();
            }

            while (!serverCts.IsCancellationRequested)
            {
                try
                {
                    var tcp = await tcpListener.AcceptTcpClientAsync(serverCts.Token);
                    try
                    {
                        using var ws = await AcceptRawWebSocketAsync(tcp.GetStream(), serverCts.Token);
                        var buf = new byte[4096];
                        await ws.ReceiveAsync(buf, serverCts.Token);
                        var errJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                        {
                            type = AcessoRemotoProtocol.TypeError,
                            message = "computador remoto com ID 123456789 está offline"
                        }));
                        await ws.SendAsync(errJson, WebSocketMessageType.Text, true, serverCts.Token);
                    }
                    finally
                    {
                        try { tcp.Dispose(); } catch { }
                    }
                }
                catch when (serverCts.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        });

        var dispatcher = WpfTestThread.EnsureDispatcher();
        AcessoRemotoViewerWindow? window = null;
        var detailsSeen = new List<string>();
        var droppedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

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
                MaxReconnectAttempts = 3,
                ReconnectWindowMs = 60000,
                ReconnectAttemptIntervalMs = 80,
            };

            var pollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (_, _) =>
            {
                if (window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.Reconnecting
                    && window.ConnectionStatusOverlay.Visibility == Visibility.Visible)
                {
                    detailsSeen.Add(window.LblConnOverlayDetail.Text);
                }
                else if (window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.ConnectionDropped
                    && window.ConnectionStatusOverlay.Visibility == Visibility.Visible)
                {
                    droppedTcs.TrySetResult(true);
                }
            }, dispatcher);

            window.Closed += (_, _) => pollTimer.Stop();
            pollTimer.Start();
            window.Show();
        });

        try
        {
            Assert.True(await droppedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.NotEmpty(detailsSeen);
            foreach (var detail in detailsSeen)
            {
                Assert.Contains("s restantes", detail);
                Assert.DoesNotContain("Tentativa", detail, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("computador remoto", detail, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            serverCts.Cancel();
            try { tcpListener.Stop(); } catch { }
            await Task.WhenAny(serverTask, Task.Delay(1000));
            if (window != null)
            {
                await dispatcher.InvokeAsync(() => { try { window.Close(); } catch { } });
            }
        }
    }

    [Fact]
    public async Task ViewerWindow_ReturnsToStandardWaitingCard_WithoutSentRequestOverlay_WhenHostReceivesReconnectRequest()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int mainConnCount = 0;
        var allowSecondAcceptTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowAcceptConsentTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            // Conexão 1: sessão supervisionada aceita pelo host e depois fecha
            using (var conn1 = await AcceptViewerSupervisedConnectionAsync(tcpListener, sendMonitorsList: true, serverCts.Token, () => Interlocked.Increment(ref mainConnCount)))
            {
                await Task.Delay(200, serverCts.Token);
                conn1.Tcp.Client.Close();
            }

            // Aguarda o viewer entrar no estado de reconexão antes de aceitar a 2ª conexão
            await allowSecondAcceptTcs.Task.WaitAsync(serverCts.Token);
            await Task.Delay(60, serverCts.Token);

            // Conexão 2: host volta online e fica aguardando aceitação (pending_consent), depois aceita
            using var conn2 = await AcceptViewerSupervisedConnectionAsync(tcpListener, sendMonitorsList: false, serverCts.Token, () => Interlocked.Increment(ref mainConnCount));
            await allowAcceptConsentTcs.Task.WaitAsync(serverCts.Token);
            var monitorsJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = "monitors_list",
                monitor_index = 0,
                supports_tiles = true,
                supports_binary_files = true,
                monitors = new[] { new { index = 0, name = "Monitor 1", x = 0, y = 0, width = 1920, height = 1080, primary = true } }
            }));
            await conn2.Ws.SendAsync(monitorsJson, WebSocketMessageType.Text, true, serverCts.Token);

            var recvBuf = new byte[4096];
            while (!serverCts.IsCancellationRequested && conn2.Ws.State == WebSocketState.Open)
            {
                try
                {
                    var res = await conn2.Ws.ReceiveAsync(recvBuf, serverCts.Token);
                    if (res.MessageType == WebSocketMessageType.Close)
                        break;
                }
                catch
                {
                    break;
                }
            }
        });

        var dispatcher = WpfTestThread.EnsureDispatcher();
        AcessoRemotoViewerWindow? window = null;
        var sawWaitingCardTcs = new TaskCompletionSource<(Visibility OverlayVis, string OverlayTitle)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var resumedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await dispatcher.InvokeAsync(() =>
        {
            window = new AcessoRemotoViewerWindow(wsUrl, "123456789", "")
            {
                ShowActivated = false,
                WindowState = WindowState.Normal,
                Left = -32000,
                Top = -32000,
                ShowInTaskbar = false,
                Width = 400,
                Height = 300,
                MaxReconnectAttempts = 3,
                ReconnectAttemptIntervalMs = 80,
            };

            bool sawReconnecting = false;
            bool sawSentOverlay = false;
            bool sawWaitingCard = false;
            var pollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(25), DispatcherPriority.Background, (_, _) =>
            {
                if (string.Equals(window.LblConnOverlayTitle.Text, "Solicitação enviada!", StringComparison.Ordinal)
                    && window.ConnectionStatusOverlay.Visibility == Visibility.Visible)
                {
                    sawSentOverlay = true;
                }

                if (window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.Reconnecting)
                {
                    sawReconnecting = true;
                    allowSecondAcceptTcs.TrySetResult(true);
                }
                else if (sawReconnecting
                    && window.WaitingCard.Visibility == Visibility.Visible
                    && window.ConnectionStatusOverlay.Visibility == Visibility.Collapsed)
                {
                    sawWaitingCard = true;
                    sawWaitingCardTcs.TrySetResult((window.ConnectionStatusOverlay.Visibility, window.LblConnOverlayTitle.Text));
                    allowAcceptConsentTcs.TrySetResult(true);
                }
                else if (sawWaitingCard
                    && window.WaitingCard.Visibility == Visibility.Collapsed
                    && (window.LblStatusText.Text?.Contains("Conectado", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    resumedTcs.TrySetResult(true);
                }

                Assert.False(sawSentOverlay);
            }, dispatcher);

            window.Closed += (_, _) => pollTimer.Stop();
            pollTimer.Start();
            window.Show();
        });

        try
        {
            var waitingCompleted = await Task.WhenAny(sawWaitingCardTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            if (waitingCompleted != sawWaitingCardTcs.Task)
            {
                string diag = await dispatcher.InvokeAsync(() =>
                    $"state={window!.CurrentConnectionOverlayState}, overlayVis={window.ConnectionStatusOverlay.Visibility}, waitingVis={window.WaitingCard.Visibility}, status={window.LblStatusText.Text}, mainConnCount={Volatile.Read(ref mainConnCount)}");
                Assert.Fail($"Timeout waiting for WaitingCard: {diag}");
            }
            var waiting = await sawWaitingCardTcs.Task;
            Assert.Equal(Visibility.Collapsed, waiting.OverlayVis);
            Assert.NotEqual("Solicitação enviada!", waiting.OverlayTitle);

            Assert.True(await resumedTcs.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(2, Volatile.Read(ref mainConnCount));
        }
        finally
        {
            serverCts.Cancel();
            try { tcpListener.Stop(); } catch { }
            await Task.WhenAny(serverTask, Task.Delay(1000));
            if (window != null)
            {
                await dispatcher.InvokeAsync(() => { try { window.Close(); } catch { } });
            }
        }
    }

    [Fact]
    public async Task ViewerWindow_RetriesBeyondSixAttemptsWithinTimeWindow_UntilHostReturnsOnline()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int mainConnCount = 0;

        var serverTask = Task.Run(async () =>
        {
            using (var conn1 = await AcceptViewerMainConnectionAsync(tcpListener, serverCts.Token, () => Interlocked.Increment(ref mainConnCount)))
            {
                await Task.Delay(200, serverCts.Token);
                conn1.Tcp.Client.Close();
            }

            // Simula host offline pelas próximas 7 tentativas (total 8 conexões) antes de voltar online na 9ª
            int offlineAttempts = 0;
            while (offlineAttempts < 7 && !serverCts.IsCancellationRequested)
            {
                var tcp = await tcpListener.AcceptTcpClientAsync(serverCts.Token);
                try
                {
                    using var ws = await AcceptRawWebSocketAsync(tcp.GetStream(), serverCts.Token);
                    var buf = new byte[64 * 1024];
                    var recv = await ws.ReceiveAsync(buf, serverCts.Token);
                    if (recv.MessageType != WebSocketMessageType.Text || recv.Count == 0)
                        continue;

                    var json = Encoding.UTF8.GetString(buf, 0, recv.Count);
                    using var doc = JsonDocument.Parse(json);
                    var msgType = doc.RootElement.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;
                    if (string.Equals(msgType, AcessoRemotoProtocol.TypeConnectViewerFile, StringComparison.Ordinal))
                        continue;

                    offlineAttempts++;
                    Interlocked.Increment(ref mainConnCount);
                    var errJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        type = AcessoRemotoProtocol.TypeError,
                        message = "computador remoto com ID 123456789 está offline"
                    }));
                    await ws.SendAsync(errJson, WebSocketMessageType.Text, true, serverCts.Token);
                }
                catch when (!serverCts.IsCancellationRequested)
                {
                }
                finally
                {
                    try { tcp.Dispose(); } catch { }
                }
            }

            using var connRecovered = await AcceptViewerMainConnectionAsync(tcpListener, serverCts.Token, () => Interlocked.Increment(ref mainConnCount));
            var recvBuf = new byte[4096];
            while (!serverCts.IsCancellationRequested && connRecovered.Ws.State == WebSocketState.Open)
            {
                try
                {
                    var res = await connRecovered.Ws.ReceiveAsync(recvBuf, serverCts.Token);
                    if (res.MessageType == WebSocketMessageType.Close)
                        break;
                }
                catch
                {
                    break;
                }
            }
        });

        var dispatcher = WpfTestThread.EnsureDispatcher();
        AcessoRemotoViewerWindow? window = null;
        var resumedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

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
                MaxReconnectAttempts = 0,
                ReconnectWindowMs = 10000,
                ReconnectAttemptIntervalMs = 50,
            };

            bool sawReconnecting = false;
            var pollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(25), DispatcherPriority.Background, (_, _) =>
            {
                if (window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.Reconnecting)
                {
                    sawReconnecting = true;
                }
                else if (sawReconnecting && window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.Hidden)
                {
                    resumedTcs.TrySetResult(true);
                }
            }, dispatcher);

            window.Closed += (_, _) => pollTimer.Stop();
            pollTimer.Start();
            window.Show();
        });

        try
        {
            var completed = await Task.WhenAny(resumedTcs.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            if (completed != resumedTcs.Task)
            {
                string diag = await dispatcher.InvokeAsync(() =>
                    $"state={window!.CurrentConnectionOverlayState}, overlayVis={window.ConnectionStatusOverlay.Visibility}, status={window.LblStatusText.Text}, detail={window.LblConnOverlayDetail.Text}, mainConnCount={Volatile.Read(ref mainConnCount)}");
                Assert.Fail($"Timeout waiting for resume: {diag}");
            }
            Assert.True(await resumedTcs.Task);
            Assert.True(Volatile.Read(ref mainConnCount) >= 9);
        }
        finally
        {
            serverCts.Cancel();
            try { tcpListener.Stop(); } catch { }
            await Task.WhenAny(serverTask, Task.Delay(1000));
            if (window != null)
            {
                await dispatcher.InvokeAsync(() => { try { window.Close(); } catch { } });
            }
        }
    }

    [Fact]
    public async Task ViewerWindow_ShowsEndedByUserOverlay_WhenHostRefusesAfterReturningToWaitingCard()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int consentPromptConnections = 0;
        var allowSecondAcceptTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRefuseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            using (var conn1 = await AcceptViewerSupervisedConnectionAsync(tcpListener, sendMonitorsList: true, serverCts.Token))
            {
                await Task.Delay(200, serverCts.Token);
                conn1.Tcp.Client.Close();
            }

            await allowSecondAcceptTcs.Task.WaitAsync(serverCts.Token);
            await Task.Delay(60, serverCts.Token);

            // Host volta online na reconexão e abre prompt, depois usuário recusa
            using var connPrompt = await AcceptViewerSupervisedConnectionAsync(tcpListener, sendMonitorsList: false, serverCts.Token, () => Interlocked.Increment(ref consentPromptConnections));
            await allowRefuseTcs.Task.WaitAsync(serverCts.Token);
            var endedJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeSessionEnded,
                message = "A solicitação de acesso remoto foi recusada pelo utilizador."
            }));
            await connPrompt.Ws.SendAsync(endedJson, WebSocketMessageType.Text, true, serverCts.Token);
            await connPrompt.Ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "Refused", serverCts.Token);
        });

        var dispatcher = WpfTestThread.EnsureDispatcher();
        AcessoRemotoViewerWindow? window = null;
        var sawWaitingCardTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var endedTcs = new TaskCompletionSource<(string Title, Visibility RetryVis)>(TaskCreationOptions.RunContinuationsAsynchronously);

        await dispatcher.InvokeAsync(() =>
        {
            window = new AcessoRemotoViewerWindow(wsUrl, "123456789", "")
            {
                ShowActivated = false,
                WindowState = WindowState.Normal,
                Left = -32000,
                Top = -32000,
                ShowInTaskbar = false,
                Width = 400,
                Height = 300,
                MaxReconnectAttempts = 0,
                ReconnectWindowMs = 10000,
                ReconnectAttemptIntervalMs = 80,
            };

            bool sawReconnecting = false;
            var pollTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(25), DispatcherPriority.Background, (_, _) =>
            {
                if (window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.Reconnecting)
                {
                    sawReconnecting = true;
                    allowSecondAcceptTcs.TrySetResult(true);
                }
                else if (sawReconnecting
                    && window.WaitingCard.Visibility == Visibility.Visible
                    && window.ConnectionStatusOverlay.Visibility == Visibility.Collapsed)
                {
                    sawWaitingCardTcs.TrySetResult(true);
                    allowRefuseTcs.TrySetResult(true);
                }
                else if (window.CurrentConnectionOverlayState == AcessoRemotoViewerWindow.ConnectionOverlayState.EndedByUser
                    && window.ConnectionStatusOverlay.Visibility == Visibility.Visible)
                {
                    endedTcs.TrySetResult((window.LblConnOverlayTitle.Text, window.BtnConnOverlayRetry.Visibility));
                }
            }, dispatcher);

            window.Closed += (_, _) => pollTimer.Stop();
            pollTimer.Start();
            window.Show();
        });

        try
        {
            Assert.True(await sawWaitingCardTcs.Task.WaitAsync(TimeSpan.FromSeconds(8)));

            var ended = await endedTcs.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.Equal("Conexão finalizada pelo usuário", ended.Title);
            Assert.Equal(Visibility.Visible, ended.RetryVis);
            Assert.Equal(1, Volatile.Read(ref consentPromptConnections));
        }
        finally
        {
            serverCts.Cancel();
            try { tcpListener.Stop(); } catch { }
            await Task.WhenAny(serverTask, Task.Delay(1000));
            if (window != null)
            {
                await dispatcher.InvokeAsync(() => { try { window.Close(); } catch { } });
            }
        }
    }

    [Fact]
    public void RemoteLogService_DoesNotSendLogs_WhenSuppressedOrLoopbackServer()
    {
        Assert.True(AcessoRemotoLogService.SuppressSending);
        Assert.False(AcessoRemotoLogService.ShouldSendForServerUrl("ws://127.0.0.1:5000/remoto-ws"));
        Assert.False(AcessoRemotoLogService.ShouldSendForServerUrl("ws://localhost:5000/remoto-ws"));
        Assert.False(AcessoRemotoLogService.ShouldSendForServerUrl("wss://angelus.sisteconsultoria.com.br/remoto-ws"));
    }

    private static async Task<AcceptedViewerConnection> AcceptViewerSupervisedConnectionAsync(
        TcpListener listener,
        bool sendMonitorsList,
        CancellationToken ct,
        Action? onMainConnect = null)
    {
        while (true)
        {
            var tcp = await listener.AcceptTcpClientAsync(ct);
            WebSocket? ws = null;
            try
            {
                ws = await AcceptRawWebSocketAsync(tcp.GetStream(), ct);
                var buf = new byte[64 * 1024];
                var recv = await ws.ReceiveAsync(buf, ct);
                if (recv.MessageType != WebSocketMessageType.Text || recv.Count == 0)
                {
                    try { ws.Dispose(); } catch { }
                    try { tcp.Dispose(); } catch { }
                    continue;
                }

                var json = Encoding.UTF8.GetString(buf, 0, recv.Count);
                using var doc = JsonDocument.Parse(json);
                var msgType = doc.RootElement.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;

                if (string.Equals(msgType, AcessoRemotoProtocol.TypeConnectViewerFile, StringComparison.Ordinal))
                {
                    var fileConnJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        type = AcessoRemotoProtocol.TypeViewerFileConnected,
                        status = "ok"
                    }));
                    await ws.SendAsync(fileConnJson, WebSocketMessageType.Text, true, ct);
                    continue;
                }

                onMainConnect?.Invoke();

                var connectedJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    type = "viewer_connected",
                    status = "pending_consent",
                    unattended = false,
                    session_token = "test-supervised-token"
                }));
                await ws.SendAsync(connectedJson, WebSocketMessageType.Text, true, ct);

                if (sendMonitorsList)
                {
                    var monitorsJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        type = "monitors_list",
                        monitor_index = 0,
                        supports_tiles = true,
                        supports_binary_files = true,
                        monitors = new[] { new { index = 0, name = "Monitor 1", x = 0, y = 0, width = 1920, height = 1080, primary = true } }
                    }));
                    await ws.SendAsync(monitorsJson, WebSocketMessageType.Text, true, ct);
                }

                return new AcceptedViewerConnection(tcp, ws);
            }
            catch when (!ct.IsCancellationRequested)
            {
                try { ws?.Dispose(); } catch { }
                try { tcp.Dispose(); } catch { }
            }
        }
    }

    private sealed class AcceptedViewerConnection : IDisposable
    {
        public TcpClient Tcp { get; }
        public WebSocket Ws { get; }

        public AcceptedViewerConnection(TcpClient tcp, WebSocket ws)
        {
            Tcp = tcp;
            Ws = ws;
        }

        public void Dispose()
        {
            try { Ws.Dispose(); } catch { }
            try { Tcp.Dispose(); } catch { }
        }
    }

    private static async Task<AcceptedViewerConnection> AcceptViewerMainConnectionAsync(
        TcpListener listener,
        CancellationToken ct,
        Action? onMainConnect = null)
    {
        while (true)
        {
            var tcp = await listener.AcceptTcpClientAsync(ct);
            WebSocket? ws = null;
            try
            {
                ws = await AcceptRawWebSocketAsync(tcp.GetStream(), ct);
                var buf = new byte[64 * 1024];
                var recv = await ws.ReceiveAsync(buf, ct);
                if (recv.MessageType != WebSocketMessageType.Text || recv.Count == 0)
                {
                    try { ws.Dispose(); } catch { }
                    try { tcp.Dispose(); } catch { }
                    continue;
                }

                var json = Encoding.UTF8.GetString(buf, 0, recv.Count);
                using var doc = JsonDocument.Parse(json);
                var msgType = doc.RootElement.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;

                if (string.Equals(msgType, AcessoRemotoProtocol.TypeConnectViewerFile, StringComparison.Ordinal))
                {
                    var fileConnJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        type = AcessoRemotoProtocol.TypeViewerFileConnected,
                        status = "ok"
                    }));
                    await ws.SendAsync(fileConnJson, WebSocketMessageType.Text, true, ct);
                    var fws = ws;
                    var ftcp = tcp;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var fbuf = new byte[4096];
                            while (!ct.IsCancellationRequested && fws.State == WebSocketState.Open)
                            {
                                var r = await fws.ReceiveAsync(fbuf, ct);
                                if (r.MessageType == WebSocketMessageType.Close) break;
                            }
                        }
                        catch { }
                        finally
                        {
                            try { fws.Dispose(); } catch { }
                            try { ftcp.Dispose(); } catch { }
                        }
                    });
                    continue;
                }

                onMainConnect?.Invoke();

                var connectedJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    type = "viewer_connected",
                    status = "ok",
                    unattended = true,
                    session_token = "test-token"
                }));
                await ws.SendAsync(connectedJson, WebSocketMessageType.Text, true, ct);

                var monitorsJson = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    type = "monitors_list",
                    monitor_index = 0,
                    supports_tiles = true,
                    supports_binary_files = true,
                    monitors = new[] { new { index = 0, name = "Monitor 1", x = 0, y = 0, width = 1920, height = 1080, primary = true } }
                }));
                await ws.SendAsync(monitorsJson, WebSocketMessageType.Text, true, ct);
                return new AcceptedViewerConnection(tcp, ws);
            }
            catch when (!ct.IsCancellationRequested)
            {
                try { ws?.Dispose(); } catch { }
                try { tcp.Dispose(); } catch { }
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
}
