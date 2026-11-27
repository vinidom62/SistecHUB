using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SistecHub.Modulos.AcessoRemoto;
using Xunit;

namespace SistecHub.Tests;

[Collection("InputBlockerSequential")]
public sealed class FileTransferFlowControlTests
{
    [Fact]
    public void Protocol_DefaultFileChunkSize_Is64KB()
    {
        Assert.Equal(64 * 1024, AcessoRemotoProtocol.DefaultFileChunkSize);
        Assert.Equal(256 * 1024, AcessoRemotoProtocol.DedicatedFileChunkSize);
        Assert.Equal(260 * 1024, AcessoRemotoProtocol.DedicatedWebSocketBufferSize);
    }

    [Fact]
    public void Protocol_BuildFileChannelUri_DerivesDedicatedRouteSafely()
    {
        var prodMain = new Uri("wss://angelus.sisteconsultoria.com.br/remoto-ws");
        Assert.Equal("wss://angelus.sisteconsultoria.com.br/remoto-ws-file", AcessoRemotoProtocol.BuildFileChannelUri(prodMain).AbsoluteUri);

        var localMain = new Uri("ws://127.0.0.1:18777/ws");
        Assert.Equal("ws://127.0.0.1:18777/ws-file", AcessoRemotoProtocol.BuildFileChannelUri(localMain).AbsoluteUri);

        var customMain = new Uri("ws://127.0.0.1:9000/custom-endpoint");
        Assert.Equal(customMain, AcessoRemotoProtocol.BuildFileChannelUri(customMain));
    }

    [Fact]
    public void Protocol_RentAndBuildBinaryFileChunkPacket_RoundTripsAndParsesSlice()
    {
        var payload = new byte[AcessoRemotoProtocol.DedicatedFileChunkSize];
        Random.Shared.NextBytes(payload);

        var (rentedBuf, pktLen) = AcessoRemotoProtocol.RentAndBuildBinaryFileChunkPacket(
            subType: AcessoRemotoProtocol.FileSubTypeUpload,
            isLast: true,
            suppressList: true,
            autoExtract: false,
            offset: 512L * 1024,
            totalSize: 768L * 1024,
            fileIndex: 3,
            transferId: "tx-pooled-256k",
            pathOrName: @"C:\temp\arquivo_grande.bin",
            payload: payload);

        try
        {
            Assert.True(AcessoRemotoProtocol.TryParseBinaryFileChunkPacketSlice(
                rentedBuf.AsSpan(0, pktLen),
                out byte subType,
                out bool isLast,
                out bool suppressList,
                out bool autoExtract,
                out long offset,
                out long totalSize,
                out int fileIndex,
                out string transferId,
                out string pathOrName,
                out int payloadOffset,
                out int payloadLength));

            Assert.Equal(AcessoRemotoProtocol.FileSubTypeUpload, subType);
            Assert.True(isLast);
            Assert.True(suppressList);
            Assert.False(autoExtract);
            Assert.Equal(512L * 1024, offset);
            Assert.Equal(768L * 1024, totalSize);
            Assert.Equal(3, fileIndex);
            Assert.Equal("tx-pooled-256k", transferId);
            Assert.Equal(@"C:\temp\arquivo_grande.bin", pathOrName);
            Assert.Equal(payload.Length, payloadLength);
            Assert.True(payload.AsSpan().SequenceEqual(rentedBuf.AsSpan(payloadOffset, payloadLength)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedBuf);
        }
    }

    [Fact]
    public void Protocol_BinaryFileAck_RoundTripsAllFields()
    {
        var pkt = AcessoRemotoProtocol.BuildBinaryFileAckPacket(
            subType: AcessoRemotoProtocol.FileSubTypeDownload,
            userInputActive: true,
            ackedOffset: 10L * 1024 * 1024 + 65536,
            rttMs: 42,
            baselineRttMs: 18,
            transferId: "tx-abc-123");

        Assert.True(AcessoRemotoProtocol.TryParseBinaryFileAckPacket(
            pkt,
            out byte subType,
            out bool userInputActive,
            out long ackedOffset,
            out int rttMs,
            out int baselineRttMs,
            out string transferId));

        Assert.Equal(AcessoRemotoProtocol.FileSubTypeDownload, subType);
        Assert.True(userInputActive);
        Assert.Equal(10L * 1024 * 1024 + 65536, ackedOffset);
        Assert.Equal(42, rttMs);
        Assert.Equal(18, baselineRttMs);
        Assert.Equal("tx-abc-123", transferId);
    }

    [Fact]
    public void Protocol_BinaryFileAck_RejectsInvalidAndTruncatedPackets()
    {
        Assert.False(AcessoRemotoProtocol.TryParseBinaryFileAckPacket(
            ReadOnlySpan<byte>.Empty,
            out _, out _, out _, out _, out _, out _));

        var wrongOpcode = new byte[AcessoRemotoProtocol.BinaryFileAckHeaderSize];
        wrongOpcode[0] = AcessoRemotoProtocol.OpFileChunk;
        Assert.False(AcessoRemotoProtocol.TryParseBinaryFileAckPacket(
            wrongOpcode,
            out _, out _, out _, out _, out _, out _));

        var valid = AcessoRemotoProtocol.BuildBinaryFileAckPacket(
            AcessoRemotoProtocol.FileSubTypeUpload,
            userInputActive: false,
            ackedOffset: 65536,
            rttMs: 0,
            baselineRttMs: 0,
            transferId: "long-transfer-id");

        // Truncated by 2 bytes must fail cleanly
        Assert.False(AcessoRemotoProtocol.TryParseBinaryFileAckPacket(
            valid.AsSpan(0, valid.Length - 2),
            out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void Protocol_SupportsFileFlowControl_SerializesAndDeserializes()
    {
        var msg = new AcessoRemotoMessage
        {
            Type = AcessoRemotoProtocol.TypeMonitorsList,
            SupportsBinaryFiles = true,
            SupportsFileFlowControl = true,
        };

        var json = JsonSerializer.Serialize(msg);
        Assert.Contains("\"supports_file_flow_control\":true", json, StringComparison.Ordinal);

        var parsed = JsonSerializer.Deserialize<AcessoRemotoMessage>(json);
        Assert.NotNull(parsed);
        Assert.True(parsed!.SupportsFileFlowControl);
    }

    [Fact]
    public void FlowController_RttBrake_EngagesOnLatencySpike_AndReleasesOnRecovery()
    {
        long nowMs = 1000;
        var controller = new AcessoRemotoTransferFlowController(() => nowMs);

        // Idle baseline established at 20 ms
        controller.RecordRttSample(20);
        Assert.Equal(20, controller.BaselineRttMs);
        Assert.Equal(0, controller.ComputeNextChunkDelayMs(usedFileChannel: true, localSendMs: 2));

        using var scope = controller.BeginTransfer("tx-brake", flowControlEnabled: true);
        Assert.Equal(AcessoRemotoTransferFlowController.FastLatencyPollIntervalMs, controller.RecommendedLatencyPollIntervalMs);

        // Healthy samples ramp window up toward MaxWindowChunks (8)
        for (int i = 0; i < 6; i++)
        {
            nowMs += 300;
            controller.RecordRttSample(24);
        }
        Assert.Equal(AcessoRemotoTransferFlowController.MaxWindowChunks, controller.GetEffectiveWindowChunks(usedFileChannel: true));
        Assert.Equal(0, controller.ComputeNextChunkDelayMs(usedFileChannel: true, localSendMs: 2));

        // Mild congestion (+40 ms above baseline) -> light brake
        nowMs += 250;
        controller.RecordRttSample(60);
        int mildWindow = controller.GetEffectiveWindowChunks(usedFileChannel: true);
        int mildDelay = controller.ComputeNextChunkDelayMs(usedFileChannel: true, localSendMs: 2);
        Assert.InRange(mildWindow, 1, 3);
        Assert.InRange(mildDelay, 10, 28);

        // Severe bufferbloat spike (+200 ms above baseline) -> hard brake, baseline must NOT rise during transfer
        nowMs += 250;
        controller.RecordRttSample(220);
        Assert.Equal(20, controller.BaselineRttMs);
        Assert.Equal(1, controller.GetEffectiveWindowChunks(usedFileChannel: true));
        int severeDelay = controller.ComputeNextChunkDelayMs(usedFileChannel: true, localSendMs: 2);
        Assert.True(severeDelay >= 80, $"Expected severe brake delay >= 80ms, got {severeDelay}ms");

        // Recovery back to baseline -> delay returns to 0 and window ramps up smoothly
        for (int i = 0; i < 10; i++)
        {
            nowMs += 300;
            controller.RecordRttSample(22);
        }
        Assert.Equal(0, controller.ComputeNextChunkDelayMs(usedFileChannel: true, localSendMs: 2));
        Assert.True(controller.GetEffectiveWindowChunks(usedFileChannel: true) >= 5);
    }

    [Fact]
    public void FlowController_OverduePendingPing_EngagesBrakeBeforePongArrives()
    {
        long nowMs = 5000;
        var controller = new AcessoRemotoTransferFlowController(() => nowMs);
        controller.RecordRttSample(15);

        controller.RecordPingSent();
        nowMs += 300; // 300ms waiting without pong => overdue

        Assert.Equal(1, controller.GetEffectiveWindowChunks(usedFileChannel: true));
        Assert.True(controller.ComputeNextChunkDelayMs(usedFileChannel: true, localSendMs: 1) >= 80);

        // Once pong arrives with healthy RTT, pending timer clears
        controller.RecordRttSample(18);
        Assert.Equal(0, controller.ComputeNextChunkDelayMs(usedFileChannel: true, localSendMs: 1));
    }

    [Fact]
    public void FlowController_UserInputPriority_AndFallbackRateLimiting()
    {
        long nowMs = 10_000;
        var controller = new AcessoRemotoTransferFlowController(() => nowMs);
        controller.RecordRttSample(15);

        // Ramp window up to MaxWindowChunks (24) on clean link
        for (int i = 0; i < 4; i++)
        {
            nowMs += 300;
            controller.RecordRttSample(16);
        }
        Assert.Equal(AcessoRemotoTransferFlowController.MaxWindowChunks, controller.GetEffectiveWindowChunks(usedFileChannel: true));

        // On dedicated file channel with clean link (delta <= 25ms):
        // active user input temporarily caps window without imposing an artificial 18ms per-chunk sleep
        controller.NotifyUserInputActivity();
        Assert.True(controller.IsUserInputActive);
        Assert.True(controller.GetEffectiveWindowChunks(usedFileChannel: true) <= AcessoRemotoTransferFlowController.InputActiveHealthyWindowCapChunks);
        Assert.Equal(0, controller.ComputeNextChunkDelayMs(usedFileChannel: true, localSendMs: 1));

        // On dedicated channel when latency DOES rise (delta > 25ms) during user input, brake engages immediately
        nowMs += 100;
        controller.RecordRttSample(55);
        Assert.Equal(1, controller.GetEffectiveWindowChunks(usedFileChannel: true));
        Assert.True(controller.ComputeNextChunkDelayMs(usedFileChannel: true, localSendMs: 1) >= 35);

        // After user input quiet window (> 400 ms) and RTT recovery, restriction lifts
        nowMs += AcessoRemotoTransferFlowController.UserInputActiveWindowMs + 50;
        controller.RecordRttSample(16);
        Assert.False(controller.IsUserInputActive);
        Assert.Equal(0, controller.ComputeNextChunkDelayMs(usedFileChannel: true, localSendMs: 1));

        // Fallback on main WebSocket always clamps window to 1 and enforces >= 30ms (>= 65ms during user input)
        Assert.Equal(1, controller.GetEffectiveWindowChunks(usedFileChannel: false));
        Assert.True(controller.ComputeNextChunkDelayMs(usedFileChannel: false, localSendMs: 1) >= 30);
        controller.NotifyUserInputActivity();
        Assert.True(controller.ComputeNextChunkDelayMs(usedFileChannel: false, localSendMs: 1) >= 65);
    }

    [Fact]
    public async Task FileSystem_WriteFileChunkAsync_PreallocatesAndTrimsExactFinalSize()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"sistec_test_async_fs_{Guid.NewGuid():N}.bin");
        try
        {
            var chunk1 = new byte[AcessoRemotoProtocol.DedicatedFileChunkSize];
            var chunk2 = new byte[12345];
            Random.Shared.NextBytes(chunk1);
            Random.Shared.NextBytes(chunk2);

            // Inform a larger totalSize than actually written (simulating file shrink) to verify final SetLength trim
            long declaredTotal = (long)chunk1.Length * 3;
            await AcessoRemotoFileSystem.WriteFileChunkAsync(tempFile, 0, chunk1, isLast: false, totalSize: declaredTotal);
            await AcessoRemotoFileSystem.WriteFileChunkAsync(tempFile, chunk1.Length, chunk2, isLast: true, totalSize: declaredTotal);

            var actual = await File.ReadAllBytesAsync(tempFile);
            Assert.Equal(chunk1.Length + chunk2.Length, actual.Length);
            Assert.True(chunk1.AsSpan().SequenceEqual(actual.AsSpan(0, chunk1.Length)));
            Assert.True(chunk2.AsSpan().SequenceEqual(actual.AsSpan(chunk1.Length, chunk2.Length)));
        }
        finally
        {
            AcessoRemotoFileSystem.CloseActiveUpload(tempFile);
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public async Task FileSystem_WriteFileChunkAsync_CloseMidTransferDoesNotLeakHandle()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"sistec_test_close_mid_{Guid.NewGuid():N}.bin");
        try
        {
            var chunk = new byte[AcessoRemotoProtocol.DedicatedFileChunkSize];
            Random.Shared.NextBytes(chunk);

            await AcessoRemotoFileSystem.WriteFileChunkAsync(tempFile, 0, chunk, isLast: false, totalSize: chunk.Length * 4L);
            AcessoRemotoFileSystem.CloseActiveUpload(tempFile);

            // Subsequent chunk after CloseActiveUpload must cleanly reopen and finish without leaking handles
            await AcessoRemotoFileSystem.WriteFileChunkAsync(tempFile, chunk.Length, chunk.AsMemory(0, 1024), isLast: true, totalSize: chunk.Length + 1024L);

            // File must be immediately deletable (no open handle left behind)
            File.Delete(tempFile);
            Assert.False(File.Exists(tempFile));
        }
        finally
        {
            AcessoRemotoFileSystem.CloseActiveUpload(tempFile);
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public async Task FlowController_SmallFinalTailChunk_DoesNotStallWhenUsingChannelChunkSize()
    {
        var controller = new AcessoRemotoTransferFlowController();
        const int dedicatedChunk = AcessoRemotoProtocol.DedicatedFileChunkSize;
        using var scope = controller.BeginTransfer("tx-tail", flowControlEnabled: true);

        // 2 full 256KB chunks in flight (< InitialWindowChunks = 4)
        controller.OnChunkSent("tx-tail", dedicatedChunk);
        controller.OnChunkSent("tx-tail", dedicatedChunk * 2L);

        // Final tiny tail chunk at offset 512KB must pass immediately when using channel chunk size (256KB)
        bool granted = await controller.WaitForWindowSlotAsync(
            "tx-tail",
            dedicatedChunk * 2L,
            usedFileChannel: true,
            CancellationToken.None,
            dedicatedChunk);
        Assert.True(granted);
    }

    [Fact]
    public void FlowController_BaselineAdaptsWhenIdle_AfterNetworkRouteChanges()
    {
        long nowMs = 0;
        var controller = new AcessoRemotoTransferFlowController(() => nowMs);

        controller.RecordRttSample(10);
        Assert.Equal(10, controller.BaselineRttMs);

        // Advance past the 60s rolling baseline window while idle with new 55ms route RTT
        for (int i = 1; i <= 5; i++)
        {
            nowMs += AcessoRemotoTransferFlowController.BaselineBucketDurationMs;
            controller.RecordRttSample(55);
        }

        Assert.Equal(55, controller.BaselineRttMs);
    }

    [Fact]
    public void FlowController_GetTelemetrySnapshot_ReflectsOverduePendingPing()
    {
        long nowMs = 2000;
        var controller = new AcessoRemotoTransferFlowController(() => nowMs);
        controller.RecordRttSample(20);

        controller.RecordPingSent();
        nowMs += 400; // Ping overdue by 400ms before pong returns

        var (currentRtt, baselineRtt, _) = controller.GetTelemetrySnapshot();
        Assert.Equal(20, baselineRtt);
        Assert.True(currentRtt >= 380, $"Expected telemetry RTT to reflect overdue ping (>=380ms), got {currentRtt}ms");
    }

    [Fact]
    public void FlowController_LongActiveTransferOver60s_DoesNotPolluteBaselineBuckets()
    {
        long nowMs = 0;
        var controller = new AcessoRemotoTransferFlowController(() => nowMs);
        controller.RecordRttSample(20);
        Assert.Equal(20, controller.BaselineRttMs);

        // Run an active transfer for 75 seconds (> 60s bucket window) with elevated 180ms RTT
        using (controller.BeginTransfer("tx-long", flowControlEnabled: true))
        {
            for (int i = 1; i <= 15; i++)
            {
                nowMs += 5_000;
                controller.RecordRttSample(180);
            }
            Assert.Equal(20, controller.BaselineRttMs);
        }

        // Immediately after transfer ends, a draining 150ms sample must NOT jump baseline up
        nowMs += 1_000;
        controller.RecordRttSample(150);
        Assert.Equal(20, controller.BaselineRttMs);

        // After 60+ seconds of genuine idle time on a 55ms route, baseline adapts cleanly
        for (int i = 1; i <= 5; i++)
        {
            nowMs += AcessoRemotoTransferFlowController.BaselineBucketDurationMs;
            controller.RecordRttSample(55);
        }
        Assert.Equal(55, controller.BaselineRttMs);
    }

    [Fact]
    public async Task FlowController_ReusedTransferId_OldScopeDisposeDoesNotCloseNewTransfer()
    {
        var controller = new AcessoRemotoTransferFlowController
        {
            AckWaitTimeoutMs = 1500
        };
        const int chunk = AcessoRemotoProtocol.DefaultFileChunkSize;

        var scope1 = controller.BeginTransfer("tx-dup", flowControlEnabled: true);
        using var scope2 = controller.BeginTransfer("tx-dup", flowControlEnabled: true);

        // Disposing the superseded scope1 must NOT remove or close scope2's active window
        scope1.Dispose();

        var waitTask = controller.WaitForWindowSlotAsync(
            "tx-dup",
            (long)AcessoRemotoTransferFlowController.InitialWindowChunks * chunk,
            usedFileChannel: true,
            CancellationToken.None,
            chunk);
        await Task.Delay(50);
        Assert.False(waitTask.IsCompleted);

        controller.OnAckReceived("tx-dup", (long)chunk);
        bool granted = await waitTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(granted);
    }

    [Fact]
    public async Task FlowController_SlidingWindow_BlocksWhenFull_AndUnblocksOnCumulativeAck()
    {
        long nowMs = 1000;
        var controller = new AcessoRemotoTransferFlowController(() => nowMs)
        {
            AckWaitTimeoutMs = 1500
        };

        const int chunk = AcessoRemotoProtocol.DefaultFileChunkSize;
        using var scope = controller.BeginTransfer("tx-win", flowControlEnabled: true);

        // InitialWindowChunks = 4 -> offsets 0, 64K, 128K, 192K pass immediately
        for (int i = 0; i < AcessoRemotoTransferFlowController.InitialWindowChunks; i++)
        {
            bool granted = await controller.WaitForWindowSlotAsync("tx-win", (long)i * chunk, usedFileChannel: true, CancellationToken.None, chunk);
            Assert.True(granted);
            controller.OnChunkSent("tx-win", (long)(i + 1) * chunk);
        }

        // 5th chunk (offset = 4 * 64K) must wait because 4 chunks are unacked in flight
        var waitTask = controller.WaitForWindowSlotAsync("tx-win", 4L * chunk, usedFileChannel: true, CancellationToken.None, chunk);
        await Task.Delay(50);
        Assert.False(waitTask.IsCompleted);

        // Cumulative ACK covering chunks 0..2 unblocks immediately
        controller.OnAckReceived("tx-win", 3L * chunk, remoteRttMs: 25, remoteBaselineRttMs: 20, remoteUserInputActive: false);
        bool unlocked = await waitTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(unlocked);
        Assert.Equal(20, controller.BaselineRttMs);
        Assert.Equal(25, controller.LatestRttMs);
    }

    [Fact]
    public async Task FlowController_SlidingWindow_TimesOutGracefullyInsteadOfDeadlocking()
    {
        var controller = new AcessoRemotoTransferFlowController
        {
            AckWaitTimeoutMs = 120
        };

        const int chunk = AcessoRemotoProtocol.DefaultFileChunkSize;
        using var scope = controller.BeginTransfer("tx-timeout", flowControlEnabled: true);

        bool timedOutResult = await controller.WaitForWindowSlotAsync(
            "tx-timeout",
            (long)AcessoRemotoTransferFlowController.InitialWindowChunks * chunk,
            usedFileChannel: true,
            CancellationToken.None,
            chunk);

        Assert.False(timedOutResult);
        Assert.Equal(1, controller.CurrentWindowChunks);
    }

    [Fact]
    public void FlowController_OverlappingTransfers_KeepFastPollingUntilAllComplete()
    {
        var controller = new AcessoRemotoTransferFlowController();
        var observedCounts = new List<int>();
        controller.ActiveTransferCountChanged += c => observedCounts.Add(c);

        Assert.Equal(AcessoRemotoTransferFlowController.IdleLatencyPollIntervalMs, controller.RecommendedLatencyPollIntervalMs);

        var t1 = controller.BeginTransfer("tx-1", flowControlEnabled: true);
        Assert.Equal(AcessoRemotoTransferFlowController.FastLatencyPollIntervalMs, controller.RecommendedLatencyPollIntervalMs);

        var t2 = controller.BeginPassiveTransfer();
        Assert.Equal(2, controller.ActiveTransferCount);

        t1.Dispose();
        Assert.Equal(1, controller.ActiveTransferCount);
        Assert.Equal(AcessoRemotoTransferFlowController.FastLatencyPollIntervalMs, controller.RecommendedLatencyPollIntervalMs);

        t2.Dispose();
        Assert.Equal(0, controller.ActiveTransferCount);
        Assert.Equal(AcessoRemotoTransferFlowController.IdleLatencyPollIntervalMs, controller.RecommendedLatencyPollIntervalMs);
        Assert.Equal(new[] { 1, 2, 1, 0 }, observedCounts);
    }

    [Fact]
    public async Task HostAgent_UploadWithFlowControl_SendsBinaryAck_AndNeverBlocksPing()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        string tempFile = Path.Combine(Path.GetTempPath(), $"sistec_test_upload_{Guid.NewGuid():N}.bin");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? hostTask = null;

        try
        {
            var acceptHostTask = Task.Run(async () =>
            {
                var tcp = await tcpListener.AcceptTcpClientAsync(cts.Token);
                return await AcceptRawWebSocketAsync(tcp.GetStream(), cts.Token);
            }, cts.Token);

            var hostClientWs = new ClientWebSocket();
            await hostClientWs.ConnectAsync(new Uri(wsUrl), cts.Token);
            using var relayHostWs = await acceptHostTask;

            hostTask = Task.Run(() =>
                AcessoRemotoAgentService.RunAgentSessionForTestAsync(hostClientWs, "111222333", "secret", cts.Token));

            // 1. Negotiate capabilities (technician_info + session_started)
            var techInfo = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeTechnicianInfo,
                technician_name = "Tester",
                supports_tiles = true,
                supports_binary_files = true,
                supports_file_flow_control = true
            }));
            await relayHostWs.SendAsync(techInfo, WebSocketMessageType.Text, true, cts.Token);

            var sessionStarted = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeSessionStarted,
                unattended = true,
                technician_name = "Tester",
                session_token = "tok-flow-test"
            }));
            await relayHostWs.SendAsync(sessionStarted, WebSocketMessageType.Text, true, cts.Token);

            // 2. Send 3 x 64KB upload chunks + OpPing immediately on main channel (fallback path)
            const int chunkSize = AcessoRemotoProtocol.DefaultFileChunkSize;
            const int chunkCount = 3;
            string transferId = "host-ack-test-1";
            var expectedBytes = new byte[chunkSize * chunkCount];
            Random.Shared.NextBytes(expectedBytes);

            for (int i = 0; i < chunkCount; i++)
            {
                var pkt = AcessoRemotoProtocol.BuildBinaryFileChunkPacket(
                    AcessoRemotoProtocol.FileSubTypeUpload,
                    isLast: i == chunkCount - 1,
                    suppressList: true,
                    autoExtract: false,
                    offset: (long)i * chunkSize,
                    totalSize: expectedBytes.Length,
                    fileIndex: -1,
                    transferId: transferId,
                    pathOrName: tempFile,
                    payload: expectedBytes.AsSpan(i * chunkSize, chunkSize));
                await relayHostWs.SendAsync(pkt, WebSocketMessageType.Binary, true, cts.Token);
            }

            long pingTs = 9876543210L;
            var pingPkt = new byte[9];
            pingPkt[0] = AcessoRemotoProtocol.OpPing;
            BinaryPrimitives.WriteInt64BigEndian(pingPkt.AsSpan(1, 8), pingTs);
            await relayHostWs.SendAsync(pingPkt, WebSocketMessageType.Binary, true, cts.Token);

            // 3. Verify Host responds with OpPong, supports_file_flow_control in monitors_list, and OpFileAck up to totalSize
            bool sawPong = false;
            bool sawFlowControlCapability = false;
            long highestAckedOffset = 0;
            var recvBuf = new byte[256 * 1024];

            while (!cts.IsCancellationRequested && (!sawPong || !sawFlowControlCapability || highestAckedOffset < expectedBytes.Length))
            {
                var (msgType, payload) = await ReceiveFullMessageAsync(relayHostWs, recvBuf, cts.Token);
                if (msgType == WebSocketMessageType.Close)
                    break;

                if (msgType == WebSocketMessageType.Text && payload.Length > 0)
                {
                    using var doc = JsonDocument.Parse(payload);
                    if (doc.RootElement.TryGetProperty("type", out var tProp) &&
                        string.Equals(tProp.GetString(), AcessoRemotoProtocol.TypeMonitorsList, StringComparison.Ordinal) &&
                        doc.RootElement.TryGetProperty("supports_file_flow_control", out var sffc) &&
                        sffc.ValueKind == JsonValueKind.True)
                    {
                        sawFlowControlCapability = true;
                    }
                }
                else if (msgType == WebSocketMessageType.Binary && payload.Length > 0)
                {
                    if (payload[0] == AcessoRemotoProtocol.OpPong && payload.Length >= 9)
                    {
                        long echoedTs = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(1, 8));
                        if (echoedTs == pingTs)
                            sawPong = true;
                    }
                    else if (payload[0] == AcessoRemotoProtocol.OpFileAck &&
                             AcessoRemotoProtocol.TryParseBinaryFileAckPacket(
                                 payload,
                                 out byte subType,
                                 out _,
                                 out long ackedOffset,
                                 out _,
                                 out _,
                                 out string ackTid) &&
                             subType == AcessoRemotoProtocol.FileSubTypeUpload &&
                             string.Equals(ackTid, transferId, StringComparison.Ordinal))
                    {
                        highestAckedOffset = Math.Max(highestAckedOffset, ackedOffset);
                    }
                }
            }

            Assert.True(sawFlowControlCapability, "Host must advertise supports_file_flow_control in monitors_list.");
            Assert.True(sawPong, "Host must echo OpPong promptly even while upload chunks are being processed.");
            Assert.Equal(expectedBytes.Length, highestAckedOffset);

            // 4. Verify uploaded file content matches byte-for-byte
            var writtenBytes = await File.ReadAllBytesAsync(tempFile, cts.Token);
            Assert.Equal(expectedBytes, writtenBytes);
        }
        finally
        {
            cts.Cancel();
            tcpListener.Stop();
            if (hostTask != null)
                await Task.WhenAny(hostTask, Task.Delay(1500));
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public async Task HostAgent_DownloadWithFlowControl_Sends64KBChunks_AndHonorsBinaryAck()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        string tempFile = Path.Combine(Path.GetTempPath(), $"sistec_test_download_{Guid.NewGuid():N}.bin");
        const int chunkSize = AcessoRemotoProtocol.DefaultFileChunkSize;
        var sourceBytes = new byte[chunkSize * 3 + 1234];
        Random.Shared.NextBytes(sourceBytes);
        await File.WriteAllBytesAsync(tempFile, sourceBytes);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? hostTask = null;

        try
        {
            var acceptHostTask = Task.Run(async () =>
            {
                var tcp = await tcpListener.AcceptTcpClientAsync(cts.Token);
                return await AcceptRawWebSocketAsync(tcp.GetStream(), cts.Token);
            }, cts.Token);

            var hostClientWs = new ClientWebSocket();
            await hostClientWs.ConnectAsync(new Uri(wsUrl), cts.Token);
            using var relayHostWs = await acceptHostTask;

            hostTask = Task.Run(() =>
                AcessoRemotoAgentService.RunAgentSessionForTestAsync(hostClientWs, "444555666", "secret", cts.Token));

            var techInfo = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeTechnicianInfo,
                technician_name = "Tester",
                supports_tiles = true,
                supports_binary_files = true,
                supports_file_flow_control = true
            }));
            await relayHostWs.SendAsync(techInfo, WebSocketMessageType.Text, true, cts.Token);

            var sessionStarted = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeSessionStarted,
                unattended = true,
                technician_name = "Tester",
                session_token = "tok-dl-test"
            }));
            await relayHostWs.SendAsync(sessionStarted, WebSocketMessageType.Text, true, cts.Token);

            string transferId = "host-dl-test-1";
            var dlStart = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeFsDownloadStart,
                remote_path = tempFile,
                transfer_id = transferId
            }));
            await relayHostWs.SendAsync(dlStart, WebSocketMessageType.Text, true, cts.Token);

            using var receivedMs = new MemoryStream(sourceBytes.Length);
            var recvBuf = new byte[256 * 1024];
            bool sawLast = false;
            int chunkCount = 0;

            while (!cts.IsCancellationRequested && !sawLast)
            {
                var (msgType, payload) = await ReceiveFullMessageAsync(relayHostWs, recvBuf, cts.Token);
                if (msgType == WebSocketMessageType.Close)
                    break;

                if (msgType == WebSocketMessageType.Binary && payload.Length > 0 && payload[0] == AcessoRemotoProtocol.OpFileChunk)
                {
                    if (AcessoRemotoProtocol.TryParseBinaryFileChunkPacketSlice(
                            payload,
                            out byte subType,
                            out bool isLast,
                            out _,
                            out _,
                            out long offset,
                            out long totalSize,
                            out _,
                            out string tid,
                            out _,
                            out int payloadOffset,
                            out int payloadLength) &&
                        subType == AcessoRemotoProtocol.FileSubTypeDownload &&
                        string.Equals(tid, transferId, StringComparison.Ordinal))
                    {
                        Assert.Equal(sourceBytes.Length, totalSize);
                        Assert.True(payloadLength <= chunkSize, $"Chunk exceeded 64KB: {payloadLength}");
                        receivedMs.Position = offset;
                        receivedMs.Write(payload, payloadOffset, payloadLength);
                        chunkCount++;

                        var ackPkt = AcessoRemotoProtocol.BuildBinaryFileAckPacket(
                            AcessoRemotoProtocol.FileSubTypeDownload,
                            userInputActive: false,
                            ackedOffset: offset + payloadLength,
                            rttMs: 25,
                            baselineRttMs: 20,
                            transferId: transferId);
                        await relayHostWs.SendAsync(ackPkt, WebSocketMessageType.Binary, true, cts.Token);

                        if (isLast)
                            sawLast = true;
                    }
                }
            }

            Assert.True(sawLast, "Expected final download chunk.");
            Assert.Equal(4, chunkCount);
            Assert.Equal(sourceBytes, receivedMs.ToArray());
        }
        finally
        {
            cts.Cancel();
            tcpListener.Stop();
            if (hostTask != null)
                await Task.WhenAny(hostTask, Task.Delay(1500));
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void Protocol_VideoSettingsAndTransferCancel_SerializeAndDeserialize()
    {
        var videoMsg = new AcessoRemotoMessage
        {
            Type = AcessoRemotoProtocol.TypeVideoSettings,
            QualityAuto = false,
            Quality = 90,
            Fps = 60
        };

        var videoJson = JsonSerializer.Serialize(videoMsg);
        Assert.Contains("\"type\":\"video_settings\"", videoJson, StringComparison.Ordinal);
        Assert.Contains("\"quality_auto\":false", videoJson, StringComparison.Ordinal);
        Assert.Contains("\"quality\":90", videoJson, StringComparison.Ordinal);
        Assert.Contains("\"fps\":60", videoJson, StringComparison.Ordinal);

        var parsedVideo = JsonSerializer.Deserialize<AcessoRemotoMessage>(videoJson);
        Assert.NotNull(parsedVideo);
        Assert.Equal(AcessoRemotoProtocol.TypeVideoSettings, parsedVideo!.Type);
        Assert.False(parsedVideo.QualityAuto);
        Assert.Equal(90, parsedVideo.Quality);
        Assert.Equal(60, parsedVideo.Fps);

        var cancelMsg = new AcessoRemotoMessage
        {
            Type = AcessoRemotoProtocol.TypeFsTransferCancel,
            TransferId = "tx-cancel-42",
            RemotePath = @"C:\Temp\arquivo.iso"
        };

        var cancelJson = JsonSerializer.Serialize(cancelMsg);
        Assert.Contains("\"type\":\"fs_transfer_cancel\"", cancelJson, StringComparison.Ordinal);
        var parsedCancel = JsonSerializer.Deserialize<AcessoRemotoMessage>(cancelJson);
        Assert.NotNull(parsedCancel);
        Assert.Equal("tx-cancel-42", parsedCancel!.TransferId);
        Assert.Equal(@"C:\Temp\arquivo.iso", parsedCancel.RemotePath);
    }

    [Fact]
    public void Protocol_TryPeekBinaryFileChunkTransferId_ExtractsIdWithoutPayloadCopy()
    {
        var payload = new byte[128];
        Random.Shared.NextBytes(payload);
        var pkt = AcessoRemotoProtocol.BuildBinaryFileChunkPacket(
            AcessoRemotoProtocol.FileSubTypeUpload,
            isLast: false,
            suppressList: false,
            autoExtract: false,
            offset: 0,
            totalSize: 1024,
            fileIndex: -1,
            transferId: "tx-peek-987",
            pathOrName: @"C:\Temp\demo.bin",
            payload: payload);

        Assert.True(AcessoRemotoProtocol.TryPeekBinaryFileChunkTransferId(pkt, out string tid));
        Assert.Equal("tx-peek-987", tid);

        Assert.False(AcessoRemotoProtocol.TryPeekBinaryFileChunkTransferId(ReadOnlySpan<byte>.Empty, out _));
        Assert.False(AcessoRemotoProtocol.TryPeekBinaryFileChunkTransferId(pkt.AsSpan(0, 10), out _));

        var noTidPkt = AcessoRemotoProtocol.BuildBinaryFileChunkPacket(
            AcessoRemotoProtocol.FileSubTypeUpload,
            isLast: true,
            suppressList: false,
            autoExtract: false,
            offset: 0,
            totalSize: 0,
            fileIndex: -1,
            transferId: null,
            pathOrName: @"C:\Temp\empty.bin",
            payload: ReadOnlySpan<byte>.Empty);
        Assert.False(AcessoRemotoProtocol.TryPeekBinaryFileChunkTransferId(noTidPkt, out _));
    }

    [Fact]
    public async Task ClipboardPullStream_FailWithError_DrainsBuffersImmediately_AndTrailingEmptyLastChunkCompletesNormally()
    {
        // 1. FailWithError drains buffered ArrayPool chunks immediately and throws IOException on Read
        using (var errStream = new RemoteClipboardPullStream(totalSize: 256 * 1024))
        {
            var chunk = new byte[64 * 1024];
            Assert.True(await errStream.PushChunkAsync(chunk, chunk.Length, isLast: false));
            Assert.Equal(1, errStream.BufferedChunkCount);

            Assert.False(errStream.PushChunk(ReadOnlySpan<byte>.Empty, chunk.Length, isLast: true, errorMessage: "disco remoto indisponível"));
            Assert.Equal(0, errStream.BufferedChunkCount);
            Assert.Throws<IOException>(() => errStream.Read(new byte[1024], 0, 1024));
        }

        // 2. Trailing 0-byte isLast chunk after consumer already read all totalSize bytes marks completed normally (no spurious cancel)
        int cancelCount = 0;
        var payload = new byte[32 * 1024];
        Random.Shared.NextBytes(payload);
        using (var okStream = new RemoteClipboardPullStream(
            totalSize: payload.Length,
            onCancelled: () => Interlocked.Increment(ref cancelCount)))
        {
            Assert.True(await okStream.PushChunkAsync(payload, payload.Length, isLast: false));
            var readBuf = new byte[payload.Length];
            int n = okStream.Read(readBuf, 0, readBuf.Length);
            Assert.Equal(payload.Length, n);

            Assert.True(await okStream.PushChunkAsync(ReadOnlyMemory<byte>.Empty, payload.Length, isLast: true));
            Assert.True(okStream.IsCompletedNormally);
        }

        Assert.Equal(0, cancelCount);
    }

    [Fact]
    public async Task FileSystem_WriteFileChunkAsync_CancelledOnLastChunk_DoesNotCommitFinalFileAndDeletesPart()
    {
        string finalFile = Path.Combine(Path.GetTempPath(), $"sistec_test_cancel_last_{Guid.NewGuid():N}.bin");
        string partFile = AcessoRemotoFileSystem.GetPartialFilePath(finalFile);
        try
        {
            var chunk1 = new byte[AcessoRemotoProtocol.DefaultFileChunkSize];
            Random.Shared.NextBytes(chunk1);

            await AcessoRemotoFileSystem.WriteFileChunkAsync(finalFile, 0, chunk1, isLast: false, totalSize: chunk1.Length * 2L);
            Assert.True(File.Exists(partFile));

            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                AcessoRemotoFileSystem.WriteFileChunkAsync(finalFile, chunk1.Length, chunk1, isLast: true, totalSize: chunk1.Length * 2L, cancelledCts.Token));

            AcessoRemotoFileSystem.AbortActiveUpload(finalFile);
            Assert.False(File.Exists(finalFile), "Cancelled upload must never commit final file.");
            Assert.False(File.Exists(partFile), "Cancelled upload must clean up .sistecpart.");
        }
        finally
        {
            AcessoRemotoFileSystem.AbortActiveUpload(finalFile);
            AcessoRemotoFileSystem.TryDeleteFileQuietly(finalFile);
        }
    }

    [Fact]
    public async Task FileSystem_PartialFile_RenamesOnlyOnLastChunk_AndDeletesOnAbortOrSessionClose()
    {
        string finalFile1 = Path.Combine(Path.GetTempPath(), $"sistec_test_part_ok_{Guid.NewGuid():N}.bin");
        string partFile1 = AcessoRemotoFileSystem.GetPartialFilePath(finalFile1);
        string finalFile2 = Path.Combine(Path.GetTempPath(), $"sistec_test_part_abort_{Guid.NewGuid():N}.bin");
        string partFile2 = AcessoRemotoFileSystem.GetPartialFilePath(finalFile2);
        string finalFile3 = Path.Combine(Path.GetTempPath(), $"sistec_test_part_closeall_{Guid.NewGuid():N}.bin");
        string partFile3 = AcessoRemotoFileSystem.GetPartialFilePath(finalFile3);

        try
        {
            var chunk1 = new byte[AcessoRemotoProtocol.DedicatedFileChunkSize];
            var chunk2 = new byte[4096];
            Random.Shared.NextBytes(chunk1);
            Random.Shared.NextBytes(chunk2);

            // 1. Mid-transfer writes only to .sistecpart, never to final filename
            await AcessoRemotoFileSystem.WriteFileChunkAsync(finalFile1, 0, chunk1, isLast: false, totalSize: chunk1.Length + chunk2.Length);
            Assert.True(File.Exists(partFile1), "Partial .sistecpart file must exist during transfer.");
            Assert.False(File.Exists(finalFile1), "Final file must not exist before isLast.");

            // Final chunk flushes, closes, and atomically renames .sistecpart -> final
            await AcessoRemotoFileSystem.WriteFileChunkAsync(finalFile1, chunk1.Length, chunk2, isLast: true, totalSize: chunk1.Length + chunk2.Length);
            Assert.False(File.Exists(partFile1), ".sistecpart file must be removed/renamed after isLast.");
            Assert.True(File.Exists(finalFile1), "Final file must exist after isLast.");

            // 2. AbortActiveUpload closes handle and deletes .sistecpart immediately
            await AcessoRemotoFileSystem.WriteFileChunkAsync(finalFile2, 0, chunk1, isLast: false, totalSize: chunk1.Length * 4L);
            Assert.True(File.Exists(partFile2));
            AcessoRemotoFileSystem.AbortActiveUpload(finalFile2);
            Assert.False(File.Exists(partFile2), "AbortActiveUpload must delete .sistecpart.");
            Assert.False(File.Exists(finalFile2));

            // 3. CloseAllActiveUploads(deletePartialFiles: true) deletes all in-progress .sistecpart files
            await AcessoRemotoFileSystem.WriteFileChunkAsync(finalFile3, 0, chunk1, isLast: false, totalSize: chunk1.Length * 4L);
            Assert.True(File.Exists(partFile3));
            AcessoRemotoFileSystem.CloseAllActiveUploads(deletePartialFiles: true);
            Assert.False(File.Exists(partFile3), "CloseAllActiveUploads must delete incomplete .sistecpart files.");
            Assert.False(File.Exists(finalFile3));
        }
        finally
        {
            AcessoRemotoFileSystem.AbortActiveUpload(finalFile1);
            AcessoRemotoFileSystem.AbortActiveUpload(finalFile2);
            AcessoRemotoFileSystem.AbortActiveUpload(finalFile3);
            AcessoRemotoFileSystem.TryDeleteFileQuietly(finalFile1);
            AcessoRemotoFileSystem.TryDeleteFileQuietly(finalFile2);
            AcessoRemotoFileSystem.TryDeleteFileQuietly(finalFile3);
        }
    }

    [Fact]
    public async Task ClipboardPullStream_ConsumerDrivenAck_AndCancelDrainsBuffersAndNotifies()
    {
        var ackedOffsets = new List<long>();
        int cancelCount = 0;

        using var pullStream = new RemoteClipboardPullStream(
            totalSize: 256 * 1024,
            onChunkConsumed: offset => ackedOffsets.Add(offset),
            onCancelled: () => Interlocked.Increment(ref cancelCount));

        var chunk1 = new byte[64 * 1024];
        var chunk2 = new byte[64 * 1024];
        Random.Shared.NextBytes(chunk1);
        Random.Shared.NextBytes(chunk2);

        // Pushing chunks must NOT fire ACK before consumer reads
        Assert.True(await pullStream.PushChunkAsync(chunk1, 64 * 1024, isLast: false));
        Assert.True(await pullStream.PushChunkAsync(chunk2, 128 * 1024, isLast: false));
        Assert.Empty(ackedOffsets);
        Assert.Equal(2, pullStream.BufferedChunkCount);

        // Reading first chunk fires ACK for chunk 1 only
        var readBuf = new byte[64 * 1024];
        int n = pullStream.Read(readBuf, 0, readBuf.Length);
        Assert.Equal(chunk1.Length, n);
        Assert.Equal(chunk1, readBuf);
        Assert.Single(ackedOffsets);
        Assert.Equal(64 * 1024, ackedOffsets[0]);
        Assert.Equal(1, pullStream.BufferedChunkCount);

        // Premature Dispose (simulating Windows Explorer Cancel) drains remaining buffers and triggers onCancelled once
        pullStream.Dispose();
        Assert.Equal(0, pullStream.BufferedChunkCount);
        Assert.Equal(1, cancelCount);
        Assert.False(await pullStream.PushChunkAsync(chunk2, 192 * 1024, isLast: false));
    }

    [Fact]
    public async Task ClipboardPullStream_NormalEofDispose_DoesNotTriggerCancelCallback()
    {
        int cancelCount = 0;
        var ackedOffsets = new List<long>();
        var payload = new byte[64 * 1024];
        Random.Shared.NextBytes(payload);

        using (var pullStream = new RemoteClipboardPullStream(
            totalSize: payload.Length,
            onChunkConsumed: offset => ackedOffsets.Add(offset),
            onCancelled: () => Interlocked.Increment(ref cancelCount)))
        {
            Assert.True(await pullStream.PushChunkAsync(payload, payload.Length, isLast: true));
            var readBuf = new byte[payload.Length];
            int n = pullStream.Read(readBuf, 0, readBuf.Length);
            Assert.Equal(payload.Length, n);
            Assert.Equal(payload, readBuf);
            Assert.True(pullStream.IsCompletedNormally);
        }

        Assert.Equal(0, cancelCount);
        Assert.Single(ackedOffsets);
        Assert.Equal(payload.Length, ackedOffsets[0]);
    }

    [Fact]
    public async Task FlowController_CancelTransfer_UnblocksWindowWaitImmediately()
    {
        var controller = new AcessoRemotoTransferFlowController
        {
            AckWaitTimeoutMs = 5000
        };
        const int chunk = AcessoRemotoProtocol.DedicatedFileChunkSize;
        using var scope = controller.BeginTransfer("tx-cancel-win", flowControlEnabled: true);

        var waitTask = controller.WaitForWindowSlotAsync(
            "tx-cancel-win",
            (long)AcessoRemotoTransferFlowController.InitialWindowChunks * chunk,
            usedFileChannel: true,
            CancellationToken.None,
            chunk);

        await Task.Delay(50);
        Assert.False(waitTask.IsCompleted);

        controller.CancelTransfer("tx-cancel-win");
        bool granted = await waitTask.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(granted);
    }

    [Fact]
    public async Task HostAgent_UploadCancel_DeletesPartialFile_AndDiscardsLateChunks()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        string tempFile = Path.Combine(Path.GetTempPath(), $"sistec_test_upload_cancel_{Guid.NewGuid():N}.bin");
        string partFile = AcessoRemotoFileSystem.GetPartialFilePath(tempFile);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? hostTask = null;

        try
        {
            var acceptHostTask = Task.Run(async () =>
            {
                var tcp = await tcpListener.AcceptTcpClientAsync(cts.Token);
                return await AcceptRawWebSocketAsync(tcp.GetStream(), cts.Token);
            }, cts.Token);

            var hostClientWs = new ClientWebSocket();
            await hostClientWs.ConnectAsync(new Uri(wsUrl), cts.Token);
            using var relayHostWs = await acceptHostTask;

            hostTask = Task.Run(() =>
                AcessoRemotoAgentService.RunAgentSessionForTestAsync(hostClientWs, "777888999", "secret", cts.Token));

            var techInfo = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeTechnicianInfo,
                technician_name = "Tester",
                supports_tiles = true,
                supports_binary_files = true,
                supports_file_flow_control = true
            }));
            await relayHostWs.SendAsync(techInfo, WebSocketMessageType.Text, true, cts.Token);

            var sessionStarted = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeSessionStarted,
                unattended = true,
                technician_name = "Tester",
                session_token = "tok-upload-cancel"
            }));
            await relayHostWs.SendAsync(sessionStarted, WebSocketMessageType.Text, true, cts.Token);

            // Send chunk 0 (not last)
            string transferId = "tx-up-cancel-1";
            var chunk0 = new byte[AcessoRemotoProtocol.DefaultFileChunkSize];
            Random.Shared.NextBytes(chunk0);
            var pkt0 = AcessoRemotoProtocol.BuildBinaryFileChunkPacket(
                AcessoRemotoProtocol.FileSubTypeUpload,
                isLast: false,
                suppressList: true,
                autoExtract: false,
                offset: 0,
                totalSize: chunk0.Length * 4L,
                fileIndex: -1,
                transferId: transferId,
                pathOrName: tempFile,
                payload: chunk0);
            await relayHostWs.SendAsync(pkt0, WebSocketMessageType.Binary, true, cts.Token);

            // Wait for ACK of chunk 0 so we know .sistecpart is written on disk
            var recvBuf = new byte[256 * 1024];
            bool sawChunk0Ack = false;
            while (!cts.IsCancellationRequested && !sawChunk0Ack)
            {
                var (msgType, payload) = await ReceiveFullMessageAsync(relayHostWs, recvBuf, cts.Token);
                if (msgType == WebSocketMessageType.Binary && payload.Length > 0 && payload[0] == AcessoRemotoProtocol.OpFileAck &&
                    AcessoRemotoProtocol.TryParseBinaryFileAckPacket(payload, out _, out _, out long acked, out _, out _, out string tid) &&
                    string.Equals(tid, transferId, StringComparison.Ordinal) && acked >= chunk0.Length)
                {
                    sawChunk0Ack = true;
                }
            }

            Assert.True(File.Exists(partFile), "Partial .sistecpart must exist after chunk 0.");
            Assert.False(File.Exists(tempFile), "Final file must not exist before isLast.");

            // Cancel transfer
            var cancelMsg = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeFsTransferCancel,
                transfer_id = transferId,
                remote_path = tempFile
            }));
            await relayHostWs.SendAsync(cancelMsg, WebSocketMessageType.Text, true, cts.Token);

            // Send a late chunk 1 + ping barrier
            var pkt1 = AcessoRemotoProtocol.BuildBinaryFileChunkPacket(
                AcessoRemotoProtocol.FileSubTypeUpload,
                isLast: true,
                suppressList: true,
                autoExtract: false,
                offset: chunk0.Length,
                totalSize: chunk0.Length * 2L,
                fileIndex: -1,
                transferId: transferId,
                pathOrName: tempFile,
                payload: chunk0);
            await relayHostWs.SendAsync(pkt1, WebSocketMessageType.Binary, true, cts.Token);

            long pingTs = 1122334455L;
            var pingPkt = new byte[9];
            pingPkt[0] = AcessoRemotoProtocol.OpPing;
            BinaryPrimitives.WriteInt64BigEndian(pingPkt.AsSpan(1, 8), pingTs);
            await relayHostWs.SendAsync(pingPkt, WebSocketMessageType.Binary, true, cts.Token);

            bool sawPong = false;
            while (!cts.IsCancellationRequested && !sawPong)
            {
                var (msgType, payload) = await ReceiveFullMessageAsync(relayHostWs, recvBuf, cts.Token);
                if (msgType == WebSocketMessageType.Binary && payload.Length >= 9 && payload[0] == AcessoRemotoProtocol.OpPong &&
                    BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(1, 8)) == pingTs)
                {
                    sawPong = true;
                }
            }

            Assert.True(sawPong, "Session must stay alive and echo OpPong after transfer cancel.");
            await Task.Delay(100, cts.Token);
            Assert.False(File.Exists(partFile), "Cancelled transfer must delete .sistecpart and discard late chunks.");
            Assert.False(File.Exists(tempFile), "Cancelled transfer must not produce final file.");
        }
        finally
        {
            cts.Cancel();
            tcpListener.Stop();
            if (hostTask != null)
                await Task.WhenAny(hostTask, Task.Delay(1500));
            AcessoRemotoFileSystem.AbortActiveUpload(tempFile);
            AcessoRemotoFileSystem.TryDeleteFileQuietly(tempFile);
        }
    }

    [Fact]
    public async Task HostAgent_DownloadCancel_StopsTransferWithoutDroppingSession()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        string tempFile = Path.Combine(Path.GetTempPath(), $"sistec_test_dl_cancel_{Guid.NewGuid():N}.bin");
        const int chunkSize = AcessoRemotoProtocol.DefaultFileChunkSize;
        var sourceBytes = new byte[chunkSize * 20]; // 20 chunks = 1.25 MB
        Random.Shared.NextBytes(sourceBytes);
        await File.WriteAllBytesAsync(tempFile, sourceBytes);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? hostTask = null;

        try
        {
            var acceptHostTask = Task.Run(async () =>
            {
                var tcp = await tcpListener.AcceptTcpClientAsync(cts.Token);
                return await AcceptRawWebSocketAsync(tcp.GetStream(), cts.Token);
            }, cts.Token);

            var hostClientWs = new ClientWebSocket();
            await hostClientWs.ConnectAsync(new Uri(wsUrl), cts.Token);
            using var relayHostWs = await acceptHostTask;

            hostTask = Task.Run(() =>
                AcessoRemotoAgentService.RunAgentSessionForTestAsync(hostClientWs, "555666777", "secret", cts.Token));

            var techInfo = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeTechnicianInfo,
                technician_name = "Tester",
                supports_tiles = true,
                supports_binary_files = true,
                supports_file_flow_control = true
            }));
            await relayHostWs.SendAsync(techInfo, WebSocketMessageType.Text, true, cts.Token);

            var sessionStarted = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeSessionStarted,
                unattended = true,
                technician_name = "Tester",
                session_token = "tok-dl-cancel"
            }));
            await relayHostWs.SendAsync(sessionStarted, WebSocketMessageType.Text, true, cts.Token);

            string transferId = "tx-dl-cancel-1";
            var dlStart = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeFsDownloadStart,
                remote_path = tempFile,
                transfer_id = transferId
            }));
            await relayHostWs.SendAsync(dlStart, WebSocketMessageType.Text, true, cts.Token);

            // Receive first chunk, then immediately cancel without ACKing further
            var recvBuf = new byte[256 * 1024];
            int receivedChunks = 0;
            bool sawLast = false;
            bool sentCancel = false;
            long pingTs = 9988776655L;
            bool sawPongAfterCancel = false;

            while (!cts.IsCancellationRequested && !sawPongAfterCancel)
            {
                var (msgType, payload) = await ReceiveFullMessageAsync(relayHostWs, recvBuf, cts.Token);
                if (msgType == WebSocketMessageType.Close)
                    break;

                if (msgType == WebSocketMessageType.Binary && payload.Length > 0)
                {
                    if (payload[0] == AcessoRemotoProtocol.OpFileChunk &&
                        AcessoRemotoProtocol.TryParseBinaryFileChunkPacket(
                            payload, out byte subType, out bool isLast, out _, out _, out _, out _, out _, out string tid, out _, out _) &&
                        subType == AcessoRemotoProtocol.FileSubTypeDownload &&
                        string.Equals(tid, transferId, StringComparison.Ordinal))
                    {
                        receivedChunks++;
                        if (isLast)
                            sawLast = true;

                        if (!sentCancel)
                        {
                            sentCancel = true;
                            var cancelMsg = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                            {
                                type = AcessoRemotoProtocol.TypeFsTransferCancel,
                                transfer_id = transferId
                            }));
                            await relayHostWs.SendAsync(cancelMsg, WebSocketMessageType.Text, true, cts.Token);

                            var pingPkt = new byte[9];
                            pingPkt[0] = AcessoRemotoProtocol.OpPing;
                            BinaryPrimitives.WriteInt64BigEndian(pingPkt.AsSpan(1, 8), pingTs);
                            await relayHostWs.SendAsync(pingPkt, WebSocketMessageType.Binary, true, cts.Token);
                        }
                    }
                    else if (payload[0] == AcessoRemotoProtocol.OpPong && payload.Length >= 9 &&
                             BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(1, 8)) == pingTs)
                    {
                        sawPongAfterCancel = true;
                    }
                }
            }

            Assert.True(sentCancel, "Expected at least one chunk before cancel.");
            Assert.True(sawPongAfterCancel, "Session must stay open after cancelling download.");
            Assert.False(sawLast, "Host must stop sending before completing all 20 chunks.");
            Assert.True(receivedChunks < 5, $"Expected Host to stop promptly after cancel, received {receivedChunks} chunks.");
        }
        finally
        {
            cts.Cancel();
            tcpListener.Stop();
            if (hostTask != null)
                await Task.WhenAny(hostTask, Task.Delay(1500));
            AcessoRemotoFileSystem.TryDeleteFileQuietly(tempFile);
        }
    }

    [Fact]
    public async Task ClipboardPullStream_IdleWatchdog_AutoCancelsAndDrainsBuffers_WhenConsumerStopsReading()
    {
        var cancelledTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int cancelCount = 0;

        using var pullStream = new RemoteClipboardPullStream(
            totalSize: 512 * 1024,
            onCancelled: () =>
            {
                Interlocked.Increment(ref cancelCount);
                cancelledTcs.TrySetResult(true);
            },
            idleAutoCancelMs: 250);

        var chunk = new byte[64 * 1024];
        Random.Shared.NextBytes(chunk);
        Assert.True(await pullStream.PushChunkAsync(chunk, 64 * 1024, isLast: false));
        Assert.True(await pullStream.PushChunkAsync(chunk, 128 * 1024, isLast: false));
        Assert.Equal(2, pullStream.BufferedChunkCount);

        bool autoCancelled = await cancelledTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(autoCancelled);
        Assert.Equal(1, cancelCount);
        Assert.True(pullStream.IsCancelled);
        Assert.Equal(0, pullStream.BufferedChunkCount);
        Assert.False(await pullStream.PushChunkAsync(chunk, 192 * 1024, isLast: false));
    }

    [Fact]
    public async Task ClipboardPullStream_IdleWatchdog_CancelsAndDrains_EvenAfterIsLastReceivedWithoutRead()
    {
        var cancelledTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int cancelCount = 0;

        using var pullStream = new RemoteClipboardPullStream(
            totalSize: 64 * 1024,
            onCancelled: () =>
            {
                Interlocked.Increment(ref cancelCount);
                cancelledTcs.TrySetResult(true);
            },
            idleAutoCancelMs: 250);

        var chunk = new byte[64 * 1024];
        Random.Shared.NextBytes(chunk);
        // Producer sends final chunk (isLast=true), but consumer never reads it (e.g. cancelled before EOF)
        Assert.True(await pullStream.PushChunkAsync(chunk, chunk.Length, isLast: true));
        Assert.Equal(1, pullStream.BufferedChunkCount);
        Assert.False(pullStream.IsCompletedNormally);

        bool autoCancelled = await cancelledTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(autoCancelled);
        Assert.Equal(1, cancelCount);
        Assert.True(pullStream.IsCancelled);
        Assert.Equal(0, pullStream.BufferedChunkCount);
    }

    [Fact]
    public async Task FlowController_WaitForWindowSlot_ReturnsFalse_WhenTransferAlreadyCancelledBeforeWait()
    {
        var controller = new AcessoRemotoTransferFlowController
        {
            AckWaitTimeoutMs = 1000
        };
        const int chunk = AcessoRemotoProtocol.DedicatedFileChunkSize;
        using var scope = controller.BeginTransfer("tx-precancel", flowControlEnabled: true);

        controller.CancelTransfer("tx-precancel");

        bool granted = await controller.WaitForWindowSlotAsync(
            "tx-precancel",
            chunk,
            usedFileChannel: true,
            CancellationToken.None,
            chunk);
        Assert.False(granted);
        Assert.True(controller.IsTransferClosedOrTimedOut("tx-precancel"));
    }

    [Fact]
    public async Task FlowController_ConsecutiveAckTimeouts_ClosesWindow_AndResetsOnProgress()
    {
        var controller = new AcessoRemotoTransferFlowController
        {
            AckWaitTimeoutMs = 100,
            MaxConsecutiveAckTimeouts = 3
        };

        const int chunk = AcessoRemotoProtocol.DefaultFileChunkSize;
        using var scope = controller.BeginTransfer("tx-stall", flowControlEnabled: true);

        // Two timeouts do not close the transfer yet
        Assert.False(await controller.WaitForWindowSlotAsync("tx-stall", 4L * chunk, usedFileChannel: true, CancellationToken.None, chunk));
        Assert.False(controller.IsTransferClosedOrTimedOut("tx-stall"));
        Assert.False(await controller.WaitForWindowSlotAsync("tx-stall", 4L * chunk, usedFileChannel: true, CancellationToken.None, chunk));
        Assert.False(controller.IsTransferClosedOrTimedOut("tx-stall"));

        // Advancing ACK resets consecutive timeout counter
        controller.OnAckReceived("tx-stall", chunk);
        Assert.False(await controller.WaitForWindowSlotAsync("tx-stall", 5L * chunk, usedFileChannel: true, CancellationToken.None, chunk));
        Assert.False(controller.IsTransferClosedOrTimedOut("tx-stall"));
        Assert.False(await controller.WaitForWindowSlotAsync("tx-stall", 5L * chunk, usedFileChannel: true, CancellationToken.None, chunk));
        Assert.False(controller.IsTransferClosedOrTimedOut("tx-stall"));

        // Third consecutive timeout closes the transfer window cleanly
        Assert.False(await controller.WaitForWindowSlotAsync("tx-stall", 5L * chunk, usedFileChannel: true, CancellationToken.None, chunk));
        Assert.True(controller.IsTransferClosedOrTimedOut("tx-stall"));
    }

    [Fact]
    public void Protocol_ComputeManualVideoScaleFactor_AndStatusRoundTrip()
    {
        Assert.Equal(0.70f, AcessoRemotoProtocol.ComputeManualVideoScaleFactor(25), 3);
        Assert.Equal(0.85f, AcessoRemotoProtocol.ComputeManualVideoScaleFactor(45), 3);
        Assert.Equal(1.00f, AcessoRemotoProtocol.ComputeManualVideoScaleFactor(65), 3);
        Assert.Equal(1.00f, AcessoRemotoProtocol.ComputeManualVideoScaleFactor(95), 3);
        Assert.Equal(0.50f, AcessoRemotoProtocol.ComputeManualVideoScaleFactor(80, 0.20f), 3);
        Assert.Equal(1.00f, AcessoRemotoProtocol.ComputeManualVideoScaleFactor(25, 1.50f), 3);

        var status = new AcessoRemotoMessage
        {
            Type = AcessoRemotoProtocol.TypeVideoSettingsStatus,
            QualityAuto = false,
            Quality = 25,
            Fps = 45,
            ScaleFactor = 0.70f,
            SupportsVideoSettings = true,
        };
        var json = JsonSerializer.Serialize(status);
        Assert.Contains("\"type\":\"video_settings_status\"", json, StringComparison.Ordinal);
        Assert.Contains("\"scale_factor\":", json, StringComparison.Ordinal);
        Assert.Contains("\"supports_video_settings\":true", json, StringComparison.Ordinal);

        var parsed = JsonSerializer.Deserialize<AcessoRemotoMessage>(json);
        Assert.NotNull(parsed);
        Assert.Equal(AcessoRemotoProtocol.TypeVideoSettingsStatus, parsed!.Type);
        Assert.Equal(25, parsed.Quality);
        Assert.Equal(45, parsed.Fps);
        Assert.Equal(0.70f, parsed.ScaleFactor!.Value, 3);
        Assert.True(parsed.SupportsVideoSettings);
    }

    [Fact]
    public async Task HostAgent_VideoSettings_AdvertisesSupportAndRepliesWithAppliedStatus()
    {
        var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUrl = $"ws://127.0.0.1:{port}/remoto-ws";

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Task? hostTask = null;

        try
        {
            var acceptHostTask = Task.Run(async () =>
            {
                var tcp = await tcpListener.AcceptTcpClientAsync(cts.Token);
                return await AcceptRawWebSocketAsync(tcp.GetStream(), cts.Token);
            }, cts.Token);

            var hostClientWs = new ClientWebSocket();
            await hostClientWs.ConnectAsync(new Uri(wsUrl), cts.Token);
            using var relayHostWs = await acceptHostTask;

            hostTask = Task.Run(() =>
                AcessoRemotoAgentService.RunAgentSessionForTestAsync(hostClientWs, "612613614", "secret", cts.Token));

            var techInfo = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeTechnicianInfo,
                technician_name = "Tester",
                supports_tiles = true,
                supports_binary_files = true,
                supports_file_flow_control = true
            }));
            await relayHostWs.SendAsync(techInfo, WebSocketMessageType.Text, true, cts.Token);

            var sessionStarted = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                type = AcessoRemotoProtocol.TypeSessionStarted,
                unattended = true,
                technician_name = "Tester",
                session_token = "tok-video-test"
            }));
            await relayHostWs.SendAsync(sessionStarted, WebSocketMessageType.Text, true, cts.Token);

            var recvBuf = new byte[256 * 1024];
            bool sawSupportsVideoSettings = false;
            bool sentVideoSettings = false;
            bool sawVideoStatus = false;

            while (!cts.IsCancellationRequested && !sawVideoStatus)
            {
                var (msgType, payload) = await ReceiveFullMessageAsync(relayHostWs, recvBuf, cts.Token);
                if (msgType == WebSocketMessageType.Close)
                    break;

                if (msgType == WebSocketMessageType.Text && payload.Length > 0)
                {
                    using var doc = JsonDocument.Parse(payload);
                    if (!doc.RootElement.TryGetProperty("type", out var tProp))
                        continue;

                    var t = tProp.GetString();
                    if (string.Equals(t, AcessoRemotoProtocol.TypeMonitorsList, StringComparison.Ordinal))
                    {
                        if (doc.RootElement.TryGetProperty("supports_video_settings", out var svs) &&
                            svs.ValueKind == JsonValueKind.True)
                        {
                            sawSupportsVideoSettings = true;
                        }

                        if (!sentVideoSettings)
                        {
                            sentVideoSettings = true;
                            var videoCmd = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                            {
                                type = AcessoRemotoProtocol.TypeVideoSettings,
                                quality_auto = false,
                                quality = 25,
                                fps = 45,
                                scale_factor = 0.70f
                            }));
                            await relayHostWs.SendAsync(videoCmd, WebSocketMessageType.Text, true, cts.Token);
                        }
                    }
                    else if (string.Equals(t, AcessoRemotoProtocol.TypeVideoSettingsStatus, StringComparison.Ordinal))
                    {
                        Assert.False(doc.RootElement.GetProperty("quality_auto").GetBoolean());
                        Assert.Equal(25, doc.RootElement.GetProperty("quality").GetInt32());
                        Assert.Equal(45, doc.RootElement.GetProperty("fps").GetInt32());
                        Assert.Equal(0.70f, doc.RootElement.GetProperty("scale_factor").GetSingle(), 3);
                        sawVideoStatus = true;
                    }
                }
            }

            Assert.True(sawSupportsVideoSettings, "Host must advertise supports_video_settings in monitors_list.");
            Assert.True(sawVideoStatus, "Host must echo applied video settings via video_settings_status.");
        }
        finally
        {
            cts.Cancel();
            tcpListener.Stop();
            if (hostTask != null)
                await Task.WhenAny(hostTask, Task.Delay(1500));
        }
    }

    [Fact]
    public void FileSystem_ExtractZipSafe_UsesPartialFilesAndLeavesNoSistecPart()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"sistec_zip_test_{Guid.NewGuid():N}");
        string srcDir = Path.Combine(tempRoot, "src");
        string dstDir = Path.Combine(tempRoot, "dst");
        string zipPath = Path.Combine(tempRoot, "sample.zip");
        try
        {
            Directory.CreateDirectory(srcDir);
            var payload = new byte[4096];
            Random.Shared.NextBytes(payload);
            File.WriteAllBytes(Path.Combine(srcDir, "image.iso"), payload);
            System.IO.Compression.ZipFile.CreateFromDirectory(srcDir, zipPath);

            AcessoRemotoFileSystem.ExtractZipSafe(zipPath, dstDir);

            string extracted = Path.Combine(dstDir, "image.iso");
            Assert.True(File.Exists(extracted));
            Assert.Equal(payload, File.ReadAllBytes(extracted));
            Assert.Empty(Directory.GetFiles(dstDir, $"*{AcessoRemotoFileSystem.PartialFileExtension}", SearchOption.AllDirectories));
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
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
