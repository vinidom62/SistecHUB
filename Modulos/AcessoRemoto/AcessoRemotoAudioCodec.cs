using System.Buffers;
using System.Buffers.Binary;

namespace SistecHub.Modulos.AcessoRemoto;

internal enum AudioSampleFormat
{
    Pcm16,
    Pcm24,
    Pcm32,
    IeeeFloat32
}

internal delegate void AudioPcmFrameCallback(ReadOnlySpan<short> pcm16, bool sourceReportedSilent);

/// <summary>
/// Codec IMA-ADPCM (4 bits/sample) 100% em C# puro, sem dependências externas.
/// Cada bloco de áudio carrega o estado inicial do preditor (<c>predictor</c> + <c>stepIndex</c> por canal),
/// tornando cada pacote autossuficiente e resiliente a descartes por congestionamento.
/// </summary>
internal static class AcessoRemotoImaAdpcmCodec
{
    private static readonly int[] IndexTable =
    {
        -1, -1, -1, -1, 2, 4, 6, 8,
        -1, -1, -1, -1, 2, 4, 6, 8
    };

    private static readonly int[] StepTable =
    {
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
        19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
        50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
        130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
        337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
        876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
        2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
        5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
        15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
    };

    public static int GetEncodedByteCount(int channels, int samplesPerChannel)
    {
        if (channels is < 1 or > 2 || samplesPerChannel <= 0)
            return 0;

        int headerBytes = channels * 3; // int16 initialSample + byte stepIndex per channel
        int remaining = samplesPerChannel - 1;
        if (channels == 2)
            return headerBytes + remaining; // 1 byte per stereo sample (low=L, high=R)

        return headerBytes + ((remaining + 1) / 2); // 2 mono nibbles per byte
    }

    internal static int EncodeSample(short sample, ref int predictor, ref int stepIndex)
    {
        int step = StepTable[stepIndex];
        int diff = sample - predictor;
        int nibble = 0;
        if (diff < 0)
        {
            nibble = 8;
            diff = -diff;
        }

        int delta = step >> 3;
        if (diff >= step)
        {
            nibble |= 4;
            diff -= step;
            delta += step;
        }

        step >>= 1;
        if (diff >= step)
        {
            nibble |= 2;
            diff -= step;
            delta += step;
        }

        step >>= 1;
        if (diff >= step)
        {
            nibble |= 1;
            delta += step;
        }

        if ((nibble & 8) != 0)
            predictor -= delta;
        else
            predictor += delta;

        if (predictor > short.MaxValue)
            predictor = short.MaxValue;
        else if (predictor < short.MinValue)
            predictor = short.MinValue;

        stepIndex += IndexTable[nibble];
        if (stepIndex < 0)
            stepIndex = 0;
        else if (stepIndex > 88)
            stepIndex = 88;

        return nibble;
    }

    internal static short DecodeNibble(int nibble, ref int predictor, ref int stepIndex)
    {
        int step = StepTable[stepIndex];
        int delta = step >> 3;
        if ((nibble & 4) != 0)
            delta += step;
        if ((nibble & 2) != 0)
            delta += step >> 1;
        if ((nibble & 1) != 0)
            delta += step >> 2;

        if ((nibble & 8) != 0)
            predictor -= delta;
        else
            predictor += delta;

        if (predictor > short.MaxValue)
            predictor = short.MaxValue;
        else if (predictor < short.MinValue)
            predictor = short.MinValue;

        stepIndex += IndexTable[nibble & 0x0F];
        if (stepIndex < 0)
            stepIndex = 0;
        else if (stepIndex > 88)
            stepIndex = 88;

        return (short)predictor;
    }

    public static bool DecodeBlock(
        ReadOnlySpan<byte> encoded,
        int channels,
        int samplesPerChannel,
        Span<short> destinationPcm)
    {
        if (channels is < 1 or > 2 || samplesPerChannel <= 0)
            return false;

        int requiredEncodedBytes = GetEncodedByteCount(channels, samplesPerChannel);
        int totalSamples = samplesPerChannel * channels;
        if (encoded.Length < requiredEncodedBytes || destinationPcm.Length < totalSamples)
            return false;

        if (channels == 1)
        {
            int predictor = BinaryPrimitives.ReadInt16LittleEndian(encoded.Slice(0, 2));
            int stepIndex = Math.Clamp((int)encoded[2], 0, 88);
            destinationPcm[0] = (short)predictor;

            int inPos = 3;
            int outPos = 1;
            int remaining = samplesPerChannel - 1;
            while (remaining >= 2)
            {
                byte packed = encoded[inPos++];
                destinationPcm[outPos++] = DecodeNibble(packed & 0x0F, ref predictor, ref stepIndex);
                destinationPcm[outPos++] = DecodeNibble((packed >> 4) & 0x0F, ref predictor, ref stepIndex);
                remaining -= 2;
            }

            if (remaining == 1)
            {
                byte packed = encoded[inPos];
                destinationPcm[outPos] = DecodeNibble(packed & 0x0F, ref predictor, ref stepIndex);
            }

            return true;
        }
        else
        {
            int predL = BinaryPrimitives.ReadInt16LittleEndian(encoded.Slice(0, 2));
            int stepL = Math.Clamp((int)encoded[2], 0, 88);
            int predR = BinaryPrimitives.ReadInt16LittleEndian(encoded.Slice(3, 2));
            int stepR = Math.Clamp((int)encoded[5], 0, 88);

            destinationPcm[0] = (short)predL;
            destinationPcm[1] = (short)predR;

            int inPos = 6;
            int outPos = 2;
            for (int i = 1; i < samplesPerChannel; i++)
            {
                byte packed = encoded[inPos++];
                destinationPcm[outPos++] = DecodeNibble(packed & 0x0F, ref predL, ref stepL);
                destinationPcm[outPos++] = DecodeNibble((packed >> 4) & 0x0F, ref predR, ref stepR);
            }

            return true;
        }
    }

    public static bool DecodePayloadToPcm16(
        byte codec,
        byte channels,
        ushort samplesPerChannel,
        ReadOnlySpan<byte> payload,
        Span<short> destinationPcm)
    {
        if (channels is < 1 or > 2 || samplesPerChannel == 0)
            return false;

        int totalSamples = samplesPerChannel * channels;
        if (destinationPcm.Length < totalSamples)
            return false;

        if (codec == AcessoRemotoProtocol.AudioCodecImaAdpcm)
        {
            return DecodeBlock(payload, channels, samplesPerChannel, destinationPcm);
        }

        if (codec == AcessoRemotoProtocol.AudioCodecPcm16)
        {
            int requiredBytes = totalSamples * sizeof(short);
            if (payload.Length < requiredBytes)
                return false;

            for (int i = 0; i < totalSamples; i++)
            {
                destinationPcm[i] = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(i * 2, 2));
            }
            return true;
        }

        return false;
    }
}

/// <summary>
/// Codificador IMA-ADPCM com manutenção contínua do <c>stepIndex</c> entre frames consecutivos
/// (evitando transientes nas bordas de 20 ms) mantendo cada bloco 100% autossuficiente para o decoder.
/// </summary>
internal sealed class AcessoRemotoImaAdpcmEncoder
{
    private int _stepIndexLeft;
    private int _stepIndexRight;

    public void Reset()
    {
        _stepIndexLeft = 0;
        _stepIndexRight = 0;
    }

    public int EncodeBlock(ReadOnlySpan<short> interleavedPcm, int channels, Span<byte> destination)
    {
        if (channels is < 1 or > 2 || interleavedPcm.Length < channels || (interleavedPcm.Length % channels) != 0)
            return 0;

        int samplesPerChannel = interleavedPcm.Length / channels;
        int requiredBytes = AcessoRemotoImaAdpcmCodec.GetEncodedByteCount(channels, samplesPerChannel);
        if (destination.Length < requiredBytes)
            return 0;

        if (channels == 1)
        {
            int predictor = interleavedPcm[0];
            int stepIndex = Math.Clamp(_stepIndexLeft, 0, 88);
            BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(0, 2), (short)predictor);
            destination[2] = (byte)stepIndex;

            int outPos = 3;
            int i = 1;
            while (i + 1 < samplesPerChannel)
            {
                int n0 = AcessoRemotoImaAdpcmCodec.EncodeSample(interleavedPcm[i++], ref predictor, ref stepIndex);
                int n1 = AcessoRemotoImaAdpcmCodec.EncodeSample(interleavedPcm[i++], ref predictor, ref stepIndex);
                destination[outPos++] = (byte)((n0 & 0x0F) | ((n1 & 0x0F) << 4));
            }

            if (i < samplesPerChannel)
            {
                int n0 = AcessoRemotoImaAdpcmCodec.EncodeSample(interleavedPcm[i], ref predictor, ref stepIndex);
                destination[outPos++] = (byte)(n0 & 0x0F);
            }

            _stepIndexLeft = stepIndex;
            return outPos;
        }
        else
        {
            int predL = interleavedPcm[0];
            int stepL = Math.Clamp(_stepIndexLeft, 0, 88);
            int predR = interleavedPcm[1];
            int stepR = Math.Clamp(_stepIndexRight, 0, 88);

            BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(0, 2), (short)predL);
            destination[2] = (byte)stepL;
            BinaryPrimitives.WriteInt16LittleEndian(destination.Slice(3, 2), (short)predR);
            destination[5] = (byte)stepR;

            int outPos = 6;
            for (int i = 1; i < samplesPerChannel; i++)
            {
                int nL = AcessoRemotoImaAdpcmCodec.EncodeSample(interleavedPcm[i * 2], ref predL, ref stepL);
                int nR = AcessoRemotoImaAdpcmCodec.EncodeSample(interleavedPcm[i * 2 + 1], ref predR, ref stepR);
                destination[outPos++] = (byte)((nL & 0x0F) | ((nR & 0x0F) << 4));
            }

            _stepIndexLeft = stepL;
            _stepIndexRight = stepR;
            return outPos;
        }
    }
}

/// <summary>
/// Silence Gate inteligente: transmite imediatamente quando há sinal acima do limiar,
/// mantém um pequeno período de hangover (~240 ms) para evitar cortes secos/cliques e
/// zera completamente o consumo de banda (0 KB/s) durante silêncio contínuo.
/// </summary>
internal sealed class AcessoRemotoAudioSilenceGate
{
    public const int DefaultPeakThreshold = 24;
    public const int DefaultHangoverFrames = 12; // 12 x 20 ms = 240 ms

    private readonly int _peakThreshold;
    private readonly int _hangoverFrames;
    private bool _isActive;
    private int _silentFrames;

    public AcessoRemotoAudioSilenceGate(
        int peakThreshold = DefaultPeakThreshold,
        int hangoverFrames = DefaultHangoverFrames)
    {
        _peakThreshold = Math.Max(0, peakThreshold);
        _hangoverFrames = Math.Max(0, hangoverFrames);
    }

    public bool IsActive => _isActive;

    public void Reset()
    {
        _isActive = false;
        _silentFrames = 0;
    }

    public bool ShouldEmit(ReadOnlySpan<short> pcm16, bool sourceReportedSilent)
    {
        int peak = 0;
        if (!sourceReportedSilent)
        {
            for (int i = 0; i < pcm16.Length; i++)
            {
                int abs = Math.Abs((int)pcm16[i]);
                if (abs > peak)
                {
                    peak = abs;
                    if (peak > _peakThreshold)
                        break;
                }
            }
        }

        if (peak > _peakThreshold)
        {
            _isActive = true;
            _silentFrames = 0;
            return true;
        }

        if (!_isActive)
            return false;

        _silentFrames++;
        if (_silentFrames <= _hangoverFrames)
            return true;

        _isActive = false;
        return false;
    }
}

/// <summary>
/// Converte buffers nativos WASAPI (IEEE Float32, PCM16/24/32; mono/estéreo/multicanal; qualquer taxa)
/// para frames fixos PCM16 estéreo (ex.: 48 kHz / 20 ms = 960 samples/canal) com alocação mínima.
/// </summary>
internal sealed class AcessoRemotoAudioResampler
{
    public int TargetSampleRate { get; }
    public int FrameSamplesPerChannel { get; }

    private readonly short[] _frameBuffer;
    private int _frameFillSamples;
    private bool _frameHasNonSilentInput;

    // Estado para reamostragem contínua entre chunks WASAPI
    private float[] _stereoScratch = Array.Empty<float>();
    private float _prevLeft;
    private float _prevRight;
    private bool _hasPrev;
    private double _srcPos;

    // Estado para caminho rápido 2:1 (ex.: 96 kHz -> 48 kHz)
    private bool _hasOddPairSample;
    private float _oddLeft;
    private float _oddRight;

    public AcessoRemotoAudioResampler(
        int targetSampleRate = AcessoRemotoProtocol.DefaultAudioSampleRate,
        int frameSamplesPerChannel = AcessoRemotoProtocol.DefaultAudioSamplesPerChannel)
    {
        TargetSampleRate = Math.Clamp(targetSampleRate, 8000, 48000);
        FrameSamplesPerChannel = Math.Max(80, frameSamplesPerChannel);
        _frameBuffer = new short[FrameSamplesPerChannel * 2];
    }

    public void Reset()
    {
        _frameFillSamples = 0;
        _frameHasNonSilentInput = false;
        _prevLeft = 0f;
        _prevRight = 0f;
        _hasPrev = false;
        _srcPos = 0.0;
        _hasOddPairSample = false;
        _oddLeft = 0f;
        _oddRight = 0f;
    }

    public bool HasPendingPartialFrame => _frameFillSamples > 0;

    /// <summary>
    /// Completa com silêncio (zeros) um frame parcial acumulado no buffer e o emite imediatamente.
    /// Evita cortar ou prender sons curtos (notificações do Windows &lt; 20 ms ou caudas parciais)
    /// quando o motor WASAPI loopback entra em estado ocioso.
    /// </summary>
    public bool FlushPartialFrameWithSilence(AudioPcmFrameCallback onFrameReady)
    {
        if (_frameFillSamples <= 0)
            return false;

        int remaining = FrameSamplesPerChannel - _frameFillSamples;
        if (remaining > 0)
        {
            Array.Clear(_frameBuffer, _frameFillSamples * 2, remaining * 2);
        }

        bool frameSilent = !_frameHasNonSilentInput;
        _frameFillSamples = 0;
        _frameHasNonSilentInput = false;
        onFrameReady(_frameBuffer.AsSpan(), frameSilent);
        return true;
    }

    public void PushRawBuffer(
        ReadOnlySpan<byte> rawBytes,
        int sourceFrames,
        int sourceSampleRate,
        int sourceChannels,
        AudioSampleFormat sourceFormat,
        bool isSilent,
        AudioPcmFrameCallback onFrameReady)
    {
        if (sourceFrames <= 0 || sourceSampleRate <= 0 || sourceChannels <= 0)
            return;

        int bytesPerSample = sourceFormat switch
        {
            AudioSampleFormat.Pcm16 => 2,
            AudioSampleFormat.Pcm24 => 3,
            AudioSampleFormat.Pcm32 => 4,
            AudioSampleFormat.IeeeFloat32 => 4,
            _ => 0
        };
        if (bytesPerSample == 0)
            return;

        int stride = bytesPerSample * sourceChannels;
        if (!isSilent && rawBytes.Length < (long)sourceFrames * stride)
            return;

        // Caminho rápido 1: taxa nativa idêntica (48 kHz -> 48 kHz, caso padrão do Windows)
        if (sourceSampleRate == TargetSampleRate)
        {
            if (isSilent)
            {
                PushSilentTargetSamples(sourceFrames, onFrameReady);
                return;
            }

            for (int i = 0; i < sourceFrames; i++)
            {
                ExtractStereoSample(rawBytes, i * stride, sourceChannels, sourceFormat, out float l, out float r);
                PushTargetSample(FloatToPcm16(l), FloatToPcm16(r), nonSilent: true, onFrameReady);
            }
            return;
        }

        // Caminho rápido 2: 2x downsample com filtro box de 2 taps (ex.: 96 kHz -> 48 kHz)
        if (sourceSampleRate == TargetSampleRate * 2)
        {
            if (isSilent)
            {
                int totalPairs = (_hasOddPairSample ? 1 : 0) + sourceFrames;
                _hasOddPairSample = (totalPairs & 1) != 0;
                _oddLeft = 0f;
                _oddRight = 0f;
                PushSilentTargetSamples(totalPairs / 2, onFrameReady);
                return;
            }

            for (int i = 0; i < sourceFrames; i++)
            {
                ExtractStereoSample(rawBytes, i * stride, sourceChannels, sourceFormat, out float l, out float r);
                if (!_hasOddPairSample)
                {
                    _oddLeft = l;
                    _oddRight = r;
                    _hasOddPairSample = true;
                }
                else
                {
                    float avgL = (_oddLeft + l) * 0.5f;
                    float avgR = (_oddRight + r) * 0.5f;
                    _hasOddPairSample = false;
                    PushTargetSample(FloatToPcm16(avgL), FloatToPcm16(avgR), nonSilent: true, onFrameReady);
                }
            }
            return;
        }

        // Caminho geral: interpolação linear contínua entre chunks (ex.: 44.1 kHz -> 48 kHz)
        double step = (double)sourceSampleRate / TargetSampleRate;
        int neededFloats = sourceFrames * 2;
        if (_stereoScratch.Length < neededFloats)
        {
            _stereoScratch = new float[Math.Max(neededFloats, _stereoScratch.Length * 2)];
        }

        if (isSilent)
        {
            Array.Clear(_stereoScratch, 0, neededFloats);
        }
        else
        {
            for (int i = 0; i < sourceFrames; i++)
            {
                ExtractStereoSample(rawBytes, i * stride, sourceChannels, sourceFormat, out float l, out float r);
                _stereoScratch[i * 2] = l;
                _stereoScratch[i * 2 + 1] = r;
            }
        }

        if (!_hasPrev)
        {
            _prevLeft = _stereoScratch[0];
            _prevRight = _stereoScratch[1];
            _hasPrev = true;
        }

        while (_srcPos < sourceFrames - 1)
        {
            int idx = (int)Math.Floor(_srcPos);
            float frac = (float)(_srcPos - idx);

            float aL, aR;
            if (idx < 0)
            {
                aL = _prevLeft;
                aR = _prevRight;
            }
            else
            {
                aL = _stereoScratch[idx * 2];
                aR = _stereoScratch[idx * 2 + 1];
            }

            int nextIdx = idx + 1;
            float bL = _stereoScratch[nextIdx * 2];
            float bR = _stereoScratch[nextIdx * 2 + 1];

            float outL = aL + ((bL - aL) * frac);
            float outR = aR + ((bR - aR) * frac);
            PushTargetSample(FloatToPcm16(outL), FloatToPcm16(outR), nonSilent: !isSilent, onFrameReady);
            _srcPos += step;
        }

        _prevLeft = _stereoScratch[(sourceFrames - 1) * 2];
        _prevRight = _stereoScratch[(sourceFrames - 1) * 2 + 1];
        _srcPos -= sourceFrames;
    }

    private void PushSilentTargetSamples(int count, AudioPcmFrameCallback onFrameReady)
    {
        int remaining = count;
        while (remaining > 0)
        {
            int space = FrameSamplesPerChannel - _frameFillSamples;
            int toFill = Math.Min(remaining, space);
            Array.Clear(_frameBuffer, _frameFillSamples * 2, toFill * 2);
            _frameFillSamples += toFill;
            remaining -= toFill;

            if (_frameFillSamples >= FrameSamplesPerChannel)
            {
                bool frameSilent = !_frameHasNonSilentInput;
                _frameFillSamples = 0;
                _frameHasNonSilentInput = false;
                onFrameReady(_frameBuffer.AsSpan(), frameSilent);
            }
        }
    }

    private void PushTargetSample(short left, short right, bool nonSilent, AudioPcmFrameCallback onFrameReady)
    {
        int offset = _frameFillSamples * 2;
        _frameBuffer[offset] = left;
        _frameBuffer[offset + 1] = right;
        if (nonSilent)
            _frameHasNonSilentInput = true;

        _frameFillSamples++;
        if (_frameFillSamples >= FrameSamplesPerChannel)
        {
            bool frameSilent = !_frameHasNonSilentInput;
            _frameFillSamples = 0;
            _frameHasNonSilentInput = false;
            onFrameReady(_frameBuffer.AsSpan(), frameSilent);
        }
    }

    internal static short FloatToPcm16(float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
            return 0;

        float clamped = Math.Clamp(value, -1.0f, 1.0f);
        int scaled = (int)MathF.Round(clamped * 32767.0f);
        return (short)Math.Clamp(scaled, short.MinValue, short.MaxValue);
    }

    private static void ExtractStereoSample(
        ReadOnlySpan<byte> rawBytes,
        int frameOffset,
        int channels,
        AudioSampleFormat format,
        out float left,
        out float right)
    {
        if (channels == 1)
        {
            float mono = ReadChannelSample(rawBytes, frameOffset, 0, format);
            left = mono;
            right = mono;
            return;
        }

        if (channels == 2)
        {
            left = ReadChannelSample(rawBytes, frameOffset, 0, format);
            right = ReadChannelSample(rawBytes, frameOffset, 1, format);
            return;
        }

        if (channels == 4)
        {
            // Quadrafônico (FL=0, FR=1, BL=2, BR=3)
            float fl4 = ReadChannelSample(rawBytes, frameOffset, 0, format);
            float fr4 = ReadChannelSample(rawBytes, frameOffset, 1, format);
            float bl4 = ReadChannelSample(rawBytes, frameOffset, 2, format);
            float br4 = ReadChannelSample(rawBytes, frameOffset, 3, format);
            left = Math.Clamp((fl4 + (0.5f * bl4)) / 1.5f, -1.0f, 1.0f);
            right = Math.Clamp((fr4 + (0.5f * br4)) / 1.5f, -1.0f, 1.0f);
            return;
        }

        // Downmix padrão para multicanal (ex.: 5.1 / 7.1: FL=0, FR=1, FC=2, LFE=3, BL=4, BR=5, SL=6, SR=7)
        float fl = ReadChannelSample(rawBytes, frameOffset, 0, format);
        float fr = ReadChannelSample(rawBytes, frameOffset, 1, format);
        float fc = ReadChannelSample(rawBytes, frameOffset, 2, format);

        float sumL = fl + (0.7071f * fc);
        float sumR = fr + (0.7071f * fc);
        float weight = 1.7071f;

        if (channels >= 6)
        {
            sumL += 0.5f * ReadChannelSample(rawBytes, frameOffset, 4, format);
            sumR += 0.5f * ReadChannelSample(rawBytes, frameOffset, 5, format);
            weight += 0.5f;
        }

        if (channels >= 8)
        {
            sumL += 0.5f * ReadChannelSample(rawBytes, frameOffset, 6, format);
            sumR += 0.5f * ReadChannelSample(rawBytes, frameOffset, 7, format);
            weight += 0.5f;
        }

        float invWeight = 1.0f / weight;
        left = Math.Clamp(sumL * invWeight, -1.0f, 1.0f);
        right = Math.Clamp(sumR * invWeight, -1.0f, 1.0f);
    }

    private static float ReadChannelSample(ReadOnlySpan<byte> rawBytes, int frameOffset, int channelIndex, AudioSampleFormat format)
    {
        switch (format)
        {
            case AudioSampleFormat.IeeeFloat32:
            {
                int pos = frameOffset + (channelIndex * 4);
                return BinaryPrimitives.ReadSingleLittleEndian(rawBytes.Slice(pos, 4));
            }
            case AudioSampleFormat.Pcm16:
            {
                int pos = frameOffset + (channelIndex * 2);
                short s = BinaryPrimitives.ReadInt16LittleEndian(rawBytes.Slice(pos, 2));
                return s / 32768.0f;
            }
            case AudioSampleFormat.Pcm24:
            {
                int pos = frameOffset + (channelIndex * 3);
                int raw = rawBytes[pos] | (rawBytes[pos + 1] << 8) | (rawBytes[pos + 2] << 16);
                int signed = (raw << 8) >> 8;
                return signed / 8388608.0f;
            }
            case AudioSampleFormat.Pcm32:
            {
                int pos = frameOffset + (channelIndex * 4);
                int s = BinaryPrimitives.ReadInt32LittleEndian(rawBytes.Slice(pos, 4));
                return (float)(s / 2147483648.0);
            }
            default:
                return 0f;
        }
    }
}

internal readonly struct QueuedAudioFrame
{
    public readonly byte[] RentedPcmBytes;
    public readonly int ByteLength;
    public readonly int SampleRate;
    public readonly int Channels;
    public readonly long EnqueuedAtMs;

    public QueuedAudioFrame(byte[] rentedPcmBytes, int byteLength, int sampleRate, int channels, long enqueuedAtMs)
    {
        RentedPcmBytes = rentedPcmBytes;
        ByteLength = byteLength;
        SampleRate = sampleRate;
        Channels = channels;
        EnqueuedAtMs = enqueuedAtMs;
    }
}

/// <summary>
/// Fila de jitter com pré-buffer configurável (~60 ms), timeout para sons curtos (~55 ms) e
/// teto rígido de capacidade (~200 ms) com descarte automático do pacote mais antigo e devolução ao ArrayPool.
/// </summary>
internal sealed class AcessoRemotoAudioJitterQueue
{
    public const int DefaultPrebufferFrames = 3; // ~60 ms
    public const int DefaultPrebufferTimeoutMs = 55;
    public const int DefaultMaxQueuedFrames = 10; // ~200 ms

    private readonly object _sync = new();
    private readonly Queue<QueuedAudioFrame> _queue = new();
    private readonly int _prebufferFrames;
    private readonly int _prebufferTimeoutMs;
    private readonly int _maxQueuedFrames;
    private bool _isPrimed;

    public AcessoRemotoAudioJitterQueue(
        int prebufferFrames = DefaultPrebufferFrames,
        int prebufferTimeoutMs = DefaultPrebufferTimeoutMs,
        int maxQueuedFrames = DefaultMaxQueuedFrames)
    {
        _prebufferFrames = Math.Max(1, prebufferFrames);
        _prebufferTimeoutMs = Math.Max(10, prebufferTimeoutMs);
        _maxQueuedFrames = Math.Max(_prebufferFrames, maxQueuedFrames);
    }

    public int Count
    {
        get
        {
            lock (_sync)
                return _queue.Count;
        }
    }

    public bool IsPrimed
    {
        get
        {
            lock (_sync)
                return _isPrimed;
        }
    }

    public int Enqueue(byte[] rentedPcmBytes, int byteLength, int sampleRate, int channels, long nowMs)
    {
        int dropped = 0;
        lock (_sync)
        {
            while (_queue.Count >= _maxQueuedFrames)
            {
                var old = _queue.Dequeue();
                ArrayPool<byte>.Shared.Return(old.RentedPcmBytes);
                dropped++;
            }

            _queue.Enqueue(new QueuedAudioFrame(rentedPcmBytes, byteLength, sampleRate, channels, nowMs));
        }
        return dropped;
    }

    public bool TryDequeue(long nowMs, int inFlightBuffers, out QueuedAudioFrame frame, out int waitHintMs)
    {
        lock (_sync)
        {
            if (_queue.Count == 0)
            {
                if (inFlightBuffers == 0)
                    _isPrimed = false;

                frame = default;
                waitHintMs = -1;
                return false;
            }

            if (!_isPrimed)
            {
                if (_queue.Count >= _prebufferFrames)
                {
                    _isPrimed = true;
                }
                else
                {
                    var oldest = _queue.Peek();
                    long elapsed = nowMs - oldest.EnqueuedAtMs;
                    if (elapsed >= _prebufferTimeoutMs)
                    {
                        _isPrimed = true;
                    }
                    else
                    {
                        frame = default;
                        waitHintMs = (int)Math.Max(1, _prebufferTimeoutMs - elapsed);
                        return false;
                    }
                }
            }

            frame = _queue.Dequeue();
            waitHintMs = 0;
            return true;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            while (_queue.Count > 0)
            {
                var item = _queue.Dequeue();
                ArrayPool<byte>.Shared.Return(item.RentedPcmBytes);
            }
            _isPrimed = false;
        }
    }
}
