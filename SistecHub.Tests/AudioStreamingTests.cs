using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using SistecHub.Modulos.AcessoRemoto;
using Xunit;

namespace SistecHub.Tests;

public sealed class AudioStreamingTests
{
    [Fact]
    public void Protocol_RentAndBuildBinaryAudioPacket_RoundTripsAllFieldsAndReturnsPoolBuffer()
    {
        var payload = new byte[965];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)((i * 37) & 0xFF);

        var (rentedBuf, pktLen) = AcessoRemotoProtocol.RentAndBuildBinaryAudioPacket(
            codec: AcessoRemotoProtocol.AudioCodecImaAdpcm,
            channels: 2,
            sampleRate: 48000,
            sequence: 0x01020304u,
            samplesPerChannel: 960,
            payload: payload);

        try
        {
            Assert.Equal(AcessoRemotoProtocol.BinaryAudioHeaderSize + payload.Length, pktLen);

            Assert.True(AcessoRemotoProtocol.TryParseBinaryAudioPacketSlice(
                rentedBuf.AsSpan(0, pktLen),
                out byte codec,
                out byte channels,
                out ushort sampleRate,
                out uint sequence,
                out ushort samplesPerChannel,
                out int payloadOffset,
                out int payloadLength));

            Assert.Equal(AcessoRemotoProtocol.AudioCodecImaAdpcm, codec);
            Assert.Equal((byte)2, channels);
            Assert.Equal((ushort)48000, sampleRate);
            Assert.Equal(0x01020304u, sequence);
            Assert.Equal((ushort)960, samplesPerChannel);
            Assert.Equal(AcessoRemotoProtocol.BinaryAudioHeaderSize, payloadOffset);
            Assert.Equal(payload.Length, payloadLength);
            Assert.True(payload.AsSpan().SequenceEqual(rentedBuf.AsSpan(payloadOffset, payloadLength)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rentedBuf);
        }
    }

    [Fact]
    public void Protocol_TryParseBinaryAudioPacketSlice_RejectsTruncatedAndInvalidHeaders()
    {
        Assert.False(AcessoRemotoProtocol.TryParseBinaryAudioPacketSlice(
            ReadOnlySpan<byte>.Empty, out _, out _, out _, out _, out _, out _, out _));

        // Apenas cabeçalho sem payload
        var headerOnly = new byte[AcessoRemotoProtocol.BinaryAudioHeaderSize];
        headerOnly[0] = AcessoRemotoProtocol.OpAudio;
        headerOnly[1] = AcessoRemotoProtocol.AudioCodecImaAdpcm;
        headerOnly[2] = 2;
        BinaryPrimitives.WriteUInt16BigEndian(headerOnly.AsSpan(3, 2), 48000);
        BinaryPrimitives.WriteUInt16BigEndian(headerOnly.AsSpan(9, 2), 960);
        Assert.False(AcessoRemotoProtocol.TryParseBinaryAudioPacketSlice(
            headerOnly, out _, out _, out _, out _, out _, out _, out _));

        // Opcode errado
        var wrongOp = AcessoRemotoProtocol.BuildBinaryAudioPacket(
            AcessoRemotoProtocol.AudioCodecImaAdpcm, 2, 48000, 1, 960, new byte[] { 1, 2, 3 });
        wrongOp[0] = AcessoRemotoProtocol.OpFrame;
        Assert.False(AcessoRemotoProtocol.TryParseBinaryAudioPacketSlice(
            wrongOp, out _, out _, out _, out _, out _, out _, out _));

        // Canais inválidos (0 e 3)
        var badCh0 = AcessoRemotoProtocol.BuildBinaryAudioPacket(
            AcessoRemotoProtocol.AudioCodecImaAdpcm, 0, 48000, 1, 960, new byte[] { 1, 2, 3 });
        Assert.False(AcessoRemotoProtocol.TryParseBinaryAudioPacketSlice(
            badCh0, out _, out _, out _, out _, out _, out _, out _));

        var badCh3 = AcessoRemotoProtocol.BuildBinaryAudioPacket(
            AcessoRemotoProtocol.AudioCodecImaAdpcm, 3, 48000, 1, 960, new byte[] { 1, 2, 3 });
        Assert.False(AcessoRemotoProtocol.TryParseBinaryAudioPacketSlice(
            badCh3, out _, out _, out _, out _, out _, out _, out _));

        // Taxa inválida (< 8000)
        var badRate = AcessoRemotoProtocol.BuildBinaryAudioPacket(
            AcessoRemotoProtocol.AudioCodecImaAdpcm, 2, 4000, 1, 960, new byte[] { 1, 2, 3 });
        Assert.False(AcessoRemotoProtocol.TryParseBinaryAudioPacketSlice(
            badRate, out _, out _, out _, out _, out _, out _, out _));

        // SamplesPerChannel == 0
        var zeroSamples = AcessoRemotoProtocol.BuildBinaryAudioPacket(
            AcessoRemotoProtocol.AudioCodecImaAdpcm, 2, 48000, 1, 0, new byte[] { 1, 2, 3 });
        Assert.False(AcessoRemotoProtocol.TryParseBinaryAudioPacketSlice(
            zeroSamples, out _, out _, out _, out _, out _, out _, out _));
    }

    [Fact]
    public void Protocol_AudioControlMessages_SerializeAndDeserializeExpectedJson()
    {
        var req = new AcessoRemotoMessage
        {
            Type = AcessoRemotoProtocol.TypeAudioSettings,
            AudioEnabled = false
        };
        string reqJson = JsonSerializer.Serialize(req);
        Assert.Contains("\"type\":\"audio_settings\"", reqJson);
        Assert.Contains("\"audio_enabled\":false", reqJson);
        Assert.DoesNotContain("\"audio_available\"", reqJson);

        var parsedReq = JsonSerializer.Deserialize<AcessoRemotoMessage>(reqJson);
        Assert.NotNull(parsedReq);
        Assert.Equal(AcessoRemotoProtocol.TypeAudioSettings, parsedReq!.Type);
        Assert.False(parsedReq.AudioEnabled);

        var status = new AcessoRemotoMessage
        {
            Type = AcessoRemotoProtocol.TypeAudioSettingsStatus,
            AudioEnabled = true,
            AudioAvailable = false,
            SupportsAudio = true,
            Message = "Sem placa de som"
        };
        string statusJson = JsonSerializer.Serialize(status);
        var parsedStatus = JsonSerializer.Deserialize<AcessoRemotoMessage>(statusJson);
        Assert.NotNull(parsedStatus);
        Assert.Equal(AcessoRemotoProtocol.TypeAudioSettingsStatus, parsedStatus!.Type);
        Assert.True(parsedStatus.AudioEnabled);
        Assert.False(parsedStatus.AudioAvailable);
        Assert.True(parsedStatus.SupportsAudio);
        Assert.Equal("Sem placa de som", parsedStatus.Message);
    }

    [Fact]
    public void ImaAdpcm_Stereo48kHzSineWave_PreservesHighSnr()
    {
        const int sampleRate = 48000;
        const int channels = 2;
        const int samplesPerChannel = 960; // 20 ms
        var pcmIn = new short[samplesPerChannel * channels];

        for (int i = 0; i < samplesPerChannel; i++)
        {
            double t = i / (double)sampleRate;
            pcmIn[i * 2] = (short)Math.Round(Math.Sin(2.0 * Math.PI * 440.0 * t) * 20000.0);
            pcmIn[i * 2 + 1] = (short)Math.Round(Math.Sin(2.0 * Math.PI * 880.0 * t) * 16000.0);
        }

        var encoder = new AcessoRemotoImaAdpcmEncoder();
        int encodedSize = AcessoRemotoImaAdpcmCodec.GetEncodedByteCount(channels, samplesPerChannel);
        Assert.Equal(965, encodedSize);

        var encoded = new byte[encodedSize];
        int written = encoder.EncodeBlock(pcmIn, channels, encoded);
        Assert.Equal(encodedSize, written);

        var pcmOut = new short[pcmIn.Length];
        Assert.True(AcessoRemotoImaAdpcmCodec.DecodeBlock(encoded, channels, samplesPerChannel, pcmOut));

        double snrDb = ComputeSnrDb(pcmIn, pcmOut);
        Assert.True(snrDb > 25.0, $"SNR esperado > 25 dB para senoide estéreo 48 kHz (cold-start), obtido {snrDb:F2} dB");
    }

    [Theory]
    [InlineData(640)] // par (20 ms @ 32 kHz)
    [InlineData(641)] // ímpar (testa último nibble solto)
    public void ImaAdpcm_Mono32kHzSineWave_RoundTripsOddAndEvenSampleCounts(int samplesPerChannel)
    {
        const int sampleRate = 32000;
        var pcmIn = new short[samplesPerChannel];
        for (int i = 0; i < samplesPerChannel; i++)
        {
            double t = i / (double)sampleRate;
            pcmIn[i] = (short)Math.Round(Math.Sin(2.0 * Math.PI * 660.0 * t) * 18000.0);
        }

        var encoder = new AcessoRemotoImaAdpcmEncoder();
        int encodedSize = AcessoRemotoImaAdpcmCodec.GetEncodedByteCount(1, samplesPerChannel);
        var encoded = new byte[encodedSize];
        int written = encoder.EncodeBlock(pcmIn, 1, encoded);
        Assert.Equal(encodedSize, written);

        var pcmOut = new short[samplesPerChannel];
        Assert.True(AcessoRemotoImaAdpcmCodec.DecodeBlock(encoded, 1, samplesPerChannel, pcmOut));

        double snrDb = ComputeSnrDb(pcmIn, pcmOut);
        Assert.True(snrDb > 20.0, $"SNR mono esperado > 20 dB (cold-start, samples={samplesPerChannel}), obtido {snrDb:F2} dB");
    }

    [Fact]
    public void ImaAdpcm_SimulatedPacketLoss_NextPacketDecodesCleanlyWithoutDrift()
    {
        const int sampleRate = 48000;
        const int channels = 2;
        const int samplesPerChannel = 960;

        var encoder = new AcessoRemotoImaAdpcmEncoder();
        var encodedFrames = new List<byte[]>();
        var originalFrames = new List<short[]>();

        for (int frameIdx = 0; frameIdx < 5; frameIdx++)
        {
            var pcm = new short[samplesPerChannel * channels];
            for (int i = 0; i < samplesPerChannel; i++)
            {
                int globalSample = frameIdx * samplesPerChannel + i;
                double t = globalSample / (double)sampleRate;
                pcm[i * 2] = (short)Math.Round(Math.Sin(2.0 * Math.PI * 500.0 * t) * 22000.0);
                pcm[i * 2 + 1] = (short)Math.Round(Math.Cos(2.0 * Math.PI * 750.0 * t) * 22000.0);
            }
            var enc = new byte[AcessoRemotoImaAdpcmCodec.GetEncodedByteCount(channels, samplesPerChannel)];
            Assert.Equal(enc.Length, encoder.EncodeBlock(pcm, channels, enc));
            originalFrames.Add(pcm);
            encodedFrames.Add(enc);
        }

        // Simula perda dos pacotes 1 e 2 e decodifica diretamente o pacote 4 sem estado anterior
        var decodedFrame4 = new short[samplesPerChannel * channels];
        Assert.True(AcessoRemotoImaAdpcmCodec.DecodeBlock(encodedFrames[4], channels, samplesPerChannel, decodedFrame4));

        double snrDb = ComputeSnrDb(originalFrames[4], decodedFrame4);
        Assert.True(snrDb > 38.0, $"Pacote após perda deve decodificar limpo em regime contínuo (> 38 dB), obtido {snrDb:F2} dB");
    }

    [Fact]
    public void ImaAdpcm_DecodePayloadToPcm16_SupportsPcm16AndRejectsCorruptOrUnsupportedCodecs()
    {
        var pcmExpected = new short[] { 1000, -1000, 12345, -23456 };
        var rawPcm = new byte[pcmExpected.Length * 2];
        for (int i = 0; i < pcmExpected.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(rawPcm.AsSpan(i * 2, 2), pcmExpected[i]);

        var decoded = new short[pcmExpected.Length];
        Assert.True(AcessoRemotoImaAdpcmCodec.DecodePayloadToPcm16(
            AcessoRemotoProtocol.AudioCodecPcm16, 2, 2, rawPcm, decoded));
        Assert.Equal(pcmExpected, decoded);

        // Codec não suportado (ex.: Opus futuro)
        Assert.False(AcessoRemotoImaAdpcmCodec.DecodePayloadToPcm16(
            AcessoRemotoProtocol.AudioCodecOpus, 2, 2, rawPcm, decoded));

        // Payload truncado
        Assert.False(AcessoRemotoImaAdpcmCodec.DecodePayloadToPcm16(
            AcessoRemotoProtocol.AudioCodecImaAdpcm, 2, 960, new byte[10], new short[1920]));
    }

    [Fact]
    public void Resampler_48kHzFloat32Stereo_ProducesExact20msFrames()
    {
        var resampler = new AcessoRemotoAudioResampler(48000, 960);
        const int inputFrames = 1920; // 40 ms -> deve emitir 2 frames exatos de 960 samples
        var raw = new byte[inputFrames * 2 * 4];
        for (int i = 0; i < inputFrames; i++)
        {
            float sampleL = 0.5f;
            float sampleR = -0.25f;
            BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 8, 4), sampleL);
            BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 8 + 4, 4), sampleR);
        }

        int frameCount = 0;
        short firstL = 0;
        short firstR = 0;
        resampler.PushRawBuffer(raw, inputFrames, 48000, 2, AudioSampleFormat.IeeeFloat32, isSilent: false, (pcm, silent) =>
        {
            Assert.False(silent);
            Assert.Equal(1920, pcm.Length);
            if (frameCount == 0)
            {
                firstL = pcm[0];
                firstR = pcm[1];
            }
            frameCount++;
        });

        Assert.Equal(2, frameCount);
        Assert.InRange(firstL, (short)16300, (short)16400);
        Assert.InRange(firstR, (short)-8250, (short)-8150);
    }

    [Theory]
    [InlineData(96000, 960, 100)] // 1s @ 96 kHz em chunks de 10 ms -> exatamente 50 frames de 20 ms
    [InlineData(44100, 441, 100)] // 1s @ 44.1 kHz em chunks de 10 ms -> ~50 frames de 20 ms
    public void Resampler_96kHzAnd44100To48kHz_PreservesDurationAcrossChunkBoundaries(
        int srcRate,
        int chunkFrames,
        int chunkCount)
    {
        var resampler = new AcessoRemotoAudioResampler(48000, 960);
        var raw = new byte[chunkFrames * 2 * 4];
        int emittedFrames = 0;
        int sampleIndex = 0;

        for (int c = 0; c < chunkCount; c++)
        {
            for (int i = 0; i < chunkFrames; i++)
            {
                double t = sampleIndex++ / (double)srcRate;
                float val = (float)(Math.Sin(2.0 * Math.PI * 440.0 * t) * 0.6);
                BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 8, 4), val);
                BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 8 + 4, 4), val);
            }

            resampler.PushRawBuffer(raw, chunkFrames, srcRate, 2, AudioSampleFormat.IeeeFloat32, isSilent: false, (pcm, silent) =>
            {
                Assert.False(silent);
                Assert.Equal(1920, pcm.Length);
                emittedFrames++;
            });
        }

        Assert.InRange(emittedFrames, 49, 50);
    }

    [Fact]
    public void Resampler_Multichannel51AndPcmFormats_DownmixesSafelyWithoutClipping()
    {
        var resampler = new AcessoRemotoAudioResampler(48000, 960);

        // 5.1 (6 canais) Float32 saturado no topo: não pode estourar ou inverter sinal
        var raw51 = new byte[960 * 6 * 4];
        for (int i = 0; i < 960; i++)
        {
            for (int ch = 0; ch < 6; ch++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(raw51.AsSpan((i * 6 + ch) * 4, 4), 1.0f);
            }
        }

        int frames51 = 0;
        resampler.PushRawBuffer(raw51, 960, 48000, 6, AudioSampleFormat.IeeeFloat32, isSilent: false, (pcm, _) =>
        {
            frames51++;
            Assert.True(pcm[0] > 20000);
            Assert.True(pcm[1] > 20000);
        });
        Assert.Equal(1, frames51);

        // PCM 24-bit mono -> estéreo
        var raw24 = new byte[960 * 3];
        for (int i = 0; i < 960; i++)
        {
            // +0.5 full scale em 24-bit signed = 0x400000
            raw24[i * 3] = 0x00;
            raw24[i * 3 + 1] = 0x00;
            raw24[i * 3 + 2] = 0x40;
        }

        int frames24 = 0;
        resampler.PushRawBuffer(raw24, 960, 48000, 1, AudioSampleFormat.Pcm24, isSilent: false, (pcm, _) =>
        {
            frames24++;
            Assert.Equal(pcm[0], pcm[1]);
            Assert.InRange(pcm[0], (short)16300, (short)16400);
        });
        Assert.Equal(1, frames24);
    }

    [Fact]
    public void Resampler_FlushPartialFrameWithSilence_EmitsShortNotificationWithoutTruncation()
    {
        var resampler = new AcessoRemotoAudioResampler(48000, 960);
        const int shortFrames = 480; // 10 ms (< 1 frame de 20 ms)
        var raw = new byte[shortFrames * 2 * 4];
        for (int i = 0; i < shortFrames; i++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 8, 4), 0.5f);
            BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(i * 8 + 4, 4), -0.5f);
        }

        int emittedDuringPush = 0;
        resampler.PushRawBuffer(raw, shortFrames, 48000, 2, AudioSampleFormat.IeeeFloat32, isSilent: false, (_, _) => emittedDuringPush++);
        Assert.Equal(0, emittedDuringPush);
        Assert.True(resampler.HasPendingPartialFrame);

        int emittedOnFlush = 0;
        short firstSampleL = 0;
        short tailSampleL = -1;
        bool flushed = resampler.FlushPartialFrameWithSilence((pcm, silent) =>
        {
            Assert.False(silent);
            Assert.Equal(1920, pcm.Length);
            firstSampleL = pcm[0];
            tailSampleL = pcm[(shortFrames + 10) * 2];
            emittedOnFlush++;
        });

        Assert.True(flushed);
        Assert.Equal(1, emittedOnFlush);
        Assert.False(resampler.HasPendingPartialFrame);
        Assert.InRange(firstSampleL, (short)16300, (short)16400);
        Assert.Equal((short)0, tailSampleL);

        // Chamar novamente sem amostras pendentes não deve emitir nada
        Assert.False(resampler.FlushPartialFrameWithSilence((_, _) => emittedOnFlush++));
        Assert.Equal(1, emittedOnFlush);
    }

    [Fact]
    public void Resampler_Quad4ChannelDownmix_PreservesLeftRightSeparation()
    {
        var resampler = new AcessoRemotoAudioResampler(48000, 960);
        var rawQuad = new byte[960 * 4 * 4];
        for (int i = 0; i < 960; i++)
        {
            // FL=0, FR=0, BL=1.0, BR=0.0 -> apenas canal esquerdo deve ter sinal
            BinaryPrimitives.WriteSingleLittleEndian(rawQuad.AsSpan((i * 4 + 2) * 4, 4), 1.0f);
        }

        int frames = 0;
        resampler.PushRawBuffer(rawQuad, 960, 48000, 4, AudioSampleFormat.IeeeFloat32, isSilent: false, (pcm, silent) =>
        {
            Assert.False(silent);
            Assert.True(pcm[0] > 10000);
            Assert.Equal((short)0, pcm[1]);
            frames++;
        });
        Assert.Equal(1, frames);
    }

    [Fact]
    public void SilenceGate_SuppressesSustainedSilenceAndWakesImmediatelyOnSignal()
    {
        var gate = new AcessoRemotoAudioSilenceGate(peakThreshold: 24, hangoverFrames: 3);
        var silence = new short[1920];
        var lowNoise = new short[1920];
        lowNoise[10] = 10;
        var active = new short[1920];
        active[5] = short.MinValue; // Verifica ausência de OverflowException em Math.Abs(short.MinValue)

        // Silêncio inicial -> 0 pacotes enviados
        Assert.False(gate.ShouldEmit(silence, sourceReportedSilent: true));
        Assert.False(gate.ShouldEmit(lowNoise, sourceReportedSilent: false));
        Assert.False(gate.IsActive);

        // Sinal ativo -> desperta imediatamente
        Assert.True(gate.ShouldEmit(active, sourceReportedSilent: false));
        Assert.True(gate.IsActive);

        // Hangover de 3 frames silenciosos ainda emite para evitar clique
        Assert.True(gate.ShouldEmit(silence, sourceReportedSilent: true));
        Assert.True(gate.ShouldEmit(silence, sourceReportedSilent: false));
        Assert.True(gate.ShouldEmit(lowNoise, sourceReportedSilent: false));

        // 4º frame silencioso -> entra em modo 0 KB/s
        Assert.False(gate.ShouldEmit(silence, sourceReportedSilent: true));
        Assert.False(gate.IsActive);

        // Novo sinal -> desperta imediatamente de novo
        Assert.True(gate.ShouldEmit(active, sourceReportedSilent: false));
        Assert.True(gate.IsActive);
    }

    [Fact]
    public void JitterQueue_PrebuffersWaitsForShortSoundTimeoutAndCapsOverflow()
    {
        var queue = new AcessoRemotoAudioJitterQueue(prebufferFrames: 3, prebufferTimeoutMs: 55, maxQueuedFrames: 4);

        // 1º e 2º frames ainda não completam o pré-buffer imediatamente
        queue.Enqueue(ArrayPool<byte>.Shared.Rent(64), 64, 48000, 2, nowMs: 1000);
        Assert.False(queue.TryDequeue(nowMs: 1010, inFlightBuffers: 0, out _, out int waitHint));
        Assert.Equal(45, waitHint);

        // Após atingir timeout de som curto (55 ms), libera mesmo com apenas 1 frame!
        Assert.True(queue.TryDequeue(nowMs: 1055, inFlightBuffers: 0, out var shortFrame, out _));
        ArrayPool<byte>.Shared.Return(shortFrame.RentedPcmBytes);

        // Esvazia com inFlight=0 -> desarma pré-buffer
        Assert.False(queue.TryDequeue(nowMs: 1060, inFlightBuffers: 0, out _, out _));
        Assert.False(queue.IsPrimed);

        // Teto rígido de 4 frames: enfileirar 6 frames deve descartar os 2 mais antigos
        int totalDropped = 0;
        for (int i = 1; i <= 6; i++)
        {
            var buf = ArrayPool<byte>.Shared.Rent(64);
            buf[0] = (byte)i;
            totalDropped += queue.Enqueue(buf, 64, 48000, 2, nowMs: 2000 + i);
        }

        Assert.Equal(2, totalDropped);
        Assert.Equal(4, queue.Count);

        // Como há >= 3 frames, pré-buffer ativa imediatamente e entrega em ordem (3, 4, 5, 6)
        for (byte expected = 3; expected <= 6; expected++)
        {
            Assert.True(queue.TryDequeue(nowMs: 2010, inFlightBuffers: 1, out var f, out _));
            Assert.Equal(expected, f.RentedPcmBytes[0]);
            ArrayPool<byte>.Shared.Return(f.RentedPcmBytes);
        }

        queue.Clear();
        Assert.Equal(0, queue.Count);
        Assert.False(queue.IsPrimed);
    }

    private static double ComputeSnrDb(ReadOnlySpan<short> original, ReadOnlySpan<short> reconstructed)
    {
        double signalPower = 0;
        double noisePower = 0;
        for (int i = 0; i < original.Length; i++)
        {
            double s = original[i];
            double err = original[i] - reconstructed[i];
            signalPower += s * s;
            noisePower += err * err;
        }

        if (noisePower <= 1e-9)
            return 100.0;

        return 10.0 * Math.Log10(signalPower / noisePower);
    }
}
