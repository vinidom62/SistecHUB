using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace SistecHub.Modulos.AcessoRemoto;

internal sealed class AcessoRemotoScreenCapturer : IDisposable
{
    const uint SRCCOPY = 0x00CC0020;
    const uint CAPTUREBLT = 0x40000000;
    const uint MAXIMUM_ALLOWED = 0x02000000;
    const int SM_CXSCREEN = 0;
    const int SM_CYSCREEN = 1;
    const int SM_XVIRTUALSCREEN = 76;
    const int SM_YVIRTUALSCREEN = 77;
    const int SM_CXVIRTUALSCREEN = 78;
    const int SM_CYVIRTUALSCREEN = 79;
    const int UOI_NAME = 2;

    const int TileSize = 128;
    const int MaxDirtyTilesPerPacket = 64;

    sealed record BoundsSnapshot(int X, int Y, int Width, int Height, bool UseVirtualDesktop);

    readonly object _lock = new();
    int _quality;
    int _selectedMonitor;
    List<AcessoRemotoMonitorInfo> _monitors = new();
    BoundsSnapshot _boundsSnapshot = new(0, 0, 0, 0, true);

    Bitmap? _captureBitmap;
    int _bitmapWidth;
    int _bitmapHeight;
    Bitmap? _scaledBitmap;
    int _scaledWidth;
    int _scaledHeight;
    Bitmap? _tileBitmap;
    int _tileBitmapW;
    int _tileBitmapH;

    byte[]? _prevFrameBytes;
    int _prevFrameW;
    int _prevFrameH;

    readonly MemoryStream _jpegStream = new(128 * 1024);
    readonly MemoryStream _tileJpegStream = new(32 * 1024);
    readonly ImageCodecInfo? _jpegCodec;
    EncoderParameters? _encoderParams;

    DxgiOutputDuplicator? _dxgiDuplicator;
    long _dxgiRetryAfterTick;
    bool _dxgiDisabledPermanently;

    ulong _lastFrameHash1;
    ulong _lastFrameHash2;
    bool _hasLastFrameHash;
    int _skippedStaticFrames;
    float _lastScaleFactor = 1.0f;
    const int MaxConsecutiveStaticSkips = 60;

    public AcessoRemotoScreenCapturer(int displayIndex = 0, int quality = 70)
    {
        _quality = quality is > 0 and <= 100 ? quality : 70;
        _selectedMonitor = displayIndex;

        _jpegCodec = ImageCodecInfo.GetImageEncoders()
            .FirstOrDefault(c => string.Equals(c.MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase));
        UpdateEncoderParams();

        AttachToInteractiveDesktop(force: true);
        RefreshMonitors();
    }

    void UpdateEncoderParams()
    {
        _encoderParams?.Dispose();
        _encoderParams = new EncoderParameters(1);
        _encoderParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)_quality);
    }

    static readonly object WindowStationSync = new();
    static IntPtr _processWindowStation;
    [ThreadStatic]
    static IntPtr _threadDesktop;
    [ThreadStatic]
    static string? _threadDesktopName;
    [ThreadStatic]
    static long _lastDesktopAttachTick;

    static long _lastSecureDesktopCheckTick;
    static bool _lastSecureDesktopResult;

    public static bool IsInputDesktopSecure()
    {
        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastSecureDesktopCheckTick) < 200)
            return _lastSecureDesktopResult;

        bool isSecure = false;
        try
        {
            var hdesk = OpenInputDesktop(0, false, MAXIMUM_ALLOWED);
            if (hdesk != IntPtr.Zero)
            {
                try
                {
                    var name = GetDesktopName(hdesk);
                    isSecure = string.Equals(name, "Winlogon", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(name, "Screen-saver", StringComparison.OrdinalIgnoreCase);
                }
                finally
                {
                    CloseDesktop(hdesk);
                }
            }
        }
        catch
        {
            isSecure = false;
        }

        _lastSecureDesktopResult = isSecure;
        Volatile.Write(ref _lastSecureDesktopCheckTick, now);
        return isSecure;
    }

    public static string? GetCurrentInputDesktopName()
    {
        try
        {
            var hdesk = OpenInputDesktop(0, false, MAXIMUM_ALLOWED);
            if (hdesk != IntPtr.Zero)
            {
                try
                {
                    return GetDesktopName(hdesk);
                }
                finally
                {
                    CloseDesktop(hdesk);
                }
            }
        }
        catch
        {
        }
        return null;
    }

    static string? GetDesktopName(IntPtr hDesktop)
    {
        byte[] buf = new byte[256];
        if (GetUserObjectInformationW(hDesktop, UOI_NAME, buf, buf.Length, out int needed) && needed > 2)
        {
            int charBytes = Math.Min(needed, buf.Length);
            return Encoding.Unicode.GetString(buf, 0, charBytes).TrimEnd('\0');
        }
        return null;
    }

    public static void DetachThreadDesktop()
    {
        if (_threadDesktop != IntPtr.Zero)
        {
            try { CloseDesktop(_threadDesktop); } catch { }
            _threadDesktop = IntPtr.Zero;
        }
        _threadDesktopName = null;
        _lastDesktopAttachTick = 0;
    }

    public static void AttachToInteractiveDesktop(bool force = false) =>
        TryAttachToInteractiveDesktop(force, out _);

    public static bool TryAttachToInteractiveDesktop(bool force, out string? attachedDesktopName)
    {
        attachedDesktopName = _threadDesktopName;
        try
        {
            long now = Environment.TickCount64;
            if (!force && _threadDesktop != IntPtr.Zero && now - _lastDesktopAttachTick < 250)
                return !string.IsNullOrEmpty(attachedDesktopName);

            _lastDesktopAttachTick = now;

            if (_processWindowStation == IntPtr.Zero)
            {
                lock (WindowStationSync)
                {
                    if (_processWindowStation == IntPtr.Zero)
                    {
                        var hwinsta = OpenWindowStationW("winsta0", false, MAXIMUM_ALLOWED);
                        if (hwinsta != IntPtr.Zero)
                        {
                            if (SetProcessWindowStation(hwinsta))
                                _processWindowStation = hwinsta;
                            else
                                CloseWindowStation(hwinsta);
                        }
                    }
                }
            }

            var hdesk = OpenInputDesktop(0, false, MAXIMUM_ALLOWED);
            if (hdesk == IntPtr.Zero)
                hdesk = OpenDesktopW("Winlogon", 0, false, MAXIMUM_ALLOWED);
            if (hdesk == IntPtr.Zero)
                hdesk = OpenDesktopW("default", 0, false, MAXIMUM_ALLOWED);

            if (hdesk != IntPtr.Zero)
            {
                string? name = GetDesktopName(hdesk);
                if (_threadDesktop != IntPtr.Zero
                    && !string.IsNullOrEmpty(name)
                    && string.Equals(name, _threadDesktopName, StringComparison.OrdinalIgnoreCase))
                {
                    CloseDesktop(hdesk);
                    attachedDesktopName = _threadDesktopName;
                    return true;
                }

                if (SetThreadDesktop(hdesk))
                {
                    if (_threadDesktop != IntPtr.Zero && _threadDesktop != hdesk)
                        CloseDesktop(_threadDesktop);
                    _threadDesktop = hdesk;
                    _threadDesktopName = name;
                    attachedDesktopName = name;
                    return true;
                }
                else
                {
                    CloseDesktop(hdesk);
                }
            }
        }
        catch
        {
            // Ignora falhas se já estiver na estação/desktop interativo padrão.
        }

        attachedDesktopName = _threadDesktopName;
        return false;
    }

    public List<AcessoRemotoMonitorInfo> RefreshMonitors()
    {
        AttachToInteractiveDesktop();
        lock (_lock)
        {
            var found = new List<AcessoRemotoMonitorInfo>();

            bool Callback(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData)
            {
                var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfoW(hMonitor, ref mi))
                {
                    int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                    int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                    bool isPrimary = (mi.dwFlags & 1) != 0;
                    int idx = found.Count;
                    string name = $"Monitor {idx + 1} ({w}x{h})";
                    if (isPrimary)
                        name += " [Principal]";

                    found.Add(new AcessoRemotoMonitorInfo
                    {
                        Index = idx,
                        Name = name,
                        X = mi.rcMonitor.Left,
                        Y = mi.rcMonitor.Top,
                        Width = w,
                        Height = h,
                        Primary = isPrimary,
                    });
                }
                return true;
            }

            try
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, Callback, IntPtr.Zero);
            }
            catch
            {
                // Fallback abaixo
            }

            if (found.Count == 0)
            {
                int w = GetSystemMetrics(SM_CXSCREEN);
                int h = GetSystemMetrics(SM_CYSCREEN);
                if (w <= 0) w = 1920;
                if (h <= 0) h = 1080;

                found.Add(new AcessoRemotoMonitorInfo
                {
                    Index = 0,
                    Name = $"Monitor 1 ({w}x{h}) [Principal]",
                    X = 0,
                    Y = 0,
                    Width = w,
                    Height = h,
                    Primary = true,
                });
            }

            _monitors = found;
            UpdateBoundsSnapshotLocked();
            return new List<AcessoRemotoMonitorInfo>(_monitors);
        }
    }

    public List<AcessoRemotoMonitorInfo> GetMonitors()
    {
        lock (_lock)
        {
            return new List<AcessoRemotoMonitorInfo>(_monitors);
        }
    }

    public int SelectedMonitor => Volatile.Read(ref _selectedMonitor);

    public void SetSelectedMonitor(int index)
    {
        lock (_lock)
        {
            Volatile.Write(ref _selectedMonitor, index);
            UpdateBoundsSnapshotLocked();
            DisposeBitmap();
            DisposeDxgi();
        }
    }

    public void SetQuality(int quality)
    {
        lock (_lock)
        {
            if (quality is >= 10 and <= 100 && _quality != quality)
            {
                _quality = quality;
                UpdateEncoderParams();
                _hasLastFrameHash = false;
                _skippedStaticFrames = 0;
                _prevFrameBytes = null;
                _prevFrameW = 0;
                _prevFrameH = 0;
            }
        }
    }

    public void ResetFrameDiffCache()
    {
        lock (_lock)
        {
            _hasLastFrameHash = false;
            _skippedStaticFrames = 0;
            _lastScaleFactor = 1.0f;
            _prevFrameBytes = null;
            _prevFrameW = 0;
            _prevFrameH = 0;
        }
    }

    void UpdateBoundsSnapshotLocked()
    {
        int selected = Volatile.Read(ref _selectedMonitor);
        if (selected >= 0 && selected < _monitors.Count)
        {
            var m = _monitors[selected];
            Volatile.Write(ref _boundsSnapshot, new BoundsSnapshot(m.X, m.Y, m.Width, m.Height, false));
        }
        else
        {
            Volatile.Write(ref _boundsSnapshot, new BoundsSnapshot(0, 0, 0, 0, true));
        }
    }

    public (int X, int Y, int Width, int Height) GetActiveBounds()
    {
        var snap = Volatile.Read(ref _boundsSnapshot);
        if (!snap.UseVirtualDesktop)
            return (snap.X, snap.Y, snap.Width, snap.Height);

        return GetVirtualDesktopBounds();
    }

    public static (int X, int Y, int Width, int Height) GetVirtualDesktopBounds()
    {
        AttachToInteractiveDesktop();
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);

        if (vw <= 0 || vh <= 0)
        {
            int w = GetSystemMetrics(SM_CXSCREEN);
            int h = GetSystemMetrics(SM_CYSCREEN);
            return (0, 0, w, h);
        }

        return (vx, vy, vw, vh);
    }

    public byte[]? CaptureFrame(out int width, out int height)
    {
        return TryCaptureFrame(out var segment, out width, out height, out _)
            ? segment.AsSpan().ToArray()
            : null;
    }

    public bool TryCaptureFrame(
        out ArraySegment<byte> frameSegment,
        out int width,
        out int height,
        out bool isStaticUnchanged,
        bool forceKeyFrame = false,
        bool allowTiles = false,
        float scaleFactor = 1.0f)
    {
        frameSegment = default;
        isStaticUnchanged = false;
        AttachToInteractiveDesktop();

        var snap = Volatile.Read(ref _boundsSnapshot);
        var (srcX, srcY, w, h) = GetActiveBounds();
        width = w;
        height = h;

        if (w <= 0 || h <= 0)
            return false;

        lock (_lock)
        {
            float normalizedScale = scaleFactor is > 0.25f and < 0.99f ? scaleFactor : 1.0f;
            if (Math.Abs(_lastScaleFactor - normalizedScale) > 0.005f)
            {
                _lastScaleFactor = normalizedScale;
                _hasLastFrameHash = false;
                _skippedStaticFrames = 0;
                _prevFrameBytes = null;
                _prevFrameW = 0;
                _prevFrameH = 0;
                forceKeyFrame = true;
            }

            if (_captureBitmap is null || _bitmapWidth != w || _bitmapHeight != h)
            {
                DisposeBitmap();
                _captureBitmap = new Bitmap(w, h, PixelFormat.Format32bppRgb);
                _bitmapWidth = w;
                _bitmapHeight = h;
                DisposeDxgi();
            }

            bool capturedViaDxgi = false;
            bool dxgiUnchanged = false;

            // Tenta DXGI Desktop Duplication para monitor individual no desktop padrão
            if (!snap.UseVirtualDesktop && !_dxgiDisabledPermanently && Environment.TickCount64 >= _dxgiRetryAfterTick)
            {
                if (_dxgiDuplicator is null || !_dxgiDuplicator.MatchesBounds(srcX, srcY, w, h))
                {
                    DisposeDxgi();
                    _dxgiDuplicator = DxgiOutputDuplicator.TryCreate(srcX, srcY, w, h, out bool permanentFailure);
                    if (_dxgiDuplicator is null)
                    {
                        if (permanentFailure)
                            _dxgiDisabledPermanently = true;
                        else
                            _dxgiRetryAfterTick = Environment.TickCount64 + 2500;
                    }
                }

                if (_dxgiDuplicator is not null)
                {
                    var dxgiResult = _dxgiDuplicator.TryAcquireIntoBitmap(_captureBitmap, w, h);
                    if (dxgiResult == DxgiAcquireResult.Acquired)
                    {
                        capturedViaDxgi = true;
                    }
                    else if (dxgiResult == DxgiAcquireResult.Timeout)
                    {
                        if (_dxgiDuplicator.HasAcquiredFrame)
                        {
                            if (!forceKeyFrame && _hasLastFrameHash && _skippedStaticFrames < MaxConsecutiveStaticSkips)
                            {
                                _skippedStaticFrames++;
                                isStaticUnchanged = true;
                                return false;
                            }
                            dxgiUnchanged = true;
                            capturedViaDxgi = true;
                        }
                    }
                    else
                    {
                        DisposeDxgi();
                        _dxgiRetryAfterTick = Environment.TickCount64 + 2500;
                    }
                }
            }

            if (!capturedViaDxgi)
            {
                if (!CaptureWithGdiBitBlt(_captureBitmap, srcX, srcY, w, h))
                {
                    AttachToInteractiveDesktop(force: true);
                    if (!CaptureWithGdiBitBlt(_captureBitmap, srcX, srcY, w, h))
                        return false;
                }
            }

            // Escala adaptativa ou manual (ex.: 0.70x / 0.85x em qualidade econômica/baixa ou 0.75x em congestionamento)
            if (scaleFactor is > 0.25f and < 0.99f)
            {
                if (!dxgiUnchanged)
                {
                    ComputeSampledBitmapHash(_captureBitmap, w, h, out ulong sh1, out ulong sh2);
                    if (!forceKeyFrame
                        && _hasLastFrameHash
                        && _skippedStaticFrames < MaxConsecutiveStaticSkips
                        && sh1 == _lastFrameHash1
                        && sh2 == _lastFrameHash2)
                    {
                        _skippedStaticFrames++;
                        isStaticUnchanged = true;
                        return false;
                    }

                    _lastFrameHash1 = sh1;
                    _lastFrameHash2 = sh2;
                }

                int sw = Math.Max(64, ((int)(w * scaleFactor)) & ~1);
                int sh = Math.Max(64, ((int)(h * scaleFactor)) & ~1);
                if (_scaledBitmap is null || _scaledWidth != sw || _scaledHeight != sh)
                {
                    _scaledBitmap?.Dispose();
                    _scaledBitmap = new Bitmap(sw, sh, PixelFormat.Format32bppRgb);
                    _scaledWidth = sw;
                    _scaledHeight = sh;
                }

                using (var g = Graphics.FromImage(_scaledBitmap))
                {
                    g.CompositingMode = CompositingMode.SourceCopy;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(_captureBitmap, 0, 0, sw, sh);
                }

                _hasLastFrameHash = true;
                _skippedStaticFrames = 0;
                _prevFrameBytes = null;
                _prevFrameW = 0;
                _prevFrameH = 0;
                width = sw;
                height = sh;
                return EncodeFullFrame(_scaledBitmap, sw, sh, out frameSegment);
            }

            // Caminho com Dirty Tiles (OpFrameTiles) quando suportado pelo Viewer
            bool forceFullFrameAfterTiles = false;
            if (allowTiles)
            {
                if (TryEncodeDirtyTilesOrFullFrame(
                        _captureBitmap,
                        w,
                        h,
                        forceKeyFrame,
                        dxgiUnchanged,
                        out frameSegment,
                        out isStaticUnchanged))
                {
                    return true;
                }

                if (isStaticUnchanged)
                    return false;

                // TryEncodeDirtyTilesOrFullFrame já decidiu emitir um OpFrame completo
                // (ex.: mudança de qualidade via SetQuality, >45% alterado ou keyframe periódico);
                // não pode ser descartado pelo hash esparso logo abaixo.
                forceFullFrameAfterTiles = true;
            }

            if (!dxgiUnchanged)
            {
                ComputeSampledBitmapHash(_captureBitmap, w, h, out ulong h1, out ulong h2);
                if (!forceKeyFrame
                    && !forceFullFrameAfterTiles
                    && _hasLastFrameHash
                    && _skippedStaticFrames < MaxConsecutiveStaticSkips
                    && h1 == _lastFrameHash1
                    && h2 == _lastFrameHash2)
                {
                    _skippedStaticFrames++;
                    isStaticUnchanged = true;
                    return false;
                }

                _lastFrameHash1 = h1;
                _lastFrameHash2 = h2;
            }

            _hasLastFrameHash = true;
            _skippedStaticFrames = 0;
            return EncodeFullFrame(_captureBitmap, w, h, out frameSegment);
        }
    }

    static bool CaptureWithGdiBitBlt(Bitmap target, int srcX, int srcY, int w, int h)
    {
        var hdcScreen = GetDC(IntPtr.Zero);
        if (hdcScreen == IntPtr.Zero)
            return false;

        try
        {
            using var g = Graphics.FromImage(target);
            var hdcMem = g.GetHdc();
            try
            {
                bool ok = BitBlt(hdcMem, 0, 0, w, h, hdcScreen, srcX, srcY, SRCCOPY | CAPTUREBLT);
                if (!ok)
                {
                    ok = BitBlt(hdcMem, 0, 0, w, h, hdcScreen, srcX, srcY, SRCCOPY);
                }
                return ok;
            }
            finally
            {
                g.ReleaseHdc(hdcMem);
            }
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdcScreen);
        }
    }

    bool EncodeFullFrame(Bitmap bmp, int w, int h, out ArraySegment<byte> frameSegment)
    {
        _jpegStream.Position = 0;
        _jpegStream.SetLength(0);

        Span<byte> header = stackalloc byte[9];
        header[0] = AcessoRemotoProtocol.OpFrame;
        BinaryPrimitives.WriteUInt32BigEndian(header[1..5], (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(header[5..9], (uint)h);
        _jpegStream.Write(header);

        if (_jpegCodec is not null && _encoderParams is not null)
            bmp.Save(_jpegStream, _jpegCodec, _encoderParams);
        else
            bmp.Save(_jpegStream, ImageFormat.Jpeg);

        if (_jpegStream.TryGetBuffer(out frameSegment))
            return frameSegment.Count > 0;

        var fallback = _jpegStream.ToArray();
        frameSegment = new ArraySegment<byte>(fallback);
        return fallback.Length > 0;
    }

    unsafe bool TryEncodeDirtyTilesOrFullFrame(
        Bitmap bmp,
        int w,
        int h,
        bool forceKeyFrame,
        bool dxgiUnchanged,
        out ArraySegment<byte> frameSegment,
        out bool isStaticUnchanged)
    {
        frameSegment = default;
        isStaticUnchanged = false;

        if (dxgiUnchanged && !forceKeyFrame && _prevFrameBytes != null && _prevFrameW == w && _prevFrameH == h)
        {
            if (_skippedStaticFrames < MaxConsecutiveStaticSkips)
            {
                _skippedStaticFrames++;
                isStaticUnchanged = true;
                return false;
            }
        }

        int frameByteLen = w * h * 4;
        var rect = new Rectangle(0, 0, w, h);
        var bmpData = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            byte* scan0 = (byte*)bmpData.Scan0;
            int stride = bmpData.Stride;
            int rowBytes = w * 4;

            if (forceKeyFrame || _prevFrameBytes == null || _prevFrameW != w || _prevFrameH != h || _prevFrameBytes.Length != frameByteLen)
            {
                if (_prevFrameBytes == null || _prevFrameBytes.Length != frameByteLen)
                    _prevFrameBytes = new byte[frameByteLen];
                _prevFrameW = w;
                _prevFrameH = h;

                fixed (byte* pPrev = _prevFrameBytes)
                {
                    for (int y = 0; y < h; y++)
                    {
                        Buffer.MemoryCopy(scan0 + y * stride, pPrev + y * rowBytes, rowBytes, rowBytes);
                    }
                }

                _hasLastFrameHash = true;
                _skippedStaticFrames = 0;
                return false; // Chamador envia OpFrame completo
            }

            int cols = (w + TileSize - 1) / TileSize;
            int rows = (h + TileSize - 1) / TileSize;
            var dirtyTiles = new List<(int X, int Y, int W, int H)>(16);
            long dirtyPixels = 0;

            fixed (byte* pPrev = _prevFrameBytes)
            {
                for (int ty = 0; ty < rows; ty++)
                {
                    int y0 = ty * TileSize;
                    int th = Math.Min(TileSize, h - y0);
                    for (int tx = 0; tx < cols; tx++)
                    {
                        int x0 = tx * TileSize;
                        int tw = Math.Min(TileSize, w - x0);
                        int tileRowBytes = tw * 4;
                        bool tileDirty = false;

                        for (int y = 0; y < th; y++)
                        {
                            byte* curRow = scan0 + (y0 + y) * stride + x0 * 4;
                            byte* prevRow = pPrev + (y0 + y) * rowBytes + x0 * 4;
                            if (!new ReadOnlySpan<byte>(curRow, tileRowBytes).SequenceEqual(new ReadOnlySpan<byte>(prevRow, tileRowBytes)))
                            {
                                tileDirty = true;
                                break;
                            }
                        }

                        if (tileDirty)
                        {
                            dirtyTiles.Add((x0, y0, tw, th));
                            dirtyPixels += (long)tw * th;
                        }
                    }
                }

                if (dirtyTiles.Count == 0)
                {
                    if (_skippedStaticFrames < MaxConsecutiveStaticSkips)
                    {
                        _skippedStaticFrames++;
                        isStaticUnchanged = true;
                        return false;
                    }

                    _skippedStaticFrames = 0;
                    return false; // Envia keyframe periódico
                }

                // Atualiza snapshot anterior
                for (int i = 0; i < dirtyTiles.Count; i++)
                {
                    var (x0, y0, tw, th) = dirtyTiles[i];
                    int tileRowBytes = tw * 4;
                    for (int y = 0; y < th; y++)
                    {
                        Buffer.MemoryCopy(
                            scan0 + (y0 + y) * stride + x0 * 4,
                            pPrev + (y0 + y) * rowBytes + x0 * 4,
                            tileRowBytes,
                            tileRowBytes);
                    }
                }
            }

            _hasLastFrameHash = true;
            _skippedStaticFrames = 0;

            long totalPixels = (long)w * h;
            if (dirtyTiles.Count > MaxDirtyTilesPerPacket || dirtyPixels * 100 > totalPixels * 45)
            {
                return false; // Mais de 45% alterado: envia OpFrame completo
            }

            _jpegStream.Position = 0;
            _jpegStream.SetLength(0);

            // Header OpFrameTiles (11 bytes): [0x04][W (4B)][H (4B)][TileCount (2B)]
            Span<byte> hdr = stackalloc byte[11];
            hdr[0] = AcessoRemotoProtocol.OpFrameTiles;
            BinaryPrimitives.WriteUInt32BigEndian(hdr[1..5], (uint)w);
            BinaryPrimitives.WriteUInt32BigEndian(hdr[5..9], (uint)h);
            BinaryPrimitives.WriteUInt16BigEndian(hdr[9..11], (ushort)dirtyTiles.Count);
            _jpegStream.Write(hdr);

            Span<byte> tileHdr = stackalloc byte[12];
            for (int i = 0; i < dirtyTiles.Count; i++)
            {
                var (tx, ty, tw, th) = dirtyTiles[i];
                if (_tileBitmap is null || _tileBitmapW != tw || _tileBitmapH != th)
                {
                    _tileBitmap?.Dispose();
                    _tileBitmap = new Bitmap(tw, th, PixelFormat.Format32bppRgb);
                    _tileBitmapW = tw;
                    _tileBitmapH = th;
                }

                var tileRect = new Rectangle(0, 0, tw, th);
                var tileData = _tileBitmap.LockBits(tileRect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                try
                {
                    byte* tScan0 = (byte*)tileData.Scan0;
                    int tStride = tileData.Stride;
                    int tileRowBytes = tw * 4;
                    for (int y = 0; y < th; y++)
                    {
                        Buffer.MemoryCopy(
                            scan0 + (ty + y) * stride + tx * 4,
                            tScan0 + y * tStride,
                            tStride,
                            tileRowBytes);
                    }
                }
                finally
                {
                    _tileBitmap.UnlockBits(tileData);
                }

                _tileJpegStream.Position = 0;
                _tileJpegStream.SetLength(0);
                if (_jpegCodec is not null && _encoderParams is not null)
                    _tileBitmap.Save(_tileJpegStream, _jpegCodec, _encoderParams);
                else
                    _tileBitmap.Save(_tileJpegStream, ImageFormat.Jpeg);

                if (!_tileJpegStream.TryGetBuffer(out var tileSeg))
                {
                    var arr = _tileJpegStream.ToArray();
                    tileSeg = new ArraySegment<byte>(arr);
                }

                BinaryPrimitives.WriteUInt16BigEndian(tileHdr[0..2], (ushort)tx);
                BinaryPrimitives.WriteUInt16BigEndian(tileHdr[2..4], (ushort)ty);
                BinaryPrimitives.WriteUInt16BigEndian(tileHdr[4..6], (ushort)tw);
                BinaryPrimitives.WriteUInt16BigEndian(tileHdr[6..8], (ushort)th);
                BinaryPrimitives.WriteUInt32BigEndian(tileHdr[8..12], (uint)tileSeg.Count);
                _jpegStream.Write(tileHdr);
                _jpegStream.Write(tileSeg.AsSpan());
            }

            if (_jpegStream.TryGetBuffer(out frameSegment))
                return frameSegment.Count > 0;

            var fallback = _jpegStream.ToArray();
            frameSegment = new ArraySegment<byte>(fallback);
            return fallback.Length > 0;
        }
        finally
        {
            bmp.UnlockBits(bmpData);
        }
    }

    static unsafe void ComputeSampledBitmapHash(Bitmap bitmap, int width, int height, out ulong hash1, out ulong hash2)
    {
        var rect = new Rectangle(0, 0, width, height);
        var bmpData = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            byte* scan0 = (byte*)bmpData.Scan0;
            int stride = bmpData.Stride;
            int rowBytes = width * 4;
            int rowStep = Math.Max(1, height / 135);
            const int colStep = 32;

            ulong h1 = 14695981039346656037UL;
            ulong h2 = 0x9E3779B97F4A7C15UL;

            for (int y = 0; y < height; y += rowStep)
            {
                byte* row = scan0 + y * stride;
                if (rowBytes >= 8)
                {
                    int limit = rowBytes - 8;
                    for (int x = 0; x <= limit; x += colStep)
                    {
                        ulong val = *(ulong*)(row + x);
                        h1 = (h1 ^ val) * 1099511628211UL;
                        h2 = BitOperations.RotateLeft(h2, 13) ^ (val * 0x9E3779B97F4A7C15UL);
                    }

                    ulong tail = *(ulong*)(row + limit);
                    h1 = (h1 ^ tail) * 1099511628211UL;
                    h2 = BitOperations.RotateLeft(h2, 13) ^ (tail * 0x9E3779B97F4A7C15UL);
                }
                else
                {
                    for (int x = 0; x < rowBytes; x++)
                    {
                        byte b = row[x];
                        h1 = (h1 ^ b) * 1099511628211UL;
                        h2 = BitOperations.RotateLeft(h2, 7) ^ b;
                    }
                }
            }

            hash1 = h1;
            hash2 = h2;
        }
        finally
        {
            bitmap.UnlockBits(bmpData);
        }
    }

    void DisposeBitmap()
    {
        _captureBitmap?.Dispose();
        _captureBitmap = null;
        _bitmapWidth = 0;
        _bitmapHeight = 0;
        _scaledBitmap?.Dispose();
        _scaledBitmap = null;
        _scaledWidth = 0;
        _scaledHeight = 0;
        _tileBitmap?.Dispose();
        _tileBitmap = null;
        _tileBitmapW = 0;
        _tileBitmapH = 0;
        _prevFrameBytes = null;
        _prevFrameW = 0;
        _prevFrameH = 0;
        _hasLastFrameHash = false;
        _skippedStaticFrames = 0;
        _lastScaleFactor = 1.0f;
    }

    void DisposeDxgi()
    {
        _dxgiDuplicator?.Dispose();
        _dxgiDuplicator = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            DisposeDxgi();
            DisposeBitmap();
            _encoderParams?.Dispose();
            _encoderParams = null;
            _jpegStream.Dispose();
            _tileJpegStream.Dispose();
        }
    }

    enum DxgiAcquireResult
    {
        Acquired,
        Timeout,
        Failed
    }

    sealed unsafe class DxgiOutputDuplicator : IDisposable
    {
        static Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        static Guid IID_IDXGIAdapter = new("2411e7e1-12ac-4ccf-bd14-9798e8534dc0");
        static Guid IID_IDXGIOutput1 = new("00cddea8-939b-4b83-a340-a685226666cc");
        static Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

        const int D3D_DRIVER_TYPE_HARDWARE = 1;
        const uint D3D11_SDK_VERSION = 7;
        const uint DXGI_FORMAT_B8G8R8A8_UNORM = 87;
        const uint D3D11_USAGE_STAGING = 3;
        const uint D3D11_CPU_ACCESS_READ = 0x20000;
        const uint D3D11_MAP_READ = 1;
        const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
        const int DXGI_ERROR_UNSUPPORTED = unchecked((int)0x887A0004);
        const int DXGI_ERROR_NOT_CURRENTLY_AVAILABLE = unchecked((int)0x887A0022);

        readonly IntPtr _device;
        readonly IntPtr _context;
        readonly IntPtr _duplication;
        readonly IntPtr _stagingTexture;
        readonly int _x;
        readonly int _y;
        readonly int _w;
        readonly int _h;
        bool _hasAcquiredFrame;

        public bool HasAcquiredFrame => _hasAcquiredFrame;

        DxgiOutputDuplicator(IntPtr device, IntPtr context, IntPtr duplication, IntPtr stagingTexture, int x, int y, int w, int h)
        {
            _device = device;
            _context = context;
            _duplication = duplication;
            _stagingTexture = stagingTexture;
            _x = x;
            _y = y;
            _w = w;
            _h = h;
        }

        public bool MatchesBounds(int x, int y, int w, int h) =>
            _x == x && _y == y && _w == w && _h == h;

        public static DxgiOutputDuplicator? TryCreate(int targetX, int targetY, int targetW, int targetH, out bool permanentFailure)
        {
            permanentFailure = false;
            IntPtr device = IntPtr.Zero;
            IntPtr context = IntPtr.Zero;
            IntPtr dxgiDevice = IntPtr.Zero;
            IntPtr adapter = IntPtr.Zero;
            IntPtr output = IntPtr.Zero;
            IntPtr output1 = IntPtr.Zero;
            IntPtr duplication = IntPtr.Zero;
            IntPtr staging = IntPtr.Zero;

            try
            {
                int hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    D3D_DRIVER_TYPE_HARDWARE,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    0,
                    D3D11_SDK_VERSION,
                    out device,
                    out _,
                    out context);

                if (hr < 0 || device == IntPtr.Zero || context == IntPtr.Zero)
                {
                    permanentFailure = hr == DXGI_ERROR_UNSUPPORTED;
                    return null;
                }

                hr = Marshal.QueryInterface(device, ref IID_IDXGIDevice, out dxgiDevice);
                if (hr < 0 || dxgiDevice == IntPtr.Zero)
                    return null;

                var getParent = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)GetVtableMethod(dxgiDevice, 6);
                fixed (Guid* pAid = &IID_IDXGIAdapter)
                {
                    hr = getParent(dxgiDevice, pAid, &adapter);
                }
                if (hr < 0 || adapter == IntPtr.Zero)
                    return null;

                var enumOutputs = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)GetVtableMethod(adapter, 7);
                for (uint i = 0; i < 16; i++)
                {
                    IntPtr candidateOutput = IntPtr.Zero;
                    if (enumOutputs(adapter, i, &candidateOutput) < 0 || candidateOutput == IntPtr.Zero)
                        break;

                    var getDesc = (delegate* unmanaged[Stdcall]<IntPtr, DXGI_OUTPUT_DESC*, int>)GetVtableMethod(candidateOutput, 7);
                    DXGI_OUTPUT_DESC desc;
                    if (getDesc(candidateOutput, &desc) >= 0)
                    {
                        int ow = desc.DesktopCoordinates.Right - desc.DesktopCoordinates.Left;
                        int oh = desc.DesktopCoordinates.Bottom - desc.DesktopCoordinates.Top;
                        if (desc.DesktopCoordinates.Left == targetX
                            && desc.DesktopCoordinates.Top == targetY
                            && ow == targetW
                            && oh == targetH)
                        {
                            output = candidateOutput;
                            break;
                        }
                    }
                    Marshal.Release(candidateOutput);
                }

                if (output == IntPtr.Zero)
                    return null;

                hr = Marshal.QueryInterface(output, ref IID_IDXGIOutput1, out output1);
                if (hr < 0 || output1 == IntPtr.Zero)
                    return null;

                var duplicateOutput = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)GetVtableMethod(output1, 22);
                hr = duplicateOutput(output1, device, &duplication);
                if (hr < 0 || duplication == IntPtr.Zero)
                {
                    if (hr == DXGI_ERROR_UNSUPPORTED || hr == DXGI_ERROR_NOT_CURRENTLY_AVAILABLE)
                        permanentFailure = false;
                    return null;
                }

                var texDesc = new D3D11_TEXTURE2D_DESC
                {
                    Width = (uint)targetW,
                    Height = (uint)targetH,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
                    SampleDescCount = 1,
                    SampleDescQuality = 0,
                    Usage = D3D11_USAGE_STAGING,
                    BindFlags = 0,
                    CPUAccessFlags = D3D11_CPU_ACCESS_READ,
                    MiscFlags = 0
                };

                var createTex2D = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, IntPtr*, int>)GetVtableMethod(device, 5);
                hr = createTex2D(device, &texDesc, IntPtr.Zero, &staging);
                if (hr < 0 || staging == IntPtr.Zero)
                    return null;

                var result = new DxgiOutputDuplicator(device, context, duplication, staging, targetX, targetY, targetW, targetH);
                device = context = duplication = staging = IntPtr.Zero;
                return result;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (staging != IntPtr.Zero) Marshal.Release(staging);
                if (duplication != IntPtr.Zero) Marshal.Release(duplication);
                if (output1 != IntPtr.Zero) Marshal.Release(output1);
                if (output != IntPtr.Zero) Marshal.Release(output);
                if (adapter != IntPtr.Zero) Marshal.Release(adapter);
                if (dxgiDevice != IntPtr.Zero) Marshal.Release(dxgiDevice);
                if (context != IntPtr.Zero) Marshal.Release(context);
                if (device != IntPtr.Zero) Marshal.Release(device);
            }
        }

        public DxgiAcquireResult TryAcquireIntoBitmap(Bitmap targetBitmap, int w, int h)
        {
            IntPtr desktopResource = IntPtr.Zero;
            IntPtr desktopTexture = IntPtr.Zero;
            bool frameAcquired = false;

            try
            {
                var acquireNextFrame = (delegate* unmanaged[Stdcall]<IntPtr, uint, DXGI_OUTDUPL_FRAME_INFO*, IntPtr*, int>)GetVtableMethod(_duplication, 8);
                DXGI_OUTDUPL_FRAME_INFO frameInfo;
                uint timeoutMs = _hasAcquiredFrame ? 0u : 16u;
                int hr = acquireNextFrame(_duplication, timeoutMs, &frameInfo, &desktopResource);
                if (hr == DXGI_ERROR_WAIT_TIMEOUT)
                    return DxgiAcquireResult.Timeout;
                if (hr < 0 || desktopResource == IntPtr.Zero)
                    return DxgiAcquireResult.Failed;

                frameAcquired = true;

                if (frameInfo.LastPresentTime == 0 && frameInfo.AccumulatedFrames == 0)
                    return DxgiAcquireResult.Timeout;

                hr = Marshal.QueryInterface(desktopResource, ref IID_ID3D11Texture2D, out desktopTexture);
                if (hr < 0 || desktopTexture == IntPtr.Zero)
                    return DxgiAcquireResult.Failed;

                var copyResource = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)GetVtableMethod(_context, 47);
                copyResource(_context, _stagingTexture, desktopTexture);

                var map = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, D3D11_MAPPED_SUBRESOURCE*, int>)GetVtableMethod(_context, 14);
                var unmap = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)GetVtableMethod(_context, 15);

                D3D11_MAPPED_SUBRESOURCE mapped;
                hr = map(_context, _stagingTexture, 0, D3D11_MAP_READ, 0, &mapped);
                if (hr < 0 || mapped.pData == IntPtr.Zero)
                    return DxgiAcquireResult.Failed;

                try
                {
                    var rect = new Rectangle(0, 0, w, h);
                    var bmpData = targetBitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
                    try
                    {
                        byte* src = (byte*)mapped.pData;
                        byte* dst = (byte*)bmpData.Scan0;
                        int srcPitch = (int)mapped.RowPitch;
                        int dstPitch = bmpData.Stride;
                        int rowBytes = w * 4;

                        for (int y = 0; y < h; y++)
                        {
                            Buffer.MemoryCopy(src + y * srcPitch, dst + y * dstPitch, dstPitch, rowBytes);
                        }
                    }
                    finally
                    {
                        targetBitmap.UnlockBits(bmpData);
                    }
                }
                finally
                {
                    unmap(_context, _stagingTexture, 0);
                }

                _hasAcquiredFrame = true;
                return DxgiAcquireResult.Acquired;
            }
            catch
            {
                return DxgiAcquireResult.Failed;
            }
            finally
            {
                if (desktopTexture != IntPtr.Zero) Marshal.Release(desktopTexture);
                if (desktopResource != IntPtr.Zero) Marshal.Release(desktopResource);
                if (frameAcquired)
                {
                    try
                    {
                        var releaseFrame = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtableMethod(_duplication, 14);
                        releaseFrame(_duplication);
                    }
                    catch { }
                }
            }
        }

        static IntPtr GetVtableMethod(IntPtr comPtr, int index)
        {
            IntPtr vtable = *(IntPtr*)comPtr;
            return *((IntPtr*)vtable + index);
        }

        public void Dispose()
        {
            if (_stagingTexture != IntPtr.Zero) Marshal.Release(_stagingTexture);
            if (_duplication != IntPtr.Zero) Marshal.Release(_duplication);
            if (_context != IntPtr.Zero) Marshal.Release(_context);
            if (_device != IntPtr.Zero) Marshal.Release(_device);
        }

        [DllImport("d3d11.dll", CallingConvention = CallingConvention.StdCall)]
        static extern int D3D11CreateDevice(
            IntPtr pAdapter,
            int DriverType,
            IntPtr Software,
            uint Flags,
            IntPtr pFeatureLevels,
            uint FeatureLevels,
            uint SDKVersion,
            out IntPtr ppDevice,
            out int pFeatureLevel,
            out IntPtr ppImmediateContext);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DXGI_OUTPUT_DESC
        {
            public fixed char DeviceName[32];
            public RECT DesktopCoordinates;
            public int AttachedToDesktop;
            public int Rotation;
            public IntPtr Monitor;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DXGI_OUTDUPL_FRAME_INFO
        {
            public long LastPresentTime;
            public long LastMouseUpdateTime;
            public uint AccumulatedFrames;
            public int RectsCoalesced;
            public int ProtectedContentMaskedOut;
            public int PointerPositionX;
            public int PointerPositionY;
            public int PointerVisible;
            public uint TotalMetadataBufferSize;
            public uint PointerShapeBufferSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct D3D11_TEXTURE2D_DESC
        {
            public uint Width;
            public uint Height;
            public uint MipLevels;
            public uint ArraySize;
            public uint Format;
            public uint SampleDescCount;
            public uint SampleDescQuality;
            public uint Usage;
            public uint BindFlags;
            public uint CPUAccessFlags;
            public uint MiscFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct D3D11_MAPPED_SUBRESOURCE
        {
            public IntPtr pData;
            public uint RowPitch;
            public uint DepthPitch;
        }
    }

    delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenWindowStationW(string lpszWinSta, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetProcessWindowStation(IntPtr hWinSta);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool CloseWindowStation(IntPtr hWinSta);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenDesktopW(string lpszDesktop, uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, byte[] pvInfo, int nLength, out int lpnLengthNeeded);

    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    static extern bool BitBlt(
        IntPtr hdcDest,
        int nXDest,
        int nYDest,
        int nWidth,
        int nHeight,
        IntPtr hdcSrc,
        int nXSrc,
        int nYSrc,
        uint dwRop);

    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    static extern bool EnumDisplayMonitors(
        IntPtr hdc,
        IntPtr lprcClip,
        MonitorEnumProc lpfnEnum,
        IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);
}
