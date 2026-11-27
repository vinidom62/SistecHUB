using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Serialization;

namespace SistecHub.Modulos.AcessoRemoto;

internal static class AcessoRemotoProtocol
{
    public const byte OpFrame = 0x01; // Host -> Viewer (Screen Frame)
    public const byte OpInput = 0x02; // Viewer -> Host (Input Event)
    public const byte OpCursor = 0x03; // Host -> Viewer (Cursor Update: shape, coords, client active)
    public const byte OpFrameTiles = 0x04; // Host -> Viewer (Dirty Tiles Screen Frame)
    public const byte OpFileChunk = 0x05; // Bidirectional (Binary File/Clipboard Chunk)
    public const byte OpPing = 0x06; // Viewer -> Host (Latency Probe)
    public const byte OpPong = 0x07; // Host -> Viewer (Latency Echo)
    public const byte OpFileAck = 0x08; // Bidirectional (Binary File/Clipboard Chunk ACK + RTT Telemetry)
    public const byte OpAudio = 0x09; // Host -> Viewer (Audio Stream Packet)

    public const byte AudioCodecPcm16 = 0x01;
    public const byte AudioCodecImaAdpcm = 0x02;
    public const byte AudioCodecOpus = 0x03;

    public const int DefaultAudioSampleRate = 48000;
    public const int DefaultAudioChannels = 2;
    public const int DefaultAudioFrameMs = 20;
    public const int DefaultAudioSamplesPerChannel = (DefaultAudioSampleRate * DefaultAudioFrameMs) / 1000; // 960

    public const byte FileSubTypeUpload = 0x01;
    public const byte FileSubTypeDownload = 0x02;
    public const byte FileSubTypeClipboard = 0x03;

    public const byte FileFlagIsLast = 0x01;
    public const byte FileFlagSuppressList = 0x02;
    public const byte FileFlagAutoExtract = 0x04;

    public const byte FileAckFlagUserInputActive = 0x01;

    public const byte InputMouseMove = 0x01;
    public const byte InputMouseDown = 0x02;
    public const byte InputMouseUp = 0x03;
    public const byte InputMouseWheel = 0x04;
    public const byte InputKeyDown = 0x05;
    public const byte InputKeyUp = 0x06;
    public const byte InputSpecialCad = 0x07; // Ctrl+Alt+Del

    public const string TypeRegisterHost = "register_host";
    public const string TypeHostRegistered = "host_registered";
    public const string TypeConnectViewer = "connect_viewer";
    public const string TypeViewerConnected = "viewer_connected";
    public const string TypeRegisterHostFile = "register_host_file";
    public const string TypeHostFileRegistered = "host_file_registered";
    public const string TypeConnectViewerFile = "connect_viewer_file";
    public const string TypeViewerFileConnected = "viewer_file_connected";
    public const string TypeSessionStarted = "session_started";
    public const string TypeSessionEnded = "session_ended";
    public const string TypeError = "error";

    public const string TypeMonitorsList = "monitors_list";
    public const string TypeSelectMonitor = "select_monitor";
    public const string TypeBlockInput = "block_input";
    public const string TypeBlockInputStatus = "block_input_status";
    public const string TypeTechnicianInputBlocked = "technician_input_blocked";
    public const string TypeQuickAction = "quick_action";
    public const string TypeChatMessage = "chat_message";
    public const string TypeTechnicianInfo = "technician_info";
    public const string TypeAccessRequest = "access_request";
    public const string TypeAccessResponse = "access_response";
    public const string TypeAuthPassword = "auth_password";
    public const string TypeAuthPasswordResult = "auth_password_result";
    public const string TypeFsList = "fs_list";
    public const string TypeFsListRes = "fs_list_res";
    public const string TypeFsDownloadStart = "fs_download_start";
    public const string TypeFsDownloadChunk = "fs_download_chunk";
    public const string TypeFsUploadChunk = "fs_upload_chunk";
    public const string TypeFsDelete = "fs_delete";
    public const string TypeFsMkdir = "fs_mkdir";
    public const string TypeFsTransferCancel = "fs_transfer_cancel";
    public const string TypeVideoSettings = "video_settings";
    public const string TypeVideoSettingsStatus = "video_settings_status";
    public const string TypeAudioSettings = "audio_settings";
    public const string TypeAudioSettingsStatus = "audio_settings_status";
    public const string TypeConfigUpdated = "config_updated";

    public const string TypeClipboardText = "clipboard_text";
    public const string TypeClipboardFilesAdvertisement = "clipboard_files_ad";
    public const string TypeClipboardFileRequest = "clipboard_file_req";
    public const string TypeClipboardFileChunk = "clipboard_file_chunk";

    public const string TypeCursorUpdate = "cursor_update";
    public const string TypeLatencyPing = "latency_ping";
    public const string TypeLatencyPong = "latency_pong";

    public const int DefaultFileChunkSize = 64 * 1024; // 64 KB (modo reserva / canal principal)
    public const int DedicatedFileChunkSize = 256 * 1024; // 256 KB (canal dedicado de arquivos)
    public const int DedicatedWebSocketBufferSize = 260 * 1024; // 260 KB (acomoda chunk 256 KB + cabeçalho em 1 syscall)
    public const int BinaryFileChunkHeaderSize = 31;
    public const int BinaryFileAckHeaderSize = 17;
    public const int BinaryAudioHeaderSize = 11;

    public static float ComputeManualVideoScaleFactor(int quality, float? requestedScale = null)
    {
        if (requestedScale.HasValue && !float.IsNaN(requestedScale.Value) && !float.IsInfinity(requestedScale.Value))
            return Math.Clamp(requestedScale.Value, 0.50f, 1.0f);

        if (quality <= 30)
            return 0.70f;
        if (quality <= 45)
            return 0.85f;
        return 1.0f;
    }

    public static Uri BuildFileChannelUri(Uri mainUri)
    {
        var path = mainUri.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/remoto-ws", StringComparison.OrdinalIgnoreCase) &&
            !path.EndsWith("/ws", StringComparison.OrdinalIgnoreCase))
        {
            return mainUri;
        }

        var builder = new UriBuilder(mainUri)
        {
            Path = path + "-file"
        };
        if (mainUri.IsDefaultPort)
            builder.Port = -1;
        return builder.Uri;
    }

    public static byte[] BuildBinaryFileChunkPacket(
        byte subType,
        bool isLast,
        bool suppressList,
        bool autoExtract,
        long offset,
        long totalSize,
        int fileIndex,
        string? transferId,
        string? pathOrName,
        ReadOnlySpan<byte> payload)
    {
        int totalLen = ComputeBinaryFileChunkPacketLength(transferId, pathOrName, payload.Length, out int tidLen, out int pathLen);
        var packet = new byte[totalLen];
        WriteBinaryFileChunkPacket(
            packet.AsSpan(),
            subType,
            isLast,
            suppressList,
            autoExtract,
            offset,
            totalSize,
            fileIndex,
            transferId,
            tidLen,
            pathOrName,
            pathLen,
            payload);
        return packet;
    }

    /// <summary>
    /// Monta um pacote binário OpFileChunk em um buffer alugado de <see cref="ArrayPool{T}.Shared"/>,
    /// evitando alocações na Large Object Heap (LOH) para chunks de 256 KB.
    /// O chamador DEVE devolver <c>Buffer</c> ao <see cref="ArrayPool{T}.Shared"/> após o envio.
    /// </summary>
    public static (byte[] Buffer, int Length) RentAndBuildBinaryFileChunkPacket(
        byte subType,
        bool isLast,
        bool suppressList,
        bool autoExtract,
        long offset,
        long totalSize,
        int fileIndex,
        string? transferId,
        string? pathOrName,
        ReadOnlySpan<byte> payload)
    {
        int totalLen = ComputeBinaryFileChunkPacketLength(transferId, pathOrName, payload.Length, out int tidLen, out int pathLen);
        var buffer = ArrayPool<byte>.Shared.Rent(totalLen);
        WriteBinaryFileChunkPacket(
            buffer.AsSpan(0, totalLen),
            subType,
            isLast,
            suppressList,
            autoExtract,
            offset,
            totalSize,
            fileIndex,
            transferId,
            tidLen,
            pathOrName,
            pathLen,
            payload);
        return (buffer, totalLen);
    }

    private static int ComputeBinaryFileChunkPacketLength(
        string? transferId,
        string? pathOrName,
        int payloadLength,
        out int tidLen,
        out int pathLen)
    {
        tidLen = string.IsNullOrEmpty(transferId)
            ? 0
            : Math.Min(Encoding.UTF8.GetByteCount(transferId), ushort.MaxValue);
        pathLen = string.IsNullOrEmpty(pathOrName)
            ? 0
            : Math.Min(Encoding.UTF8.GetByteCount(pathOrName), ushort.MaxValue);
        return BinaryFileChunkHeaderSize + tidLen + pathLen + payloadLength;
    }

    private static void WriteBinaryFileChunkPacket(
        Span<byte> span,
        byte subType,
        bool isLast,
        bool suppressList,
        bool autoExtract,
        long offset,
        long totalSize,
        int fileIndex,
        string? transferId,
        int tidLen,
        string? pathOrName,
        int pathLen,
        ReadOnlySpan<byte> payload)
    {
        span[0] = OpFileChunk;
        span[1] = subType;
        byte flags = 0;
        if (isLast) flags |= FileFlagIsLast;
        if (suppressList) flags |= FileFlagSuppressList;
        if (autoExtract) flags |= FileFlagAutoExtract;
        span[2] = flags;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(3, 8), offset);
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(11, 8), totalSize);
        BinaryPrimitives.WriteInt32BigEndian(span.Slice(19, 4), fileIndex);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(23, 2), (ushort)tidLen);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(25, 2), (ushort)pathLen);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(27, 4), (uint)payload.Length);

        int pos = BinaryFileChunkHeaderSize;
        if (tidLen > 0 && !string.IsNullOrEmpty(transferId))
        {
            if (Encoding.UTF8.GetByteCount(transferId) == tidLen)
            {
                Encoding.UTF8.GetBytes(transferId.AsSpan(), span.Slice(pos, tidLen));
            }
            else
            {
                Encoding.UTF8.GetBytes(transferId).AsSpan(0, tidLen).CopyTo(span.Slice(pos, tidLen));
            }
            pos += tidLen;
        }
        if (pathLen > 0 && !string.IsNullOrEmpty(pathOrName))
        {
            if (Encoding.UTF8.GetByteCount(pathOrName) == pathLen)
            {
                Encoding.UTF8.GetBytes(pathOrName.AsSpan(), span.Slice(pos, pathLen));
            }
            else
            {
                Encoding.UTF8.GetBytes(pathOrName).AsSpan(0, pathLen).CopyTo(span.Slice(pos, pathLen));
            }
            pos += pathLen;
        }
        if (!payload.IsEmpty)
        {
            payload.CopyTo(span.Slice(pos, payload.Length));
        }
    }

    public static bool TryParseBinaryFileChunkPacket(
        ReadOnlySpan<byte> packet,
        out byte subType,
        out bool isLast,
        out bool suppressList,
        out bool autoExtract,
        out long offset,
        out long totalSize,
        out int fileIndex,
        out string transferId,
        out string pathOrName,
        out ReadOnlySpan<byte> payload)
    {
        if (!TryParseBinaryFileChunkPacketSlice(
                packet,
                out subType,
                out isLast,
                out suppressList,
                out autoExtract,
                out offset,
                out totalSize,
                out fileIndex,
                out transferId,
                out pathOrName,
                out int payloadOffset,
                out int payloadLength))
        {
            payload = default;
            return false;
        }

        payload = packet.Slice(payloadOffset, payloadLength);
        return true;
    }

    public static bool TryParseBinaryFileChunkPacketSlice(
        ReadOnlySpan<byte> packet,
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
        out int payloadLength)
    {
        subType = 0;
        isLast = false;
        suppressList = false;
        autoExtract = false;
        offset = 0;
        totalSize = 0;
        fileIndex = -1;
        transferId = "";
        pathOrName = "";
        payloadOffset = 0;
        payloadLength = 0;

        if (packet.Length < BinaryFileChunkHeaderSize || packet[0] != OpFileChunk)
            return false;

        subType = packet[1];
        byte flags = packet[2];
        isLast = (flags & FileFlagIsLast) != 0;
        suppressList = (flags & FileFlagSuppressList) != 0;
        autoExtract = (flags & FileFlagAutoExtract) != 0;
        offset = BinaryPrimitives.ReadInt64BigEndian(packet.Slice(3, 8));
        totalSize = BinaryPrimitives.ReadInt64BigEndian(packet.Slice(11, 8));
        fileIndex = BinaryPrimitives.ReadInt32BigEndian(packet.Slice(19, 4));
        ushort tidLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(23, 2));
        ushort pathLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(25, 2));
        uint dataLen = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(27, 4));

        long expectedLen = (long)BinaryFileChunkHeaderSize + tidLen + pathLen + dataLen;
        if (dataLen > int.MaxValue || packet.Length < expectedLen)
            return false;

        int pos = BinaryFileChunkHeaderSize;
        if (tidLen > 0)
        {
            transferId = Encoding.UTF8.GetString(packet.Slice(pos, tidLen));
            pos += tidLen;
        }
        if (pathLen > 0)
        {
            pathOrName = Encoding.UTF8.GetString(packet.Slice(pos, pathLen));
            pos += pathLen;
        }
        payloadOffset = pos;
        payloadLength = (int)dataLen;
        return true;
    }

    /// <summary>
    /// Lê apenas o <c>transfer_id</c> do cabeçalho de um pacote binário <see cref="OpFileChunk"/>,
    /// sem alocar ou copiar o payload. Útil para descartar pacotes de transferências já canceladas
    /// antes de alugar buffers no <see cref="ArrayPool{T}.Shared"/>.
    /// </summary>
    public static bool TryPeekBinaryFileChunkTransferId(ReadOnlySpan<byte> packet, out string transferId)
    {
        transferId = "";
        if (packet.Length < BinaryFileChunkHeaderSize || packet[0] != OpFileChunk)
            return false;

        ushort tidLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(23, 2));
        if (tidLen == 0)
            return false;

        if (packet.Length < BinaryFileChunkHeaderSize + tidLen)
            return false;

        transferId = Encoding.UTF8.GetString(packet.Slice(BinaryFileChunkHeaderSize, tidLen));
        return true;
    }

    public static byte[] BuildBinaryFileAckPacket(
        byte subType,
        bool userInputActive,
        long ackedOffset,
        int rttMs,
        int baselineRttMs,
        string? transferId)
    {
        var tidBytes = string.IsNullOrEmpty(transferId) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(transferId);
        int tidLen = Math.Min(tidBytes.Length, ushort.MaxValue);
        int totalLen = BinaryFileAckHeaderSize + tidLen;

        var packet = new byte[totalLen];
        var span = packet.AsSpan();
        span[0] = OpFileAck;
        span[1] = subType;
        span[2] = userInputActive ? FileAckFlagUserInputActive : (byte)0;
        BinaryPrimitives.WriteInt64BigEndian(span.Slice(3, 8), Math.Max(0L, ackedOffset));
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(11, 2), (ushort)Math.Clamp(rttMs, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(13, 2), (ushort)Math.Clamp(baselineRttMs, 0, ushort.MaxValue));
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(15, 2), (ushort)tidLen);

        if (tidLen > 0)
        {
            tidBytes.AsSpan(0, tidLen).CopyTo(span.Slice(BinaryFileAckHeaderSize, tidLen));
        }

        return packet;
    }

    public static bool TryParseBinaryFileAckPacket(
        ReadOnlySpan<byte> packet,
        out byte subType,
        out bool userInputActive,
        out long ackedOffset,
        out int rttMs,
        out int baselineRttMs,
        out string transferId)
    {
        subType = 0;
        userInputActive = false;
        ackedOffset = 0;
        rttMs = 0;
        baselineRttMs = 0;
        transferId = "";

        if (packet.Length < BinaryFileAckHeaderSize || packet[0] != OpFileAck)
            return false;

        subType = packet[1];
        userInputActive = (packet[2] & FileAckFlagUserInputActive) != 0;
        ackedOffset = BinaryPrimitives.ReadInt64BigEndian(packet.Slice(3, 8));
        rttMs = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(11, 2));
        baselineRttMs = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(13, 2));
        ushort tidLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(15, 2));

        if (packet.Length < BinaryFileAckHeaderSize + tidLen)
            return false;

        if (tidLen > 0)
        {
            transferId = Encoding.UTF8.GetString(packet.Slice(BinaryFileAckHeaderSize, tidLen));
        }

        return true;
    }

    public static byte[] BuildBinaryAudioPacket(
        byte codec,
        byte channels,
        ushort sampleRate,
        uint sequence,
        ushort samplesPerChannel,
        ReadOnlySpan<byte> payload)
    {
        int totalLen = BinaryAudioHeaderSize + payload.Length;
        var packet = new byte[totalLen];
        WriteBinaryAudioPacket(packet.AsSpan(), codec, channels, sampleRate, sequence, samplesPerChannel, payload);
        return packet;
    }

    /// <summary>
    /// Monta um pacote binário <see cref="OpAudio"/> em um buffer alugado de <see cref="ArrayPool{T}.Shared"/>.
    /// O chamador DEVE devolver <c>Buffer</c> ao <see cref="ArrayPool{T}.Shared"/> após o envio.
    /// </summary>
    public static (byte[] Buffer, int Length) RentAndBuildBinaryAudioPacket(
        byte codec,
        byte channels,
        ushort sampleRate,
        uint sequence,
        ushort samplesPerChannel,
        ReadOnlySpan<byte> payload)
    {
        int totalLen = BinaryAudioHeaderSize + payload.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(totalLen);
        WriteBinaryAudioPacket(buffer.AsSpan(0, totalLen), codec, channels, sampleRate, sequence, samplesPerChannel, payload);
        return (buffer, totalLen);
    }

    private static void WriteBinaryAudioPacket(
        Span<byte> span,
        byte codec,
        byte channels,
        ushort sampleRate,
        uint sequence,
        ushort samplesPerChannel,
        ReadOnlySpan<byte> payload)
    {
        span[0] = OpAudio;
        span[1] = codec;
        span[2] = channels;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(3, 2), sampleRate);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(5, 4), sequence);
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(9, 2), samplesPerChannel);
        if (!payload.IsEmpty)
        {
            payload.CopyTo(span.Slice(BinaryAudioHeaderSize, payload.Length));
        }
    }

    public static bool TryParseBinaryAudioPacketSlice(
        ReadOnlySpan<byte> packet,
        out byte codec,
        out byte channels,
        out ushort sampleRate,
        out uint sequence,
        out ushort samplesPerChannel,
        out int payloadOffset,
        out int payloadLength)
    {
        codec = 0;
        channels = 0;
        sampleRate = 0;
        sequence = 0;
        samplesPerChannel = 0;
        payloadOffset = 0;
        payloadLength = 0;

        if (packet.Length <= BinaryAudioHeaderSize || packet[0] != OpAudio)
            return false;

        codec = packet[1];
        channels = packet[2];
        sampleRate = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(3, 2));
        sequence = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(5, 4));
        samplesPerChannel = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(9, 2));

        if (channels is < 1 or > 2)
            return false;
        if (sampleRate is < 8000 or > 48000)
            return false;
        if (samplesPerChannel == 0)
            return false;

        payloadOffset = BinaryAudioHeaderSize;
        payloadLength = packet.Length - BinaryAudioHeaderSize;
        return payloadLength > 0;
    }
}

internal enum RemoteCursorType : byte
{
    Default = 0,
    Arrow = 1,
    Hand = 2,
    IBeam = 3,
    Wait = 4,
    Cross = 5,
    SizeWE = 6,
    SizeNS = 7,
    SizeNWSE = 8,
    SizeNESW = 9,
    SizeAll = 10,
    No = 11,
    AppStarting = 12,
    Help = 13,
    UpArrow = 14
}

internal sealed class AcessoRemotoClipboardFileItem
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("relative_path")]
    public string RelativePath { get; set; } = "";

    [JsonPropertyName("full_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FullPath { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("is_dir")]
    public bool IsDir { get; set; }

    [JsonPropertyName("last_write_utc_ticks")]
    public long LastWriteUtcTicks { get; set; }
}

internal sealed class AcessoRemotoMonitorInfo
{
    [JsonPropertyName("index")]
    public int Index { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("x")]
    public int X { get; set; }

    [JsonPropertyName("y")]
    public int Y { get; set; }

    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    [JsonPropertyName("primary")]
    public bool Primary { get; set; }
}

internal sealed class AcessoRemotoFileEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("is_dir")]
    public bool IsDir { get; set; }

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("mod_time")]
    public string ModTime { get; set; } = "";
}

internal sealed class AcessoRemotoMessage
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }

    [JsonPropertyName("password")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Password { get; set; }

    [JsonPropertyName("unattended")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Unattended { get; set; }

    [JsonPropertyName("unattended_password")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UnattendedPassword { get; set; }

    [JsonPropertyName("host_token")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HostToken { get; set; }

    [JsonPropertyName("session_token")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SessionToken { get; set; }

    [JsonPropertyName("target_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetId { get; set; }

    [JsonPropertyName("status")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Status { get; set; }

    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; set; }

    // Multi-monitor
    [JsonPropertyName("monitors")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcessoRemotoMonitorInfo>? Monitors { get; set; }

    [JsonPropertyName("monitor_index")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MonitorIndex { get; set; }

    // Bloqueio de entrada
    [JsonPropertyName("blocked")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Blocked { get; set; }

    [JsonPropertyName("success")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Success { get; set; }

    // Ações rápidas
    [JsonPropertyName("action")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Action { get; set; }

    // Chat
    [JsonPropertyName("sender")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sender { get; set; }

    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    [JsonPropertyName("time")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Time { get; set; }

    // Identificação do técnico e consentimento de acesso
    [JsonPropertyName("technician_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TechnicianName { get; set; }

    [JsonPropertyName("technician_avatar")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TechnicianAvatar { get; set; }

    [JsonPropertyName("accepted")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Accepted { get; set; }

    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; set; }

    // Transferência de arquivos
    [JsonPropertyName("path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; set; }

    [JsonPropertyName("remote_path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RemotePath { get; set; }

    [JsonPropertyName("drives")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Drives { get; set; }

    [JsonPropertyName("entries")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcessoRemotoFileEntry>? Entries { get; set; }

    [JsonPropertyName("transfer_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TransferId { get; set; }

    [JsonPropertyName("file_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FileName { get; set; }

    [JsonPropertyName("offset")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Offset { get; set; }

    [JsonPropertyName("total_size")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TotalSize { get; set; }

    [JsonPropertyName("chunk_b64")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChunkB64 { get; set; }

    [JsonPropertyName("is_last")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsLast { get; set; }

    [JsonPropertyName("suppress_list")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SuppressList { get; set; }

    [JsonPropertyName("auto_extract")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AutoExtract { get; set; }

    // Área de transferência (Clipboard)
    [JsonPropertyName("clipboard_files")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AcessoRemotoClipboardFileItem>? ClipboardFiles { get; set; }

    [JsonPropertyName("file_index")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FileIndex { get; set; }

    // Sincronização do cursor e prioridade do cliente
    [JsonPropertyName("cursor_type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CursorType { get; set; }

    [JsonPropertyName("cursor_x")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? CursorX { get; set; }

    [JsonPropertyName("cursor_y")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? CursorY { get; set; }

    [JsonPropertyName("cursor_visible")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CursorVisible { get; set; }

    [JsonPropertyName("client_active")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ClientActive { get; set; }

    // Negociação de capacidades (Fase 2)
    [JsonPropertyName("supports_tiles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsTiles { get; set; }

    [JsonPropertyName("supports_binary_files")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsBinaryFiles { get; set; }

    [JsonPropertyName("supports_file_flow_control")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsFileFlowControl { get; set; }

    [JsonPropertyName("supports_video_settings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsVideoSettings { get; set; }

    [JsonPropertyName("supports_audio")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SupportsAudio { get; set; }

    [JsonPropertyName("audio_enabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AudioEnabled { get; set; }

    [JsonPropertyName("audio_available")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AudioAvailable { get; set; }

    [JsonPropertyName("ts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Timestamp { get; set; }

    // Controle de qualidade de imagem e taxa de quadros (FPS)
    [JsonPropertyName("quality_auto")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? QualityAuto { get; set; }

    [JsonPropertyName("quality")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Quality { get; set; }

    [JsonPropertyName("fps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Fps { get; set; }

    [JsonPropertyName("scale_factor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? ScaleFactor { get; set; }
}

