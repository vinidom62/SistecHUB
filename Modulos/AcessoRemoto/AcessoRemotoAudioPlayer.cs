using System.Buffers;
using System.Runtime.InteropServices;
using SistecHub.Core;

namespace SistecHub.Modulos.AcessoRemoto;

/// <summary>
/// Reprodutor nativo de áudio de baixa latência no Viewer via <c>winmm.dll</c> (<c>waveOut</c> + <c>CALLBACK_EVENT</c>).
/// Zero dependências NuGet, zero deadlock de callback, pool fixo de buffers nativos e corte instantâneo ao mutar.
/// </summary>
internal sealed class AcessoRemotoAudioPlayer : IDisposable
{
    private const uint WaveMapper = unchecked((uint)-1);
    private const uint CallbackEvent = 0x00050000;
    private const ushort WaveFormatPcm = 1;
    private const int MmSysErrNoError = 0;
    private const uint WhdrDone = 0x00000001;

    private const int SlotCount = 8;
    private const int MaxInFlightBuffers = 6; // ~120 ms max in-flight no driver
    private const int DefaultSlotCapacityBytes = AcessoRemotoProtocol.DefaultAudioSamplesPerChannel * AcessoRemotoProtocol.DefaultAudioChannels * sizeof(short); // 3840 bytes (20 ms @ 48 kHz estéreo)
    private const int ReopenBackoffMs = 3000;

    private static readonly uint WaveHdrSize = (uint)Marshal.SizeOf<WaveHdr>();

    private readonly AcessoRemotoAudioJitterQueue _jitterQueue = new();
    private readonly AutoResetEvent _bufferDoneEvent = new(false);
    private readonly AutoResetEvent _controlEvent = new(false);
    private readonly Action<bool>? _onLocalAvailabilityChanged;
    private readonly Thread _playbackThread;

    private readonly WaveOutSlot[] _slots = new WaveOutSlot[SlotCount];
    private IntPtr _hWaveOut = IntPtr.Zero;
    private int _openedSampleRate;
    private int _openedChannels;
    private int _inFlightCount;
    private long _lastFailedOpenTick;
    private int _consecutiveSubmitFailures;

    private volatile bool _muted;
    private volatile bool _localPlaybackUnavailable;
    private int _resetRequested;
    private int _disposed;

    public bool IsMuted => _muted;
    public bool LocalPlaybackUnavailable => _localPlaybackUnavailable;

    public AcessoRemotoAudioPlayer(bool initiallyMuted = false, Action<bool>? onLocalAvailabilityChanged = null)
    {
        _muted = initiallyMuted;
        _onLocalAvailabilityChanged = onLocalAvailabilityChanged;
        _playbackThread = new Thread(PlaybackLoop)
        {
            Name = "SistecHub-AudioPlayer",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _playbackThread.Start();
    }

    public void SetMuted(bool muted)
    {
        _muted = muted;
        if (muted)
        {
            _jitterQueue.Clear();
            Interlocked.Exchange(ref _resetRequested, 1);
            SignalControlSafe();
        }
        else
        {
            _jitterQueue.Clear();
            SignalControlSafe();
        }
    }

    /// <summary>
    /// Decodifica um pacote binário <see cref="AcessoRemotoProtocol.OpAudio"/> e o enfileira de forma
    /// não-bloqueante para reprodução. Seguro para chamar diretamente no loop de leitura WebSocket.
    /// </summary>
    public void EnqueueBinaryAudioPacket(ReadOnlySpan<byte> packet)
    {
        if (_muted || Volatile.Read(ref _disposed) != 0)
            return;

        if (!AcessoRemotoProtocol.TryParseBinaryAudioPacketSlice(
                packet,
                out byte codec,
                out byte channels,
                out ushort sampleRate,
                out _,
                out ushort samplesPerChannel,
                out int payloadOffset,
                out int payloadLength))
        {
            return;
        }

        // Proteção contra pacotes malformados/gigantes (> 100 ms por pacote)
        int maxSamplesPerChannel = Math.Max(4800, sampleRate / 10);
        if (samplesPerChannel > maxSamplesPerChannel)
            return;

        int totalSamples = samplesPerChannel * channels;
        int pcmByteLen = totalSamples * sizeof(short);
        byte[] rentedPcm = ArrayPool<byte>.Shared.Rent(pcmByteLen);

        try
        {
            var pcmShorts = MemoryMarshal.Cast<byte, short>(rentedPcm.AsSpan(0, pcmByteLen));
            var payload = packet.Slice(payloadOffset, payloadLength);
            if (!AcessoRemotoImaAdpcmCodec.DecodePayloadToPcm16(codec, channels, samplesPerChannel, payload, pcmShorts))
            {
                ArrayPool<byte>.Shared.Return(rentedPcm);
                return;
            }
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rentedPcm);
            return;
        }

        if (_muted || Volatile.Read(ref _disposed) != 0)
        {
            ArrayPool<byte>.Shared.Return(rentedPcm);
            return;
        }

        _jitterQueue.Enqueue(rentedPcm, pcmByteLen, sampleRate, channels, Environment.TickCount64);
        SignalControlSafe();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _muted = true;
        _jitterQueue.Clear();
        Interlocked.Exchange(ref _resetRequested, 1);
        SignalControlSafe();

        bool joined = true;
        if (Thread.CurrentThread != _playbackThread)
        {
            try
            {
                joined = _playbackThread.Join(1500);
            }
            catch
            {
                joined = false;
            }
        }

        if (joined)
        {
            _jitterQueue.Clear();
            try { _bufferDoneEvent.Dispose(); } catch { }
            try { _controlEvent.Dispose(); } catch { }
        }
    }

    private void SignalControlSafe()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            try { _controlEvent.Set(); } catch { }
            return;
        }

        try { _controlEvent.Set(); } catch { }
    }

    private void PlaybackLoop()
    {
        WaitHandle[] waitHandles = { _controlEvent, _bufferDoneEvent };

        try
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                ReclaimCompletedSlots();

                if (Interlocked.Exchange(ref _resetRequested, 0) != 0)
                {
                    ResetWaveOutImmediate();
                }

                if (_muted)
                {
                    _jitterQueue.Clear();
                    WaitHandle.WaitAny(waitHandles, 250);
                    continue;
                }

                int waitHintMs = -1;

                while (!_muted && Volatile.Read(ref _disposed) == 0 && _inFlightCount < MaxInFlightBuffers)
                {
                    if (!_jitterQueue.TryDequeue(Environment.TickCount64, _inFlightCount, out var frame, out waitHintMs))
                        break;

                    try
                    {
                        if (!OperatingSystem.IsWindows())
                        {
                            _localPlaybackUnavailable = true;
                            continue;
                        }

                        if (!EnsureWaveOutOpen(frame.SampleRate, frame.Channels))
                        {
                            continue;
                        }

                        if (!SubmitFrameToFreeSlot(frame))
                        {
                            // Todos os slots estavam ocupados ou driver retornou erro; tenta reabrir no próximo ciclo se necessário
                            break;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(frame.RentedPcmBytes);
                    }
                }

                ReclaimCompletedSlots();

                if (Volatile.Read(ref _disposed) != 0)
                    break;

                int waitMs = waitHintMs > 0
                    ? Math.Min(waitHintMs, 50)
                    : (_inFlightCount > 0 ? 50 : 250);

                WaitHandle.WaitAny(waitHandles, waitMs);
            }
        }
        catch (Exception ex)
        {
            AppDebugLog.Warn("AcessoRemoto", $"Loop de reprodução de áudio encerrado por erro: {ex.Message}");
        }
        finally
        {
            _jitterQueue.Clear();
            CloseWaveOut();
            FreeAllSlots();
        }
    }

    private bool EnsureWaveOutOpen(int sampleRate, int channels)
    {
        if (_hWaveOut != IntPtr.Zero && _openedSampleRate == sampleRate && _openedChannels == channels)
            return true;

        long now = Environment.TickCount64;
        if (_hWaveOut == IntPtr.Zero && _lastFailedOpenTick != 0 && (now - _lastFailedOpenTick) < ReopenBackoffMs)
            return false;

        if (_hWaveOut != IntPtr.Zero)
        {
            CloseWaveOut();
        }

        var wfx = new WaveFormatEx
        {
            FormatTag = WaveFormatPcm,
            Channels = (ushort)channels,
            SamplesPerSec = (uint)sampleRate,
            BitsPerSample = 16,
            BlockAlign = (ushort)(channels * sizeof(short)),
            AvgBytesPerSec = (uint)(sampleRate * channels * sizeof(short)),
            ExtraSize = 0
        };

        IntPtr eventHandle = _bufferDoneEvent.SafeWaitHandle.DangerousGetHandle();
        int mmRes = waveOutOpen(out IntPtr hwo, WaveMapper, ref wfx, eventHandle, IntPtr.Zero, CallbackEvent);
        if (mmRes != MmSysErrNoError || hwo == IntPtr.Zero)
        {
            _lastFailedOpenTick = now;
            if (!_localPlaybackUnavailable)
            {
                _localPlaybackUnavailable = true;
                AppDebugLog.Warn("AcessoRemoto", $"Falha ao abrir dispositivo de áudio local waveOut (MMRESULT={mmRes}).");
                try { _onLocalAvailabilityChanged?.Invoke(false); } catch { }
            }
            return false;
        }

        _hWaveOut = hwo;
        _openedSampleRate = sampleRate;
        _openedChannels = channels;
        _lastFailedOpenTick = 0;
        if (_localPlaybackUnavailable)
        {
            _localPlaybackUnavailable = false;
            try { _onLocalAvailabilityChanged?.Invoke(true); } catch { }
        }
        EnsureSlotsAllocated();
        return true;
    }

    private void EnsureSlotsAllocated()
    {
        int hdrSize = Marshal.SizeOf<WaveHdr>();
        for (int i = 0; i < SlotCount; i++)
        {
            if (_slots[i].HeaderPtr == IntPtr.Zero)
            {
                _slots[i].HeaderPtr = Marshal.AllocHGlobal(hdrSize);
            }
            if (_slots[i].DataPtr == IntPtr.Zero)
            {
                _slots[i].DataPtr = Marshal.AllocHGlobal(DefaultSlotCapacityBytes);
                _slots[i].DataCapacity = DefaultSlotCapacityBytes;
            }
        }
    }

    private bool SubmitFrameToFreeSlot(QueuedAudioFrame frame)
    {
        int freeIdx = -1;
        for (int i = 0; i < SlotCount; i++)
        {
            if (!_slots[i].InFlight)
            {
                freeIdx = i;
                break;
            }
        }

        if (freeIdx < 0 || _hWaveOut == IntPtr.Zero)
            return false;

        ref var slot = ref _slots[freeIdx];
        if (slot.IsPrepared)
        {
            _ = waveOutUnprepareHeader(_hWaveOut, slot.HeaderPtr, WaveHdrSize);
            slot.IsPrepared = false;
        }

        if (frame.ByteLength > slot.DataCapacity)
        {
            int newCap = Math.Max(frame.ByteLength, slot.DataCapacity * 2);
            if (slot.DataPtr != IntPtr.Zero)
                Marshal.FreeHGlobal(slot.DataPtr);
            slot.DataPtr = Marshal.AllocHGlobal(newCap);
            slot.DataCapacity = newCap;
        }

        Marshal.Copy(frame.RentedPcmBytes, 0, slot.DataPtr, frame.ByteLength);

        var hdr = new WaveHdr
        {
            Data = slot.DataPtr,
            BufferLength = (uint)frame.ByteLength,
            BytesRecorded = 0,
            User = IntPtr.Zero,
            Flags = 0,
            Loops = 0,
            Next = IntPtr.Zero,
            Reserved = IntPtr.Zero
        };
        Marshal.StructureToPtr(hdr, slot.HeaderPtr, fDeleteOld: false);

        int prepRes = waveOutPrepareHeader(_hWaveOut, slot.HeaderPtr, WaveHdrSize);
        if (prepRes != MmSysErrNoError)
        {
            HandleSubmitFailure($"waveOutPrepareHeader={prepRes}");
            return false;
        }
        slot.IsPrepared = true;

        int writeRes = waveOutWrite(_hWaveOut, slot.HeaderPtr, WaveHdrSize);
        if (writeRes != MmSysErrNoError)
        {
            _ = waveOutUnprepareHeader(_hWaveOut, slot.HeaderPtr, WaveHdrSize);
            slot.IsPrepared = false;
            HandleSubmitFailure($"waveOutWrite={writeRes}");
            return false;
        }

        _consecutiveSubmitFailures = 0;
        slot.InFlight = true;
        _inFlightCount++;
        return true;
    }

    private void HandleSubmitFailure(string detail)
    {
        CloseWaveOut();
        _consecutiveSubmitFailures++;
        if (_consecutiveSubmitFailures >= 2)
        {
            _lastFailedOpenTick = Environment.TickCount64;
            if (!_localPlaybackUnavailable)
            {
                _localPlaybackUnavailable = true;
                AppDebugLog.Warn("AcessoRemoto", $"Falha recorrente ao reproduzir áudio local waveOut ({detail}).");
                try { _onLocalAvailabilityChanged?.Invoke(false); } catch { }
            }
        }
    }

    private void ReclaimCompletedSlots()
    {
        if (_hWaveOut == IntPtr.Zero || _inFlightCount <= 0)
            return;

        for (int i = 0; i < SlotCount; i++)
        {
            ref var slot = ref _slots[i];
            if (!slot.InFlight || slot.HeaderPtr == IntPtr.Zero)
                continue;

            var hdr = Marshal.PtrToStructure<WaveHdr>(slot.HeaderPtr);
            if ((hdr.Flags & WhdrDone) != 0)
            {
                if (slot.IsPrepared)
                {
                    _ = waveOutUnprepareHeader(_hWaveOut, slot.HeaderPtr, WaveHdrSize);
                    slot.IsPrepared = false;
                }
                slot.InFlight = false;
                _inFlightCount = Math.Max(0, _inFlightCount - 1);
            }
        }
    }

    private void ResetWaveOutImmediate()
    {
        if (_hWaveOut == IntPtr.Zero)
            return;

        try
        {
            _ = waveOutReset(_hWaveOut);
        }
        catch
        {
        }

        for (int i = 0; i < SlotCount; i++)
        {
            ref var slot = ref _slots[i];
            if (slot.IsPrepared && slot.HeaderPtr != IntPtr.Zero)
            {
                try { _ = waveOutUnprepareHeader(_hWaveOut, slot.HeaderPtr, WaveHdrSize); } catch { }
                slot.IsPrepared = false;
            }
            slot.InFlight = false;
        }
        _inFlightCount = 0;
    }

    private void CloseWaveOut()
    {
        if (_hWaveOut == IntPtr.Zero)
            return;

        ResetWaveOutImmediate();

        try
        {
            _ = waveOutClose(_hWaveOut);
        }
        catch
        {
        }

        _hWaveOut = IntPtr.Zero;
        _openedSampleRate = 0;
        _openedChannels = 0;
    }

    private void FreeAllSlots()
    {
        for (int i = 0; i < SlotCount; i++)
        {
            if (_slots[i].HeaderPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_slots[i].HeaderPtr);
                _slots[i].HeaderPtr = IntPtr.Zero;
            }
            if (_slots[i].DataPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_slots[i].DataPtr);
                _slots[i].DataPtr = IntPtr.Zero;
            }
            _slots[i].DataCapacity = 0;
            _slots[i].InFlight = false;
            _slots[i].IsPrepared = false;
        }
        _inFlightCount = 0;
    }

    private struct WaveOutSlot
    {
        public IntPtr HeaderPtr;
        public IntPtr DataPtr;
        public int DataCapacity;
        public bool InFlight;
        public bool IsPrepared;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHdr
    {
        public IntPtr Data;
        public uint BufferLength;
        public uint BytesRecorded;
        public IntPtr User;
        public uint Flags;
        public uint Loops;
        public IntPtr Next;
        public IntPtr Reserved;
    }

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern int waveOutOpen(
        out IntPtr phwo,
        uint uDeviceID,
        ref WaveFormatEx pwfx,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern int waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern int waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern int waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern int waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern int waveOutClose(IntPtr hwo);
}
