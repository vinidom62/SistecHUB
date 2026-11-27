using System.Buffers;
using System.Runtime.InteropServices;
using SistecHub.Core;

namespace SistecHub.Modulos.AcessoRemoto;

/// <summary>
/// Capturador nativo de áudio do sistema Windows via WASAPI Loopback (COM puro, zero NuGet).
/// Captura tudo o que toca no dispositivo de saída padrão (<c>eRender</c>/<c>eConsole</c>),
/// reamostra para 48 kHz estéreo (frames de 20 ms), aplica silence gate (0 KB/s no silêncio)
/// e codifica em IMA-ADPCM autossuficiente pronto para envio em pacotes <see cref="AcessoRemotoProtocol.OpAudio"/>.
/// </summary>
internal sealed class AcessoRemotoAudioCapturer : IDisposable
{
    private const int EDataFlowRender = 0;
    private const int ERoleConsole = 0;

    private const uint ClsCtxAll = 0x17;
    private const int AudClntShareModeShared = 0;
    private const uint AudClntStreamFlagsLoopback = 0x00020000;
    private const uint AudClntBufferFlagsSilent = 0x00000002;

    private const int HResultOk = 0;
    private const int HResultFalse = 1;
    private const int HResultAudClntBufferEmpty = 0x08890001;
    private const int HResultNotFound = unchecked((int)0x80070490);
    private const int HResultAudClntDeviceInvalidated = unchecked((int)0x88890004);
    private const int HResultAudClntServiceNotRunning = unchecked((int)0x88890010);

    private const ushort WaveFormatTagPcm = 1;
    private const ushort WaveFormatTagIeeeFloat = 3;
    private const ushort WaveFormatTagExtensible = 0xFFFE;

    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");
    private static readonly Guid KsDataFormatSubTypePcm = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid KsDataFormatSubTypeIeeeFloat = new("00000003-0000-0010-8000-00AA00389B71");

    private const long HnsBufferDuration = 1_000_000; // 100 ms em unidades de 100 ns
    private const int PollIntervalMs = 10;
    private const int RetryDeviceIntervalMs = 3000;
    private const int DefaultDeviceCheckIntervalMs = 1500;
    private const int IdleEngineFlushThresholdMs = 45;

    private readonly Action<byte[], int> _onRentedPacketReady;
    private readonly Action<bool, string?>? _onAvailabilityChanged;
    private readonly CancellationTokenSource _cts;
    private readonly Thread _captureThread;
    private readonly AcessoRemotoAudioResampler _resampler = new(
        AcessoRemotoProtocol.DefaultAudioSampleRate,
        AcessoRemotoProtocol.DefaultAudioSamplesPerChannel);
    private readonly AcessoRemotoAudioSilenceGate _silenceGate = new();
    private readonly AcessoRemotoImaAdpcmEncoder _encoder = new();
    private readonly byte[] _encodedScratch = new byte[
        AcessoRemotoImaAdpcmCodec.GetEncodedByteCount(
            AcessoRemotoProtocol.DefaultAudioChannels,
            AcessoRemotoProtocol.DefaultAudioSamplesPerChannel)];
    private readonly short[] _zeroFrame = new short[
        AcessoRemotoProtocol.DefaultAudioSamplesPerChannel * AcessoRemotoProtocol.DefaultAudioChannels];

    private uint _sequence;
    private int _disposed;
    private bool? _lastReportedAvailable;
    private string? _lastReportedReason;

    public AcessoRemotoAudioCapturer(
        Action<byte[], int> onRentedPacketReady,
        Action<bool, string?>? onAvailabilityChanged,
        CancellationToken externalToken)
    {
        _onRentedPacketReady = onRentedPacketReady ?? throw new ArgumentNullException(nameof(onRentedPacketReady));
        _onAvailabilityChanged = onAvailabilityChanged;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);

        _captureThread = new Thread(CaptureThreadEntry)
        {
            Name = "SistecHub-AudioLoopback",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };

        if (OperatingSystem.IsWindows())
        {
            try
            {
                _captureThread.SetApartmentState(ApartmentState.MTA);
            }
            catch
            {
                // Mantém execução caso o estado do apartment já esteja definido
            }
        }

        _captureThread.Start();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _cts.Cancel(); } catch { }

        bool joined = true;
        if (Thread.CurrentThread != _captureThread)
        {
            try { joined = _captureThread.Join(1500); } catch { joined = false; }
        }

        if (joined)
        {
            try { _cts.Dispose(); } catch { }
        }
    }

    private void ReportAvailability(bool available, string? reason)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (_lastReportedAvailable == available && string.Equals(_lastReportedReason, reason, StringComparison.Ordinal))
            return;

        _lastReportedAvailable = available;
        _lastReportedReason = reason;
        try
        {
            _onAvailabilityChanged?.Invoke(available, reason);
        }
        catch
        {
            // Ignora falhas de callback externo
        }
    }

    private void CaptureThreadEntry()
    {
        var token = _cts.Token;
        if (!OperatingSystem.IsWindows())
        {
            ReportAvailability(false, "Captura de áudio suportada apenas no Windows.");
            return;
        }

        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            while (!token.IsCancellationRequested)
            {
                bool shouldRetrySoon = RunCaptureSessionOnDefaultDevice(enumerator, token);
                if (token.IsCancellationRequested)
                    break;

                int waitMs = shouldRetrySoon ? 250 : RetryDeviceIntervalMs;
                token.WaitHandle.WaitOne(waitMs);
            }
        }
        catch (Exception ex)
        {
            AppDebugLog.Warn("AcessoRemoto", $"Falha crítica no capturador WASAPI Loopback: {ex.Message}");
            ReportAvailability(false, "Não foi possível inicializar a captura de áudio do Windows.");
        }
        finally
        {
            ReleaseComQuietly(enumerator);
        }
    }

    /// <summary>
    /// Executa a captura contínua no dispositivo de saída padrão atual.
    /// Retorna <c>true</c> para reinicializar imediatamente (troca de dispositivo) ou
    /// <c>false</c> para aguardar um intervalo maior antes de tentar novamente (sem placa de som).
    /// </summary>
    private bool RunCaptureSessionOnDefaultDevice(IMMDeviceEnumerator enumerator, CancellationToken token)
    {
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        IntPtr mixFormatPtr = IntPtr.Zero;
        bool started = false;

        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleConsole, out device);
            if (hr != HResultOk || device is null)
            {
                string reason = hr == HResultNotFound
                    ? "Nenhum dispositivo de saída de áudio ativo no computador remoto."
                    : $"Dispositivo de áudio indisponível no computador remoto (0x{hr:X8}).";
                ReportAvailability(false, reason);
                return false;
            }

            string? activeDeviceId = TryGetDeviceId(device);

            Guid iidAudioClient = IidIAudioClient;
            hr = device.Activate(ref iidAudioClient, ClsCtxAll, IntPtr.Zero, out object? audioClientObj);
            if (hr != HResultOk || audioClientObj is not IAudioClient client)
            {
                ReleaseComQuietly(audioClientObj);
                ReportAvailability(false, $"Falha ao ativar o cliente de áudio do Windows (0x{hr:X8}).");
                return false;
            }
            audioClient = client;

            hr = audioClient.GetMixFormat(out mixFormatPtr);
            if (hr != HResultOk || mixFormatPtr == IntPtr.Zero)
            {
                ReportAvailability(false, $"Não foi possível ler o formato de mixagem de áudio (0x{hr:X8}).");
                return false;
            }

            if (!TryParseWaveFormat(mixFormatPtr, out int srcSampleRate, out int srcChannels, out AudioSampleFormat srcFormat, out int srcBlockAlign))
            {
                ReportAvailability(false, "Formato de áudio do dispositivo remoto não suportado.");
                return false;
            }

            hr = audioClient.Initialize(
                AudClntShareModeShared,
                AudClntStreamFlagsLoopback,
                HnsBufferDuration,
                0,
                mixFormatPtr,
                IntPtr.Zero);
            if (hr != HResultOk)
            {
                if (hr == HResultAudClntDeviceInvalidated)
                    return true;

                ReportAvailability(false, $"Falha ao inicializar WASAPI Loopback (0x{hr:X8}).");
                return false;
            }

            Guid iidCapture = IidIAudioCaptureClient;
            hr = audioClient.GetService(ref iidCapture, out object? captureObj);
            if (hr != HResultOk || captureObj is not IAudioCaptureClient cap)
            {
                ReleaseComQuietly(captureObj);
                ReportAvailability(false, $"Falha ao obter serviço de captura WASAPI (0x{hr:X8}).");
                return false;
            }
            captureClient = cap;

            hr = audioClient.Start();
            if (hr != HResultOk)
            {
                if (hr == HResultAudClntDeviceInvalidated)
                    return true;

                ReportAvailability(false, $"Falha ao iniciar captura WASAPI (0x{hr:X8}).");
                return false;
            }
            started = true;

            _resampler.Reset();
            _silenceGate.Reset();
            _encoder.Reset();

            ReportAvailability(true, null);
            AppDebugLog.Info(
                "AcessoRemoto",
                $"Captura de áudio WASAPI Loopback iniciada ({srcSampleRate} Hz, {srcChannels} ch, {srcFormat}).");

            long lastPacketTick = Environment.TickCount64;
            long lastDeviceCheckTick = lastPacketTick;

            while (!token.IsCancellationRequested)
            {
                bool drainedAny = false;

                while (!token.IsCancellationRequested)
                {
                    hr = captureClient.GetNextPacketSize(out uint packetFrames);
                    if (hr == HResultAudClntDeviceInvalidated)
                    {
                        AppDebugLog.Info("AcessoRemoto", "Dispositivo de áudio padrão invalidado; reinicializando captura WASAPI.");
                        return true;
                    }
                    if (hr == HResultAudClntServiceNotRunning)
                    {
                        ReportAvailability(false, "Serviço de áudio do Windows indisponível no computador remoto.");
                        return false;
                    }
                    if (hr != HResultOk)
                        return false;

                    if (packetFrames == 0)
                        break;

                    hr = captureClient.GetBuffer(
                        out IntPtr dataPtr,
                        out uint numFrames,
                        out uint flags,
                        out _,
                        out _);

                    if (hr == HResultAudClntDeviceInvalidated)
                        return true;
                    if (hr == HResultAudClntBufferEmpty || hr == HResultFalse || numFrames == 0)
                    {
                        if (hr == HResultOk)
                            _ = captureClient.ReleaseBuffer(numFrames);
                        break;
                    }
                    if (hr != HResultOk)
                        return false;

                    try
                    {
                        bool isSilent = (flags & AudClntBufferFlagsSilent) != 0 || dataPtr == IntPtr.Zero;
                        int frameCount = (int)Math.Min(numFrames, (uint)int.MaxValue / (uint)Math.Max(1, srcBlockAlign));
                        ProcessCapturedWasapiChunk(
                            dataPtr,
                            frameCount,
                            srcBlockAlign,
                            srcSampleRate,
                            srcChannels,
                            srcFormat,
                            isSilent);
                    }
                    finally
                    {
                        _ = captureClient.ReleaseBuffer(numFrames);
                    }

                    drainedAny = true;
                    lastPacketTick = Environment.TickCount64;
                }

                long nowTick = Environment.TickCount64;

                // Quando nenhum app toca áudio no Windows, o WASAPI loopback para de emitir pacotes (GetNextPacketSize == 0).
                // Faz flush do último frame parcial (evitando cortar/prender sons curtos de notificação), encerra suavemente
                // com 2 frames silenciosos quando ativo e limpa acumuladores para evitar estalos ao retomar.
                if (!drainedAny
                    && (_silenceGate.IsActive || _resampler.HasPendingPartialFrame)
                    && (nowTick - lastPacketTick) >= IdleEngineFlushThresholdMs)
                {
                    if (_resampler.HasPendingPartialFrame)
                    {
                        _resampler.FlushPartialFrameWithSilence(OnPcmFrameReady);
                    }

                    if (_silenceGate.IsActive)
                    {
                        EmitEncodedPacket(_zeroFrame.AsSpan());
                        EmitEncodedPacket(_zeroFrame.AsSpan());
                    }

                    _resampler.Reset();
                    _silenceGate.Reset();
                    _encoder.Reset();
                }

                // Detecta troca manual do dispositivo de saída padrão mesmo quando o dispositivo antigo continua conectado.
                if ((nowTick - lastDeviceCheckTick) >= DefaultDeviceCheckIntervalMs)
                {
                    lastDeviceCheckTick = nowTick;
                    string? latestDefaultId = TryGetDefaultRenderDeviceId(enumerator);
                    if (!string.Equals(latestDefaultId, activeDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        AppDebugLog.Info("AcessoRemoto", "Dispositivo de saída de áudio padrão alterado; migrando captura WASAPI.");
                        return true;
                    }
                }

                if (token.WaitHandle.WaitOne(PollIntervalMs))
                    break;
            }

            return false;
        }
        catch (COMException comEx)
        {
            if (comEx.ErrorCode == HResultAudClntDeviceInvalidated)
                return true;

            AppDebugLog.Warn("AcessoRemoto", $"Erro COM na captura de áudio WASAPI (0x{comEx.ErrorCode:X8}): {comEx.Message}");
            ReportAvailability(false, "Erro ao acessar o dispositivo de áudio do Windows remoto.");
            return false;
        }
        catch (Exception ex)
        {
            AppDebugLog.Warn("AcessoRemoto", $"Erro inesperado na captura de áudio WASAPI: {ex.Message}");
            return false;
        }
        finally
        {
            if (started && audioClient is not null)
            {
                try { _ = audioClient.Stop(); } catch { }
            }

            if (mixFormatPtr != IntPtr.Zero)
            {
                try { Marshal.FreeCoTaskMem(mixFormatPtr); } catch { }
            }

            ReleaseComQuietly(captureClient);
            ReleaseComQuietly(audioClient);
            ReleaseComQuietly(device);
        }
    }

    private unsafe void ProcessCapturedWasapiChunk(
        IntPtr dataPtr,
        int frameCount,
        int blockAlign,
        int srcSampleRate,
        int srcChannels,
        AudioSampleFormat srcFormat,
        bool isSilent)
    {
        if (frameCount <= 0)
            return;

        ReadOnlySpan<byte> rawSpan = isSilent
            ? ReadOnlySpan<byte>.Empty
            : new ReadOnlySpan<byte>(dataPtr.ToPointer(), frameCount * blockAlign);

        _resampler.PushRawBuffer(
            rawSpan,
            frameCount,
            srcSampleRate,
            srcChannels,
            srcFormat,
            isSilent,
            OnPcmFrameReady);
    }

    private void OnPcmFrameReady(ReadOnlySpan<short> pcm16, bool sourceReportedSilent)
    {
        bool wasActive = _silenceGate.IsActive;
        if (!_silenceGate.ShouldEmit(pcm16, sourceReportedSilent))
        {
            if (wasActive)
                _encoder.Reset();
            return;
        }

        EmitEncodedPacket(pcm16);
    }

    private void EmitEncodedPacket(ReadOnlySpan<short> pcm16)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        int encodedLen = _encoder.EncodeBlock(pcm16, AcessoRemotoProtocol.DefaultAudioChannels, _encodedScratch);
        if (encodedLen <= 0)
            return;

        uint seq = unchecked(++_sequence);
        var (rentedBuf, pktLen) = AcessoRemotoProtocol.RentAndBuildBinaryAudioPacket(
            AcessoRemotoProtocol.AudioCodecImaAdpcm,
            (byte)AcessoRemotoProtocol.DefaultAudioChannels,
            (ushort)_resampler.TargetSampleRate,
            seq,
            (ushort)_resampler.FrameSamplesPerChannel,
            _encodedScratch.AsSpan(0, encodedLen));

        try
        {
            _onRentedPacketReady(rentedBuf, pktLen);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rentedBuf);
        }
    }

    private static string? TryGetDefaultRenderDeviceId(IMMDeviceEnumerator enumerator)
    {
        IMMDevice? dev = null;
        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleConsole, out dev);
            if (hr != HResultOk || dev is null)
                return null;

            return TryGetDeviceId(dev);
        }
        catch
        {
            return null;
        }
        finally
        {
            ReleaseComQuietly(dev);
        }
    }

    private static string? TryGetDeviceId(IMMDevice device)
    {
        IntPtr idPtr = IntPtr.Zero;
        try
        {
            int hr = device.GetId(out idPtr);
            if (hr != HResultOk || idPtr == IntPtr.Zero)
                return null;

            return Marshal.PtrToStringUni(idPtr);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (idPtr != IntPtr.Zero)
            {
                try { Marshal.FreeCoTaskMem(idPtr); } catch { }
            }
        }
    }

    private static bool TryParseWaveFormat(
        IntPtr mixFormatPtr,
        out int sampleRate,
        out int channels,
        out AudioSampleFormat format,
        out int blockAlign)
    {
        sampleRate = 0;
        channels = 0;
        format = AudioSampleFormat.IeeeFloat32;
        blockAlign = 0;

        var wfx = Marshal.PtrToStructure<WaveFormatEx>(mixFormatPtr);
        if (wfx.Channels == 0 || wfx.SamplesPerSec == 0 || wfx.BlockAlign == 0)
            return false;

        sampleRate = (int)wfx.SamplesPerSec;
        channels = wfx.Channels;
        blockAlign = wfx.BlockAlign;

        if (wfx.FormatTag == WaveFormatTagIeeeFloat && wfx.BitsPerSample == 32)
        {
            format = AudioSampleFormat.IeeeFloat32;
            return true;
        }

        if (wfx.FormatTag == WaveFormatTagPcm)
        {
            return TryMapPcmBits(wfx.BitsPerSample, out format);
        }

        if (wfx.FormatTag == WaveFormatTagExtensible && wfx.ExtraSize >= 22)
        {
            var ext = Marshal.PtrToStructure<WaveFormatExtensible>(mixFormatPtr);
            if (ext.SubFormat == KsDataFormatSubTypeIeeeFloat && wfx.BitsPerSample == 32)
            {
                format = AudioSampleFormat.IeeeFloat32;
                return true;
            }
            if (ext.SubFormat == KsDataFormatSubTypePcm)
            {
                return TryMapPcmBits(wfx.BitsPerSample, out format);
            }
        }

        return false;
    }

    private static bool TryMapPcmBits(ushort bitsPerSample, out AudioSampleFormat format)
    {
        switch (bitsPerSample)
        {
            case 16:
                format = AudioSampleFormat.Pcm16;
                return true;
            case 24:
                format = AudioSampleFormat.Pcm24;
                return true;
            case 32:
                format = AudioSampleFormat.Pcm32;
                return true;
            default:
                format = AudioSampleFormat.Pcm16;
                return false;
        }
    }

    private static void ReleaseComQuietly(object? comObj)
    {
        if (comObj is null)
            return;

        try
        {
            if (Marshal.IsComObject(comObj))
                Marshal.ReleaseComObject(comObj);
        }
        catch
        {
            // Ignora falhas de liberação durante encerramento
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatEx
    {
        public ushort FormatTag;
        public ushort Channels;
        public uint SamplesPerSec;
        public uint AvgBytesPerSec;
        public ushort BlockAlign;
        public ushort BitsPerSample;
        public ushort ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormatExtensible
    {
        public WaveFormatEx Format;
        public ushort ValidBitsPerSample;
        public uint ChannelMask;
        public Guid SubFormat;
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IntPtr ppDevices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, [MarshalAs(UnmanagedType.Interface)] out IMMDevice? ppEndpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, [MarshalAs(UnmanagedType.Interface)] out IMMDevice? ppDevice);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(
            ref Guid iid,
            uint dwClsCtx,
            IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? ppInterface);

        [PreserveSig]
        int OpenPropertyStore(int stgmAccess, out IntPtr ppProperties);

        [PreserveSig]
        int GetId(out IntPtr ppstrId);

        [PreserveSig]
        int GetState(out uint pdwState);
    }

    [ComImport]
    [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig]
        int Initialize(
            int shareMode,
            uint streamFlags,
            long hnsBufferDuration,
            long hnsPeriodicity,
            IntPtr pFormat,
            IntPtr audioSessionGuid);

        [PreserveSig]
        int GetBufferSize(out uint pNumBufferFrames);

        [PreserveSig]
        int GetStreamLatency(out long phnsLatency);

        [PreserveSig]
        int GetCurrentPadding(out uint pNumPaddingFrames);

        [PreserveSig]
        int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

        [PreserveSig]
        int GetMixFormat(out IntPtr ppDeviceFormat);

        [PreserveSig]
        int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

        [PreserveSig]
        int Start();

        [PreserveSig]
        int Stop();

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int SetEventHandle(IntPtr eventHandle);

        [PreserveSig]
        int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
    }

    [ComImport]
    [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig]
        int GetBuffer(
            out IntPtr ppData,
            out uint pNumFramesToRead,
            out uint pdwFlags,
            out ulong pu64DevicePosition,
            out ulong pu64QpcPosition);

        [PreserveSig]
        int ReleaseBuffer(uint numFramesRead);

        [PreserveSig]
        int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }
}
