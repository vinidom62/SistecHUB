using System.Buffers;
using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using SistecHub.Core;

namespace SistecHub.Modulos.AcessoRemoto;

/// <summary>
/// Processo auxiliar em execução como LocalSystem na sessão interativa ativa (consola/RDP),
/// permitindo capturar e controlar o Secure Desktop (winsta0\Winlogon — UAC, Tela de Bloqueio, Ctrl+Alt+Del),
/// janelas elevadas (UIPI bypass) e mantendo o agente de acesso remoto online desde o arranque do Windows
/// (antes mesmo do login do utilizador ou quando o aplicativo da sessão do utilizador não está aberto).
/// </summary>
internal static class AcessoRemotoSystemHelper
{
    public const string PipeName = "SistecHub.Remoto.SystemHelper";
    const string HelperMutexName = @"Local\SistecHub.Remoto.SystemHelper.Instance";
    const string GlobalHelperMutexName = @"Global\SistecHub.Remoto.SystemHelper.Instance";

    internal static string ActivePipeName { get; set; } = PipeName;
    internal static string ActiveLocalMutexName { get; set; } = HelperMutexName;
    internal static string ActiveGlobalMutexName { get; set; } = GlobalHelperMutexName;

    const byte CmdCaptureFrame = 0x01;
    const byte CmdSendInput = 0x02;
    const byte CmdBlockInput = 0x03;
    const byte CmdSendSas = 0x04;
    const byte CmdYieldAgent = 0x05;
    const byte CmdDisconnectSession = 0x06;
    const byte CmdBlockInputV2 = 0x07;

    static readonly object CaptureClientLock = new();
    static readonly object InputClientLock = new();
    static readonly object BlockInputClientLock = new();
    static NamedPipeClientStream? _captureClientPipe;
    static NamedPipeClientStream? _inputClientPipe;
    static NamedPipeClientStream? _blockInputClientPipe;
    static long _yieldCooldownUntilTick;
    static long _lastYieldPipeQueryTick;

    public static bool IsRunningAsSystemHelper { get; private set; }

    public static void RunServer()
    {
        IsRunningAsSystemHelper = true;
        AppDebugLog.InstallGlobalHandlers();

        var pipeOverride = Environment.GetEnvironmentVariable("SISTECHUB_HELPER_PIPE_OVERRIDE");
        if (!string.IsNullOrWhiteSpace(pipeOverride))
        {
            ActivePipeName = pipeOverride.Trim();
            ActiveLocalMutexName = @"Local\" + ActivePipeName + ".Instance";
            ActiveGlobalMutexName = @"Global\" + ActivePipeName + ".Instance";
        }

        using var globalMutex = RemotoSasCoordinator.CreateWorldAccessibleMutex(
            ActiveGlobalMutexName,
            initiallyOwned: true,
            out bool createdGlobal);
        if (globalMutex is not null && !createdGlobal)
            return;

        using var localMutex = new Mutex(true, ActiveLocalMutexName, out bool createdLocal);
        if (!createdLocal)
            return;

        using var pidMarkerGlobal = TryCreatePidMarkerMutex(Environment.ProcessId, global: true);
        using var pidMarkerLocal = TryCreatePidMarkerMutex(Environment.ProcessId, global: false);

        var agentCoordinatorThread = new Thread(StandbyAgentCoordinatorLoop)
        {
            IsBackground = true,
            Name = "RemotoSystemHelperAgentCoordinator",
        };
        agentCoordinatorThread.Start();

        var worker = new Thread(() => ServerLoop(CancellationToken.None))
        {
            IsBackground = false,
            Name = "RemotoSystemHelperDesktopThread",
        };
        worker.Start();
        worker.Join();
    }

    static void StandbyAgentCoordinatorLoop()
    {
        // Pequeno atraso inicial para evitar conexão duplicada caso o SistecHub do utilizador esteja a iniciar em simultâneo.
        Thread.Sleep(1500);

        while (true)
        {
            try
            {
                var settings = AppSettingsStore.Load();
                if (settings.RemotoBloqueado)
                {
                    if (AcessoRemotoAgentService.IsRunning)
                        AcessoRemotoAgentService.Stop();

                    Thread.Sleep(2000);
                    continue;
                }

                bool userAgentActive = RemotoSasCoordinator.IsUserAgentActiveOnMachine();
                long nowTicks = Environment.TickCount64;
                bool inYieldCooldown = nowTicks < Volatile.Read(ref _yieldCooldownUntilTick);

                if (userAgentActive || inYieldCooldown)
                {
                    if (AcessoRemotoAgentService.IsRunning)
                    {
                        var snap = AcessoRemotoAgentService.GetSnapshot();
                        if (!snap.IsSessionActive)
                        {
                            // Cede a ligação do relay ao processo da sessão do utilizador.
                            AcessoRemotoAgentService.StopAndWait(TimeSpan.FromMilliseconds(1500));
                        }
                        else if (!userAgentActive)
                        {
                            // A sessão estava ativa no helper e o aplicativo do utilizador fechou ou fez logoff.
                            // Se já passaram > 6s sem o processo do utilizador consultar via CmdYieldAgent,
                            // encerra a sessão remota que ficou órfã da UI do utilizador para evitar controle oculto.
                            long lastPipeQuery = Volatile.Read(ref _lastYieldPipeQueryTick);
                            if (lastPipeQuery > 0 && nowTicks - lastPipeQuery > 6_000)
                            {
                                Volatile.Write(ref _lastYieldPipeQueryTick, 0);
                                AcessoRemotoAgentService.DisconnectActiveSession();
                            }
                        }
                    }
                }
                else
                {
                    if (Volatile.Read(ref _lastYieldPipeQueryTick) > 0 && AcessoRemotoAgentService.IsRunning)
                    {
                        Volatile.Write(ref _lastYieldPipeQueryTick, 0);
                        if (AcessoRemotoAgentService.GetSnapshot().IsSessionActive)
                        {
                            // O aplicativo do utilizador que espelhava a sessão encerrou: finaliza a sessão ativa
                            // para não manter transmissão silenciosa sem banner/aviso após o utilizador fechar o app.
                            AcessoRemotoAgentService.DisconnectActiveSession();
                        }
                    }

                    // Nenhum agente na sessão do utilizador (ex.: máquina no ecrã de login do Windows após ligar,
                    // ou utilizador fez logoff). Se existe um utilizador interativo logado com shell (explorer.exe),
                    // mas o SistecHub do utilizador não está ativo (foi fechado pelo utilizador ou crashou),
                    // o helper NÃO deve registar o host em segundo plano, exceto quando o computador possuir
                    // senha de acesso não supervisionado configurada.
                    bool hasLoggedOnInteractiveUser = InteractiveUserAppLauncher.HasActiveInteractiveUserSessionWithShell();
                    bool hasUnattendedPassword = !string.IsNullOrWhiteSpace(settings.RemotoUnattendedPassword);
                    bool shouldRunStandbyHelperAgent = !hasLoggedOnInteractiveUser || hasUnattendedPassword;

                    if (shouldRunStandbyHelperAgent)
                    {
                        if (!AcessoRemotoAgentService.IsRunning)
                        {
                            AcessoRemotoAgentService.Start();
                        }
                    }
                    else
                    {
                        if (AcessoRemotoAgentService.IsRunning)
                        {
                            AcessoRemotoAgentService.StopAndWait(TimeSpan.FromMilliseconds(1500));
                        }
                    }
                }
            }
            catch
            {
                // Ignora falhas transitórias no loop de coordenação.
            }

            Thread.Sleep(2000);
        }
    }

    static Mutex? TryCreatePidMarkerMutex(int pid, bool global) =>
        RemotoSasCoordinator.CreateWorldAccessibleMutex(
            RemotoSasCoordinator.GetHelperPidMutexName(pid, global),
            initiallyOwned: true,
            out _);

    internal static void ServerLoop(CancellationToken ct = default)
    {
        using var capturer = new AcessoRemotoScreenCapturer(0, 70);
        int lastRefreshedMonitor = -999;
        var monitorLock = new object();

        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateSecurePipeServer();
                using var cancelReg = ct.CanBeCanceled
                    ? ct.Register(() => { try { server?.Dispose(); } catch { } })
                    : default;
                server.WaitForConnection();

                var accepted = server;
                server = null;
                var clientThread = new Thread(() =>
                {
                    try
                    {
                        HandleClientConnection(accepted, capturer, monitorLock, ref lastRefreshedMonitor);
                    }
                    catch
                    {
                    }
                    finally
                    {
                        try { accepted.Dispose(); } catch { }
                    }
                })
                {
                    IsBackground = true,
                    Name = "RemotoSystemHelperPipeClient",
                };
                clientThread.Start();
            }
            catch
            {
                if (server is not null)
                {
                    try { server.Dispose(); } catch { }
                }
                if (ct.IsCancellationRequested)
                    break;
                Thread.Sleep(150);
            }
        }
    }

    internal static NamedPipeServerStream CreateSecurePipeServer()
    {
        try
        {
            var security = new PipeSecurity();
            using var currentIdentity = WindowsIdentity.GetCurrent();
            if (currentIdentity.User is not null)
            {
                security.AddAccessRule(new PipeAccessRule(
                    currentIdentity.User,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
                AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
                AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl,
                AccessControlType.Allow));

            return NamedPipeServerStreamAcl.Create(
                ActivePipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.None,
                inBufferSize: 64 * 1024,
                outBufferSize: 512 * 1024,
                security);
        }
        catch (Exception ex)
        {
            AppDebugLog.LogException("RemotoHelper", ex, "Falha ao criar pipe com ACL; recorrendo a pipe padrão");
            return new NamedPipeServerStream(
                ActivePipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.None);
        }
    }

    static void HandleClientConnection(
        NamedPipeServerStream stream,
        AcessoRemotoScreenCapturer capturer,
        object monitorLock,
        ref int lastRefreshedMonitor)
    {
        Span<byte> cmdBuf = stackalloc byte[1];
        Span<byte> headerBuf = stackalloc byte[36];
        bool isFirstCaptureOnConnection = true;
        bool blockedByThisClient = false;

        try
        {
            while (stream.IsConnected)
            {
            if (!TryReadExact(stream, cmdBuf))
                break;

            byte cmd = cmdBuf[0];
            switch (cmd)
            {
                case CmdCaptureFrame:
                {
                    var reqSpan = headerBuf[..8];
                    if (!TryReadExact(stream, reqSpan))
                        return;

                    int selectedMonitor = BinaryPrimitives.ReadInt32LittleEndian(reqSpan[..4]);
                    int rawQuality = BinaryPrimitives.ReadInt32LittleEndian(reqSpan[4..8]);
                    bool forceKeyFrame = isFirstCaptureOnConnection || (rawQuality & 0x10000) != 0;
                    int quality = rawQuality & 0xFFFF;
                    int encodedScalePct = (rawQuality >> 17) & 0x7F;
                    float helperScaleFactor = encodedScalePct is >= 50 and < 100
                        ? encodedScalePct / 100.0f
                        : 1.0f;
                    isFirstCaptureOnConnection = false;

                    AcessoRemotoScreenCapturer.AttachToInteractiveDesktop();
                    if (selectedMonitor != Volatile.Read(ref lastRefreshedMonitor))
                    {
                        lock (monitorLock)
                        {
                            if (selectedMonitor != lastRefreshedMonitor)
                            {
                                capturer.RefreshMonitors();
                                capturer.SetSelectedMonitor(selectedMonitor);
                                Volatile.Write(ref lastRefreshedMonitor, selectedMonitor);
                            }
                        }
                    }
                    capturer.SetQuality(quality);

                    bool captured = capturer.TryCaptureFrame(
                        out var frameSegment,
                        out _,
                        out _,
                        out bool isStaticUnchanged,
                        forceKeyFrame: forceKeyFrame,
                        scaleFactor: helperScaleFactor);
                    var (ax, ay, aw, ah) = capturer.GetActiveBounds();

                    if (captured && frameSegment.Count > 0)
                    {
                        AcessoRemotoCursorHelper.TryGetCurrentState(ax, ay, aw, ah, AcessoRemotoClientPriorityMonitor.IsClientActive, out var curState);
                        var curPacket = AcessoRemotoCursorHelper.CreatePacket(curState);

                        var respHeader = headerBuf[..32];
                        respHeader[0] = 1;
                        BinaryPrimitives.WriteInt32LittleEndian(respHeader[1..5], ax);
                        BinaryPrimitives.WriteInt32LittleEndian(respHeader[5..9], ay);
                        BinaryPrimitives.WriteInt32LittleEndian(respHeader[9..13], aw);
                        BinaryPrimitives.WriteInt32LittleEndian(respHeader[13..17], ah);
                        BinaryPrimitives.WriteInt32LittleEndian(respHeader[17..21], frameSegment.Count);
                        curPacket.CopyTo(respHeader.Slice(21, 11));
                        stream.Write(respHeader);
                        stream.Write(frameSegment.AsSpan());
                    }
                    else if (isStaticUnchanged)
                    {
                        AcessoRemotoCursorHelper.TryGetCurrentState(ax, ay, aw, ah, AcessoRemotoClientPriorityMonitor.IsClientActive, out var curState);
                        var curPacket = AcessoRemotoCursorHelper.CreatePacket(curState);

                        var staticResp = headerBuf[..12];
                        staticResp[0] = 2; // Tela estática (sem alterações)
                        curPacket.CopyTo(staticResp.Slice(1, 11));
                        stream.Write(staticResp);
                    }
                    else
                    {
                        cmdBuf[0] = 0;
                        stream.Write(cmdBuf);
                    }
                    stream.Flush();
                    break;
                }

                case CmdSendInput:
                {
                    var reqSpan = headerBuf[..20];
                    if (!TryReadExact(stream, reqSpan))
                        return;

                    int ax = BinaryPrimitives.ReadInt32LittleEndian(reqSpan[..4]);
                    int ay = BinaryPrimitives.ReadInt32LittleEndian(reqSpan[4..8]);
                    int aw = BinaryPrimitives.ReadInt32LittleEndian(reqSpan[8..12]);
                    int ah = BinaryPrimitives.ReadInt32LittleEndian(reqSpan[12..16]);
                    int len = BinaryPrimitives.ReadInt32LittleEndian(reqSpan[16..20]);

                    if (len <= 0 || len > 4096)
                        return;

                    byte[] packetBuf = ArrayPool<byte>.Shared.Rent(len);
                    try
                    {
                        var packetSpan = packetBuf.AsSpan(0, len);
                        if (!TryReadExact(stream, packetSpan))
                            return;

                        AcessoRemotoInputHandler.HandleInputPacketDirect(packetSpan, ax, ay, aw, ah);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(packetBuf);
                    }

                    // Amostra o cursor atualizado após o input processado no helper
                    AcessoRemotoCursorHelper.TryGetCurrentState(ax, ay, aw, ah, AcessoRemotoClientPriorityMonitor.IsClientActive, out var curState);
                    var curPacket = AcessoRemotoCursorHelper.CreatePacket(curState);

                    Span<byte> resp = stackalloc byte[12];
                    resp[0] = 1;
                    curPacket.CopyTo(resp[1..12]);
                    stream.Write(resp);
                    stream.Flush();
                    break;
                }

                case CmdBlockInput:
                {
                    if (!TryReadExact(stream, cmdBuf))
                        return;

                    bool block = cmdBuf[0] != 0;
                    var (ok, _) = AcessoRemotoInputHandler.BlockUserInputDirect(block);
                    if (ok)
                        blockedByThisClient = block;
                    cmdBuf[0] = ok ? (byte)1 : (byte)0;
                    stream.Write(cmdBuf);
                    stream.Flush();
                    break;
                }

                case CmdBlockInputV2:
                {
                    if (!TryReadExact(stream, cmdBuf))
                        return;

                    bool block = cmdBuf[0] != 0;
                    var (ok, errMsg) = AcessoRemotoInputHandler.BlockUserInputDirect(block);
                    if (ok)
                        blockedByThisClient = block;

                    var errBytes = !ok && !string.IsNullOrEmpty(errMsg)
                        ? Encoding.UTF8.GetBytes(errMsg)
                        : Array.Empty<byte>();
                    Span<byte> respMeta = stackalloc byte[5];
                    respMeta[0] = ok ? (byte)1 : (byte)0;
                    BinaryPrimitives.WriteInt32LittleEndian(respMeta[1..5], errBytes.Length);
                    stream.Write(respMeta);
                    if (errBytes.Length > 0)
                        stream.Write(errBytes);
                    stream.Flush();
                    break;
                }

                case CmdSendSas:
                {
                    RemotoSasCoordinator.TryTriggerSasDirectly();
                    cmdBuf[0] = 1;
                    stream.Write(cmdBuf);
                    stream.Flush();
                    break;
                }

                case CmdYieldAgent:
                {
                    long now = Environment.TickCount64;
                    Volatile.Write(ref _yieldCooldownUntilTick, now + 10_000);
                    var snap = AcessoRemotoAgentService.GetSnapshot();
                    if (snap.IsSessionActive)
                    {
                        Volatile.Write(ref _lastYieldPipeQueryTick, now);
                        var idBytes = Encoding.UTF8.GetBytes(snap.AssignedId ?? "");
                        var techBytes = Encoding.UTF8.GetBytes(snap.ConnectedTechnicianName ?? "Técnico de Suporte");
                        Span<byte> respMeta = stackalloc byte[9];
                        respMeta[0] = 1; // Sessão ativa no helper — não interromper
                        BinaryPrimitives.WriteInt32LittleEndian(respMeta[1..5], idBytes.Length);
                        BinaryPrimitives.WriteInt32LittleEndian(respMeta[5..9], techBytes.Length);
                        stream.Write(respMeta);
                        if (idBytes.Length > 0)
                            stream.Write(idBytes);
                        if (techBytes.Length > 0)
                            stream.Write(techBytes);
                    }
                    else
                    {
                        Volatile.Write(ref _lastYieldPipeQueryTick, 0);
                        if (AcessoRemotoAgentService.IsRunning)
                        {
                            AcessoRemotoAgentService.StopAndWait(TimeSpan.FromMilliseconds(1500));
                        }
                        cmdBuf[0] = 0; // Helper cedeu o agente; WebSocket do helper fechado
                        stream.Write(cmdBuf);
                    }
                    stream.Flush();
                    break;
                }

                case CmdDisconnectSession:
                {
                    Volatile.Write(ref _lastYieldPipeQueryTick, 0);
                    Volatile.Write(ref _yieldCooldownUntilTick, Environment.TickCount64 + 10_000);
                    if (AcessoRemotoAgentService.IsRunning)
                    {
                        AcessoRemotoAgentService.DisconnectActiveSession();
                        AcessoRemotoAgentService.StopAndWait(TimeSpan.FromMilliseconds(1500));
                    }
                    cmdBuf[0] = 1;
                    stream.Write(cmdBuf);
                    stream.Flush();
                    break;
                }

                default:
                    return;
            }
            }
        }
        finally
        {
            if (blockedByThisClient)
            {
                AcessoRemotoInputHandler.BlockUserInputDirect(false);
            }
        }
    }

    public static bool TryCaptureFrameViaHelper(
        int selectedMonitor,
        int quality,
        out int ax,
        out int ay,
        out int aw,
        out int ah,
        out byte[]? frame)
    {
        return TryCaptureFrameViaHelper(selectedMonitor, quality, out ax, out ay, out aw, out ah, out frame, out _);
    }

    public static bool TryCaptureFrameViaHelper(
        int selectedMonitor,
        int quality,
        out int ax,
        out int ay,
        out int aw,
        out int ah,
        out byte[]? frame,
        out byte[]? cursorPacket)
    {
        frame = null;
        if (!TryCaptureFrameViaHelperPooled(
                selectedMonitor,
                quality,
                out ax,
                out ay,
                out aw,
                out ah,
                out var segment,
                out cursorPacket,
                out _))
        {
            return false;
        }

        if (segment.Array is not null)
        {
            try
            {
                if (segment.Count > 0)
                    frame = segment.AsSpan().ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(segment.Array);
            }
        }

        return true;
    }

    /// <summary>
    /// Captura frame via helper usando ArrayPool para evitar alocações no LOH.
    /// Quando <paramref name="rentedFrameSegment"/> possuir Array != null, o chamador DEVE devolvê-lo ao ArrayPool&lt;byte&gt;.Shared.
    /// </summary>
    public static bool TryCaptureFrameViaHelperPooled(
        int selectedMonitor,
        int quality,
        out int ax,
        out int ay,
        out int aw,
        out int ah,
        out ArraySegment<byte> rentedFrameSegment,
        out byte[]? cursorPacket,
        out bool isStaticUnchanged,
        bool forceKeyFrame = false,
        float scaleFactor = 1.0f)
    {
        ax = 0;
        ay = 0;
        aw = 0;
        ah = 0;
        rentedFrameSegment = default;
        cursorPacket = null;
        isStaticUnchanged = false;

        lock (CaptureClientLock)
        {
            var pipe = EnsureConnectedCaptureClientLocked();
            if (pipe is null)
                return false;

            try
            {
                int scalePct = scaleFactor is >= 0.50f and < 0.99f
                    ? Math.Clamp((int)Math.Round(scaleFactor * 100.0f), 50, 99)
                    : 0;
                int encodedQuality = (quality & 0xFFFF) | (forceKeyFrame ? 0x10000 : 0) | ((scalePct & 0x7F) << 17);
                Span<byte> req = stackalloc byte[9];
                req[0] = CmdCaptureFrame;
                BinaryPrimitives.WriteInt32LittleEndian(req[1..5], selectedMonitor);
                BinaryPrimitives.WriteInt32LittleEndian(req[5..9], encodedQuality);
                pipe.Write(req);
                pipe.Flush();

                Span<byte> status = stackalloc byte[1];
                if (!TryReadExact(pipe, status))
                {
                    ResetCaptureClientLocked();
                    return false;
                }

                if (status[0] == 0)
                    return false;

                if (status[0] == 2)
                {
                    Span<byte> cur = stackalloc byte[11];
                    if (!TryReadExact(pipe, cur))
                    {
                        ResetCaptureClientLocked();
                        return false;
                    }
                    cursorPacket = cur.ToArray();
                    isStaticUnchanged = true;
                    return true;
                }

                Span<byte> meta = stackalloc byte[31];
                if (!TryReadExact(pipe, meta))
                {
                    ResetCaptureClientLocked();
                    return false;
                }

                ax = BinaryPrimitives.ReadInt32LittleEndian(meta[..4]);
                ay = BinaryPrimitives.ReadInt32LittleEndian(meta[4..8]);
                aw = BinaryPrimitives.ReadInt32LittleEndian(meta[8..12]);
                ah = BinaryPrimitives.ReadInt32LittleEndian(meta[12..16]);
                int len = BinaryPrimitives.ReadInt32LittleEndian(meta[16..20]);
                cursorPacket = meta.Slice(20, 11).ToArray();

                if (len <= 0 || len > 16 * 1024 * 1024)
                {
                    ResetCaptureClientLocked();
                    return false;
                }

                byte[] rented = ArrayPool<byte>.Shared.Rent(len);
                if (!TryReadExact(pipe, rented.AsSpan(0, len)))
                {
                    ArrayPool<byte>.Shared.Return(rented);
                    ResetCaptureClientLocked();
                    return false;
                }

                rentedFrameSegment = new ArraySegment<byte>(rented, 0, len);
                return true;
            }
            catch
            {
                ResetCaptureClientLocked();
                return false;
            }
        }
    }

    public static bool TrySendInputViaHelper(
        ReadOnlySpan<byte> packet,
        int ax,
        int ay,
        int aw,
        int ah)
    {
        return TrySendInputViaHelper(packet, ax, ay, aw, ah, out _);
    }

    public static bool TrySendInputViaHelper(
        ReadOnlySpan<byte> packet,
        int ax,
        int ay,
        int aw,
        int ah,
        out byte[]? cursorPacket)
    {
        cursorPacket = null;
        if (packet.Length == 0 || packet.Length > 4096)
            return false;

        lock (InputClientLock)
        {
            var pipe = EnsureConnectedInputClientLocked();
            if (pipe is null)
                return false;

            try
            {
                Span<byte> header = stackalloc byte[21];
                header[0] = CmdSendInput;
                BinaryPrimitives.WriteInt32LittleEndian(header[1..5], ax);
                BinaryPrimitives.WriteInt32LittleEndian(header[5..9], ay);
                BinaryPrimitives.WriteInt32LittleEndian(header[9..13], aw);
                BinaryPrimitives.WriteInt32LittleEndian(header[13..17], ah);
                BinaryPrimitives.WriteInt32LittleEndian(header[17..21], packet.Length);

                pipe.Write(header);
                pipe.Write(packet);
                pipe.Flush();

                Span<byte> resp = stackalloc byte[12];
                if (!TryReadExact(pipe, resp))
                {
                    ResetInputClientLocked();
                    return false;
                }

                if (resp[0] == 1)
                {
                    cursorPacket = resp[1..12].ToArray();
                    return true;
                }
                return false;
            }
            catch
            {
                ResetInputClientLocked();
                return false;
            }
        }
    }

    public static bool TryBlockInputViaHelper(bool block, out bool success) =>
        TryBlockInputViaHelper(block, out success, out _);

    public static bool TryBlockInputViaHelper(bool block, out bool success, out string errorMessage)
    {
        success = false;
        errorMessage = "";

        int maxAttempts = string.Equals(ActivePipeName, PipeName, StringComparison.Ordinal)
            && WindowsServiceGuard.IsRunning()
            ? 8
            : 2;

        lock (BlockInputClientLock)
        {
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                bool hadCachedPipe = _blockInputClientPipe is { IsConnected: true };
                var pipe = EnsureConnectedBlockInputClientLocked();
                if (pipe is null)
                {
                    if (attempt + 1 < maxAttempts)
                    {
                        Thread.Sleep(250);
                        continue;
                    }
                    return false;
                }

                try
                {
                    Span<byte> req = stackalloc byte[2];
                    req[0] = CmdBlockInputV2;
                    req[1] = block ? (byte)1 : (byte)0;
                    pipe.Write(req);
                    pipe.Flush();

                    Span<byte> respMeta = stackalloc byte[5];
                    if (!TryReadExact(pipe, respMeta))
                    {
                        ResetBlockInputClientLocked();
                        if (!hadCachedPipe && TryLegacyBlockInputLocked(block, out bool legacyOk))
                        {
                            success = legacyOk;
                            if (!legacyOk)
                                errorMessage = "Falha ao alterar bloqueio de entrada no helper do sistema.";
                            return true;
                        }
                        if (attempt + 1 < maxAttempts && (hadCachedPipe || attempt == 0))
                        {
                            Thread.Sleep(150);
                            continue;
                        }
                        return false;
                    }

                    success = respMeta[0] == 1;
                    int errLen = BinaryPrimitives.ReadInt32LittleEndian(respMeta[1..5]);
                    if (errLen < 0 || errLen > 4096)
                    {
                        ResetBlockInputClientLocked();
                        return false;
                    }

                    if (errLen > 0)
                    {
                        var errBuf = new byte[errLen];
                        if (!TryReadExact(pipe, errBuf))
                        {
                            ResetBlockInputClientLocked();
                            return false;
                        }
                        errorMessage = Encoding.UTF8.GetString(errBuf);
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    AppDebugLog.Warn("RemotoHelper", $"Erro na comunicação CmdBlockInputV2 via pipe (tentativa {attempt + 1}/{maxAttempts}): {ex.Message}");
                    ResetBlockInputClientLocked();
                    if (attempt + 1 < maxAttempts)
                    {
                        Thread.Sleep(hadCachedPipe ? 50 : 200);
                        continue;
                    }
                    return false;
                }
            }

            return false;
        }
    }

    static bool TryLegacyBlockInputLocked(bool block, out bool success)
    {
        success = false;
        var pipe = EnsureConnectedBlockInputClientLocked();
        if (pipe is null)
            return false;

        try
        {
            Span<byte> req = stackalloc byte[2];
            req[0] = CmdBlockInput;
            req[1] = block ? (byte)1 : (byte)0;
            pipe.Write(req);
            pipe.Flush();

            Span<byte> ack = stackalloc byte[1];
            if (!TryReadExact(pipe, ack))
            {
                ResetBlockInputClientLocked();
                return false;
            }

            success = ack[0] == 1;
            return true;
        }
        catch
        {
            ResetBlockInputClientLocked();
            return false;
        }
    }

    public static bool TryYieldOrQueryHelperAgent(
        out bool helperHasActiveSession,
        out string? helperAssignedId,
        out string? helperTechnicianName)
    {
        helperHasActiveSession = false;
        helperAssignedId = null;
        helperTechnicianName = null;

        if (IsRunningAsSystemHelper)
            return false;

        lock (CaptureClientLock)
        {
            var pipe = EnsureConnectedCaptureClientLocked();
            if (pipe is null)
                return false;

            try
            {
                Span<byte> req = stackalloc byte[1];
                req[0] = CmdYieldAgent;
                pipe.Write(req);
                pipe.Flush();

                Span<byte> status = stackalloc byte[1];
                if (!TryReadExact(pipe, status))
                {
                    ResetCaptureClientLocked();
                    return false;
                }

                if (status[0] == 0)
                {
                    helperHasActiveSession = false;
                    return true;
                }

                helperHasActiveSession = true;
                Span<byte> lengths = stackalloc byte[8];
                if (!TryReadExact(pipe, lengths))
                {
                    ResetCaptureClientLocked();
                    return true;
                }

                int idLen = BinaryPrimitives.ReadInt32LittleEndian(lengths[..4]);
                int techLen = BinaryPrimitives.ReadInt32LittleEndian(lengths[4..8]);
                if (idLen < 0 || idLen > 256 || techLen < 0 || techLen > 1024)
                {
                    ResetCaptureClientLocked();
                    return true;
                }

                if (idLen > 0)
                {
                    var idBuf = new byte[idLen];
                    if (!TryReadExact(pipe, idBuf))
                    {
                        ResetCaptureClientLocked();
                        return true;
                    }
                    helperAssignedId = Encoding.UTF8.GetString(idBuf);
                }

                if (techLen > 0)
                {
                    var techBuf = new byte[techLen];
                    if (!TryReadExact(pipe, techBuf))
                    {
                        ResetCaptureClientLocked();
                        return true;
                    }
                    helperTechnicianName = Encoding.UTF8.GetString(techBuf);
                }

                return true;
            }
            catch
            {
                ResetCaptureClientLocked();
                return false;
            }
        }
    }

    public static bool TryDisconnectHelperSession()
    {
        if (IsRunningAsSystemHelper)
            return false;

        lock (CaptureClientLock)
        {
            var pipe = EnsureConnectedCaptureClientLocked();
            if (pipe is null)
                return false;

            try
            {
                Span<byte> req = stackalloc byte[1];
                req[0] = CmdDisconnectSession;
                pipe.Write(req);
                pipe.Flush();

                Span<byte> ack = stackalloc byte[1];
                if (!TryReadExact(pipe, ack))
                {
                    ResetCaptureClientLocked();
                    return false;
                }

                return ack[0] == 1;
            }
            catch
            {
                ResetCaptureClientLocked();
                return false;
            }
        }
    }

    static NamedPipeClientStream? EnsureConnectedCaptureClientLocked()
    {
        if (_captureClientPipe is not null && _captureClientPipe.IsConnected)
            return _captureClientPipe;

        ResetCaptureClientLocked();

        try
        {
            var client = new NamedPipeClientStream(".", ActivePipeName, PipeDirection.InOut, PipeOptions.None);
            client.Connect(250);
            _captureClientPipe = client;
            return client;
        }
        catch
        {
            return null;
        }
    }

    static void ResetCaptureClientLocked()
    {
        if (_captureClientPipe is not null)
        {
            try { _captureClientPipe.Dispose(); } catch { }
            _captureClientPipe = null;
        }
    }

    static NamedPipeClientStream? EnsureConnectedInputClientLocked()
    {
        if (_inputClientPipe is not null && _inputClientPipe.IsConnected)
            return _inputClientPipe;

        ResetInputClientLocked();

        try
        {
            var client = new NamedPipeClientStream(".", ActivePipeName, PipeDirection.InOut, PipeOptions.None);
            client.Connect(40);
            _inputClientPipe = client;
            return client;
        }
        catch
        {
            return null;
        }
    }

    static void ResetInputClientLocked()
    {
        if (_inputClientPipe is not null)
        {
            try { _inputClientPipe.Dispose(); } catch { }
            _inputClientPipe = null;
        }
    }

    static NamedPipeClientStream? EnsureConnectedBlockInputClientLocked()
    {
        if (_blockInputClientPipe is not null && _blockInputClientPipe.IsConnected)
            return _blockInputClientPipe;

        ResetBlockInputClientLocked();

        try
        {
            var client = new NamedPipeClientStream(".", ActivePipeName, PipeDirection.InOut, PipeOptions.None);
            client.Connect(350);
            _blockInputClientPipe = client;
            return client;
        }
        catch (Exception ex)
        {
            AppDebugLog.Warn("RemotoHelper", $"Falha ao conectar ao pipe '{ActivePipeName}' para bloqueio de entrada: {ex.Message}");
            return null;
        }
    }

    internal static void ResetBlockInputClientLocked()
    {
        if (_blockInputClientPipe is not null)
        {
            try { _blockInputClientPipe.Dispose(); } catch { }
            _blockInputClientPipe = null;
        }
    }

    static bool TryReadExact(Stream stream, Span<byte> buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer[total..]);
            if (n <= 0)
                return false;
            total += n;
        }
        return true;
    }
}

