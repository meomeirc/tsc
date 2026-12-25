using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using TSC.Rendering;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace TSC;

/// <summary>
/// Decodes a silent video ahead of playback into a small bounded frame queue.
/// Skin-owned and song background videos use the YUV420 atlas/SpriteBatch path by
/// default when the shared effect is available, with RGBA retained as a compatibility
/// fallback. Frames are uploaded on the graphics thread when SkinAssetStore.Update
/// is called. Skin-owned videos use a stopwatch; song background videos use the chart
/// clock and stop at the end.
/// </summary>
internal sealed class SkinVideoPlayer : IDisposable
{
    private const int MaximumWidth = 1920;
    private const int MaximumHeight = 1080;
    private const int ProbeTimeoutMilliseconds = 15000;
    private const int FrameBufferCount = 4;
    private const double DefaultFrameRate = 30.0;
    private const double MaximumFrameRate = 60.0;
    private const double DiagnosticsIntervalSeconds = 10.0;

    private static readonly Regex FrameRatePattern = new(
        @"(?<fps>\d+(?:\.\d+)?)\s+fps\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex InputVideoStreamPattern = new(
        @"(?im)^\s*Stream #\d+:\d+.*?\bVideo:\s*(?<codec>[^,\s]+)(?<metadata>.*?)(?<width>\d{3,5})x(?<height>\d{3,5})(?<tail>[^\r\n]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex OutputVideoSizePattern = new(
        @"\bs:(?<width>\d{2,5})x(?<height>\d{2,5})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string InitialScaleFilter =>
        $"scale=w='min({MaximumWidth},iw)':h='min({MaximumHeight},ih)':force_original_aspect_ratio=decrease";

    private static string InitialYuvScaleFilter =>
        $"scale=w='min({MaximumWidth},iw)':h='min({MaximumHeight},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2,setsar=1";

    private static Effect? _sharedYuvSpriteEffect;
    private static readonly int YuvDebugPlane = ResolveYuvDebugPlane();

    private readonly Texture2D _texture;
    private readonly Process _decoderProcess;
    private readonly Task<string> _stderrTask;
    private readonly Thread _decoderThread;
    private readonly object _frameLock = new();
    private readonly Queue<byte[]> _freeBuffers = new(FrameBufferCount);
    private readonly Queue<DecodedFrame> _readyFrames = new(FrameBufferCount);
    private readonly double _frameRate;
    private readonly bool _loop;
    private readonly bool _seekFromEnd;
    private readonly double _chartStartSeconds;
    private readonly string _sourcePath;
    private readonly string _sourceCodec;
    private readonly int _sourceWidth;
    private readonly int _sourceHeight;
    private readonly int _decoderThreads;
    private readonly int _filterThreads;
    private readonly int _frameBytes;
    private readonly bool _yuvOutput;
    private readonly int _videoWidth;
    private readonly int _videoHeight;
    private readonly int _atlasHeight;
    private readonly int _lumaBytes;
    private readonly int _chromaWidth;
    private readonly int _chromaHeight;
    private readonly int _chromaBytes;
    private readonly bool _fullRange;
    private readonly int _colorMatrix;
    private Texture2D? _rgbaFallbackTexture;
    private byte[]? _rgbaFallbackPixels;
    private byte[]? _latestYuvFrame;
    private readonly bool _diagnosticsEnabled;
    private readonly bool _yuvPlaneDiagnosticsEnabled;
    private bool _yuvPlaneDiagnosticsLogged;
    private volatile bool _disposed;
    private volatile bool _decoderReachedEnd;
    private bool _yuvEffectBindingLogged;
    private string? _playbackError;
    private long _lastUpdateTimestamp;
    private long _playbackElapsedTicks;
    private long _nextDecodedFrameIndex;
    private long _lastUploadedFrameIndex = -1;
    private long _diagnosticWindowStartTimestamp;
    private long _diagnosticDecodedFrames;
    private long _diagnosticFrameReadTicks;
    private long _diagnosticMaxFrameReadTicks;
    private long _diagnosticUploadedFrames;
    private long _diagnosticUploadTicks;
    private long _diagnosticMaxUploadTicks;
    private long _diagnosticYuvTextureSetTicks;
    private long _diagnosticSkippedFrames;
    private long _diagnosticStarvedUpdates;
    private int _diagnosticQueueHighWater;

    private readonly record struct DecodedFrame(long Index, byte[] Pixels);

    private readonly record struct SourceVideoInfo(
        int Width, int Height, string Codec, bool FullRange, int ColorMatrix);

    private readonly record struct FirstYuvFrame(
        byte[] Pixels,
        double FrameRate,
        int SourceWidth,
        int SourceHeight,
        string SourceCodec,
        int OutputWidth,
        int OutputHeight,
        bool FullRange,
        int ColorMatrix);

    private readonly record struct FirstRgbaFrame(
        byte[] Pixels,
        double FrameRate,
        int SourceWidth,
        int SourceHeight,
        string SourceCodec,
        int OutputWidth,
        int OutputHeight);

    internal readonly record struct PreparedChartFrame(
        string Ffmpeg,
        byte[] Pixels,
        double FrameRate,
        int SourceWidth,
        int SourceHeight,
        string SourceCodec,
        bool SeekFromEnd,
        bool YuvOutput = false,
        int OutputWidth = 0,
        int OutputHeight = 0,
        bool FullRange = false,
        int ColorMatrix = 0);

    /// <summary>
    /// Compatibility RGB texture for callers that require an ordinary Texture2D.
    /// Accessing it on any YUV video path lazily enables the slower RGB fallback
    /// for that player. The normal background sprite renderer uses
    /// PrimaryTexture + the YUV effect instead.
    /// </summary>
    public Texture2D Texture => GetCompatibilityTexture();
    internal Texture2D PrimaryTexture => _rgbaFallbackTexture ?? _texture;
    public int Width => _videoWidth;
    public int Height => _videoHeight;
    public double FrameRate => _frameRate;
    internal bool UsesYuvOutput => _yuvOutput && _rgbaFallbackTexture is null;

    internal static void SetSharedYuvSpriteEffect(Effect? effect)
        => Volatile.Write(ref _sharedYuvSpriteEffect, effect);

    internal Effect? PrepareYuvSpriteEffect()
    {
        if (!UsesYuvOutput)
            return null;

        var effect = Volatile.Read(ref _sharedYuvSpriteEffect);
        if (effect is null)
            return null;

        // Y, U and V are uploaded directly from FFmpeg's planar YUV420 frame
        // into one Alpha8 atlas. The shader reads the backend's actual Alpha8
        // sampling channel (R for DesktopGL/Vulkan luminance-style formats,
        // A for DirectX A8_UNORM).
        var texture = effect.Parameters["Texture"];
        var matrixTransform = effect.Parameters["MatrixTransform"];
        var colorMatrix = effect.Parameters["ColorMatrix"];
        var fullRange = effect.Parameters["FullRange"];
        var debugPlane = effect.Parameters["DebugPlane"];
        var atlasSize = effect.Parameters["AtlasSize"];
        if (texture is null || matrixTransform is null || colorMatrix is null ||
            fullRange is null || debugPlane is null || atlasSize is null)
        {
            if (!_yuvEffectBindingLogged)
            {
                _yuvEffectBindingLogged = true;
                Program.LogSkin(
                    $"SKIN_VIDEO_YUV_BINDING_FAILED path={_sourcePath} " +
                    $"texture={texture is not null} projection={matrixTransform is not null} " +
                    $"matrix={colorMatrix is not null} range={fullRange is not null} " +
                    $"debug_plane={debugPlane is not null} atlas_size={atlasSize is not null}; " +
                    "using RGBA fallback");
            }
            return null;
        }

        var viewport = _texture.GraphicsDevice.Viewport;
        var projection = Matrix.CreateOrthographicOffCenter(
            0f, viewport.Width, viewport.Height, 0f, 0f, -1f);
        if (_texture.GraphicsDevice.UseHalfPixelOffset)
        {
            projection.M41 += -0.5f * projection.M11;
            projection.M42 += -0.5f * projection.M22;
        }

        texture.SetValue(_texture);
        matrixTransform.SetValue(projection);
        colorMatrix.SetValue((float)_colorMatrix);
        fullRange.SetValue(_fullRange ? 1f : 0f);
        debugPlane.SetValue((float)YuvDebugPlane);
        atlasSize.SetValue(new Vector2(_texture.Width, _texture.Height));
        if (!_yuvEffectBindingLogged)
        {
            _yuvEffectBindingLogged = true;
            Program.LogSkin(
                $"SKIN_VIDEO_YUV_BINDINGS_READY path={_sourcePath} " +
                $"atlas={_texture.Width}x{_texture.Height} " +
                $"video={_videoWidth}x{_videoHeight} " +
                $"y=0..{_videoHeight - 1} " +
                $"u=x0..{_chromaWidth - 1},y={_videoHeight}..{_atlasHeight - 1} " +
                $"v=x{_chromaWidth}..{_videoWidth - 1},y={_videoHeight}..{_atlasHeight - 1} " +
                $"viewport={viewport.Width}x{viewport.Height} format=Alpha8 samplers=1 " +
                $"sample_channel=DesktopGL:R,DirectX:A,Vulkan:R debug_plane={YuvDebugPlane} " +
                "projection=orthographic");
        }
        return effect;
    }

    internal void EnableCpuRgbaFallbackIfRequested()
    {
        if (!_yuvOutput || !IsYuvCpuRgbaFallbackEnabled())
            return;

        // Diagnostic comparison path: keep decoding planar YUV, but run the
        // same CPU conversion used by legacy Texture2D consumers and render it
        // through the ordinary Color texture path. This isolates shader sampling
        // from frame decoding, plane layout, range and matrix handling.
        _ = GetCompatibilityTexture();
        Program.LogSkin(
            $"SKIN_VIDEO_YUV_CPU_RGBA_FALLBACK_ENABLED path={_sourcePath} " +
            $"size={_videoWidth}x{_videoHeight} matrix={_colorMatrix} " +
            $"full_range={_fullRange.ToString().ToLowerInvariant()}");
    }

    private Texture2D GetCompatibilityTexture()
    {
        if (!_yuvOutput)
            return _texture;

        if (_rgbaFallbackTexture is not null)
            return _rgbaFallbackTexture;

        // Only legacy rendering paths request an ordinary RGB Texture2D. Keep
        // this allocation lazy so the normal song-background path never pays for
        // a second full-resolution texture or a CPU YUV-to-RGB conversion.
        var fallback = NativeResourceDiagnostics.TrackTexture(
            new Texture2D(_texture.GraphicsDevice, _videoWidth, _videoHeight,
                false, SurfaceFormat.Color),
            NativeResourceCategory.Skin);
        try
        {
            _rgbaFallbackPixels = new byte[checked(_videoWidth * _videoHeight * 4)];
            if (_latestYuvFrame is not null)
            {
                ConvertYuvToRgba(_latestYuvFrame, _rgbaFallbackPixels);
                fallback.SetData(_rgbaFallbackPixels);
            }
            _rgbaFallbackTexture = fallback;
            Program.LogSkin($"SKIN_VIDEO_RGBA_FALLBACK_ENABLED path={_sourcePath} reason=legacy_texture_consumer");
            return fallback;
        }
        catch
        {
            fallback.Dispose();
            throw;
        }
    }

    private void UploadYuvFrame(byte[] frame)
    {
        if (_rgbaFallbackTexture is not null && _rgbaFallbackPixels is not null)
        {
            // CPU RGBA fallback is a diagnostic mode. Avoid updating the YUV atlas
            // when the sprite renderer consumes only the compatibility texture.
            ConvertYuvToRgba(frame, _rgbaFallbackPixels);
            _rgbaFallbackTexture.SetData(_rgbaFallbackPixels);
            return;
        }

        var setDataStarted = _diagnosticsEnabled ? Stopwatch.GetTimestamp() : 0L;
        UploadYuvPlanesToAtlas(_texture, frame, _videoWidth, _videoHeight,
            _chromaWidth, _chromaHeight, _lumaBytes, _chromaBytes);
        if (_diagnosticsEnabled)
            Interlocked.Add(ref _diagnosticYuvTextureSetTicks, Stopwatch.GetTimestamp() - setDataStarted);

        if (_yuvPlaneDiagnosticsEnabled && !_yuvPlaneDiagnosticsLogged)
            LogYuvPlaneDiagnostics(frame);
    }

    private void LogYuvPlaneDiagnostics(byte[] frame)
    {
        if (_yuvPlaneDiagnosticsLogged || !_yuvPlaneDiagnosticsEnabled)
            return;

        _yuvPlaneDiagnosticsLogged = true;
        var ySummary = FormatPlaneSummary(frame, 0, _videoWidth, _videoHeight);
        var uSummary = FormatPlaneSummary(frame, _lumaBytes, _chromaWidth, _chromaHeight);
        var vSummary = FormatPlaneSummary(frame, _lumaBytes + _chromaBytes, _chromaWidth, _chromaHeight);
        Program.LogSkin(
            $"SKIN_VIDEO_YUV_CPU_PLANES path={_sourcePath} bytes={frame.Length} " +
            $"y_offset=0 y={ySummary} " +
            $"u_offset={_lumaBytes} u={uSummary} " +
            $"v_offset={_lumaBytes + _chromaBytes} v={vSummary} " +
            $"atlas={_texture.Width}x{_texture.Height} format=Alpha8 planar_direct_upload=true");

        try
        {
            // Read back the atlas once, then inspect the Y/U/V rectangles.
            // This is opt-in because GetData synchronizes the graphics pipeline.
            var gpuAtlas = new Microsoft.Xna.Framework.Graphics.PackedVector.Alpha8[
                checked(_texture.Width * _texture.Height)];
            _texture.GetData(gpuAtlas);
            var gpuY = FormatAtlasPlaneSummary(gpuAtlas, _texture.Width,
                0, 0, _videoWidth, _videoHeight);
            var gpuU = FormatAtlasPlaneSummary(gpuAtlas, _texture.Width,
                0, _videoHeight, _chromaWidth, _chromaHeight);
            var gpuV = FormatAtlasPlaneSummary(gpuAtlas, _texture.Width,
                _chromaWidth, _videoHeight, _chromaWidth, _chromaHeight);
            Program.LogSkin(
                $"SKIN_VIDEO_YUV_GPU_PLANES path={_sourcePath} " +
                $"y={gpuY} u={gpuU} v={gpuV} readback=Alpha8 atlas=single");
        }
        catch (Exception ex)
        {
            Program.LogSkin(
                $"SKIN_VIDEO_YUV_GPU_READBACK_FAILED path={_sourcePath} " +
                $"type={ex.GetType().Name} reason={ex.Message}");
        }
    }

    private static string FormatAtlasPlaneSummary(
        Microsoft.Xna.Framework.Graphics.PackedVector.Alpha8[] data,
        int stride, int originX, int originY, int width, int height)
    {
        if (stride <= 0 || originX < 0 || originY < 0 || width <= 0 || height <= 0 ||
            originX + width > stride || (long)(originY + height) * stride > data.Length)
            return "invalid";

        var minimum = 255;
        var maximum = 0;
        long sum = 0;
        var count = checked(width * height);
        for (var y = 0; y < height; y++)
        {
            var row = (originY + y) * stride + originX;
            for (var x = 0; x < width; x++)
            {
                var value = (int)data[row + x].PackedValue;
                minimum = Math.Min(minimum, value);
                maximum = Math.Max(maximum, value);
                sum += value;
            }
        }

        var samples = new List<string>(16);
        for (var sampleY = 0; sampleY < 4; sampleY++)
        {
            var y = Math.Min(height - 1, (int)Math.Round((height - 1) * (sampleY / 3.0)));
            for (var sampleX = 0; sampleX < 4; sampleX++)
            {
                var x = Math.Min(width - 1, (int)Math.Round((width - 1) * (sampleX / 3.0)));
                samples.Add(data[(originY + y) * stride + originX + x].PackedValue
                    .ToString(CultureInfo.InvariantCulture));
            }
        }

        return $"range={minimum}..{maximum} avg={(sum / (double)count).ToString("0.0", CultureInfo.InvariantCulture)} grid={string.Join(",", samples)}";
    }

    private static string FormatPlaneSummary(byte[] data, int offset, int width, int height)
    {
        if (width <= 0 || height <= 0 || offset < 0 || offset + (long)width * height > data.Length)
            return "invalid";

        var count = checked(width * height);
        var minimum = 255;
        var maximum = 0;
        long sum = 0;
        for (var i = 0; i < count; i++)
        {
            var value = data[offset + i];
            minimum = Math.Min(minimum, value);
            maximum = Math.Max(maximum, value);
            sum += value;
        }

        var samples = new List<string>(16);
        for (var sampleY = 0; sampleY < 4; sampleY++)
        {
            var y = Math.Min(height - 1, (int)Math.Round((height - 1) * (sampleY / 3.0)));
            for (var sampleX = 0; sampleX < 4; sampleX++)
            {
                var x = Math.Min(width - 1, (int)Math.Round((width - 1) * (sampleX / 3.0)));
                samples.Add(data[offset + y * width + x].ToString(CultureInfo.InvariantCulture));
            }
        }

        return $"range={minimum}..{maximum} avg={(sum / (double)count).ToString("0.0", CultureInfo.InvariantCulture)} grid={string.Join(",", samples)}";
    }

    private void ConvertYuvToRgba(byte[] source, byte[] destination)
    {
        var width = _videoWidth;
        var height = _videoHeight;
        var chromaOffsetU = _lumaBytes;
        var chromaOffsetV = _lumaBytes + _chromaBytes;
        var limitedYScale = 255f / 219f;
        var limitedChromaScale = 255f / 224f;
        var index = 0;

        for (var y = 0; y < height; y++)
        {
            var yRow = y * width;
            var chromaRow = (y >> 1) * _chromaWidth;
            for (var x = 0; x < width; x++)
            {
                var luma = source[yRow + x] / 255f;
                var chromaIndex = chromaRow + (x >> 1);
                var u = source[chromaOffsetU + chromaIndex] / 255f - 128f / 255f;
                var v = source[chromaOffsetV + chromaIndex] / 255f - 128f / 255f;
                if (!_fullRange)
                {
                    luma = (luma - 16f / 255f) * limitedYScale;
                    u *= limitedChromaScale;
                    v *= limitedChromaScale;
                }

                float red;
                float green;
                float blue;
                if (_colorMatrix == 2) // BT.2020
                {
                    red = luma + 1.4746f * v;
                    green = luma - 0.16455f * u - 0.57135f * v;
                    blue = luma + 1.8814f * u;
                }
                else if (_colorMatrix == 1) // BT.709
                {
                    red = luma + 1.5748f * v;
                    green = luma - 0.187324f * u - 0.468124f * v;
                    blue = luma + 1.8556f * u;
                }
                else // BT.601 / SMPTE 170M
                {
                    red = luma + 1.596027f * v;
                    green = luma - 0.391762f * u - 0.812968f * v;
                    blue = luma + 2.017232f * u;
                }

                destination[index++] = ToByte(red);
                destination[index++] = ToByte(green);
                destination[index++] = ToByte(blue);
                destination[index++] = 255;
            }
        }
    }

    private static byte ToByte(float value)
        => (byte)Math.Clamp((int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f), 0, 255);

    private static int GetYuvFrameByteCount(int width, int height)
    {
        var chromaWidth = (width + 1) / 2;
        var chromaHeight = (height + 1) / 2;
        return checked(width * height + 2 * chromaWidth * chromaHeight);
    }

    private static Texture2D CreateYuvAtlasTexture(GraphicsDevice graphics, int width, int height)
    {
        var chromaHeight = (height + 1) / 2;
        var atlasHeight = checked(height + chromaHeight);
        return NativeResourceDiagnostics.TrackTexture(
            new Texture2D(graphics, width, atlasHeight, false, SurfaceFormat.Alpha8),
            NativeResourceCategory.Skin);
    }

    private static void UploadYuvPlanesToAtlas(
        Texture2D atlas, byte[] pixels, int width, int height,
        int chromaWidth, int chromaHeight, int lumaBytes, int chromaBytes)
    {
        if ((width & 1) != 0 || (height & 1) != 0 ||
            chromaWidth * 2 != width || chromaHeight * 2 != height)
            throw new InvalidDataException($"YUV420 atlas dimensions must be even, got {width}x{height}.");

        var expectedBytes = checked(lumaBytes + chromaBytes * 2);
        var expectedAtlasBytes = checked(width * atlas.Height);
        if (pixels.Length != expectedBytes || expectedAtlasBytes != expectedBytes ||
            atlas.Width != width || atlas.Height != height + chromaHeight)
        {
            throw new InvalidDataException(
                $"Invalid YUV420 atlas dimensions: frame={pixels.Length}/{expectedBytes}, " +
                $"atlas={atlas.Width}x{atlas.Height} ({expectedAtlasBytes} bytes).");
        }

        // Upload the three already-planar FFmpeg ranges straight into one Alpha8
        // texture. This avoids CPU repacking and keeps total transfer at 1.5 bytes
        // per pixel. Fully qualify Rectangle to avoid System.Drawing ambiguity.
        atlas.SetData(0, new Microsoft.Xna.Framework.Rectangle(0, 0, width, height),
            pixels, 0, lumaBytes);
        atlas.SetData(0, new Microsoft.Xna.Framework.Rectangle(0, height, chromaWidth, chromaHeight),
            pixels, lumaBytes, chromaBytes);
        atlas.SetData(0, new Microsoft.Xna.Framework.Rectangle(chromaWidth, height, chromaWidth, chromaHeight),
            pixels, lumaBytes + chromaBytes, chromaBytes);
    }

    private static void UploadInitialYuvAtlasTexture(
        Texture2D atlas, int width, int height, byte[] pixels)
    {
        var chromaWidth = (width + 1) / 2;
        var chromaHeight = (height + 1) / 2;
        var lumaBytes = checked(width * height);
        var chromaBytes = checked(chromaWidth * chromaHeight);
        UploadYuvPlanesToAtlas(atlas, pixels, width, height,
            chromaWidth, chromaHeight, lumaBytes, chromaBytes);
    }

    private SkinVideoPlayer(
        string ffmpeg,
        string sourcePath,
        Texture2D texture,
        double frameRate,
        int sourceWidth,
        int sourceHeight,
        string sourceCodec,
        bool loop,
        double chartStartSeconds,
        bool seekFromEnd,
        bool yuvOutput = false,
        int videoWidth = 0,
        int videoHeight = 0,
        byte[]? initialYuvFrame = null,
        bool fullRange = false,
        int colorMatrix = 0)
    {
        _texture = texture;
        _yuvOutput = yuvOutput;
        _videoWidth = yuvOutput ? videoWidth : texture.Width;
        _videoHeight = yuvOutput ? videoHeight : texture.Height;
        _atlasHeight = texture.Height;
        _fullRange = fullRange;
        _colorMatrix = Math.Clamp(colorMatrix, 0, 2);
        _frameRate = frameRate;
        _loop = loop;
        _seekFromEnd = seekFromEnd;
        _chartStartSeconds = Math.Max(0.0, chartStartSeconds);
        _sourcePath = sourcePath;
        _sourceCodec = sourceCodec;
        _sourceWidth = sourceWidth;
        _sourceHeight = sourceHeight;
        _decoderThreads = ResolveDecoderThreadCount();
        _filterThreads = ResolveFilterThreadCount();
        _lumaBytes = checked(_videoWidth * _videoHeight);
        _chromaWidth = (_videoWidth + 1) / 2;
        _chromaHeight = (_videoHeight + 1) / 2;
        _chromaBytes = checked(_chromaWidth * _chromaHeight);
        _frameBytes = _yuvOutput
            ? checked(_lumaBytes + 2 * _chromaBytes)
            : checked(_videoWidth * _videoHeight * 4);
        _latestYuvFrame = _yuvOutput ? initialYuvFrame : null;
        _diagnosticsEnabled = IsDiagnosticsEnabled();
        _yuvPlaneDiagnosticsEnabled = _yuvOutput && IsYuvPlaneDiagnosticsEnabled();
        _diagnosticWindowStartTimestamp = Stopwatch.GetTimestamp();
        _lastUpdateTimestamp = Stopwatch.GetTimestamp();

        // The initial YUV frame remains available as the currently displayed
        // frame for legacy texture fallback. It occupies one slot in the bounded
        // pool and is returned to that pool after the first decoded frame uploads.
        var freeBufferCount = _yuvOutput && _latestYuvFrame is not null
            ? FrameBufferCount - 1
            : FrameBufferCount;
        for (var i = 0; i < freeBufferCount; i++)
            _freeBuffers.Enqueue(new byte[_frameBytes]);

        var start = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        // Decode as quickly as possible and let the bounded frame queue provide
        // a short look-ahead. The fps filter makes the raw frames evenly spaced,
        // while the presentation clock below keeps playback independent of decode
        // speed. -re would prevent the queue from buffering across a loop seek.
        var arguments = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostats"
        };
        if (_loop)
        {
            // Skin videos keep their existing looping behavior. Song background
            // videos deliberately do not loop: their duration is chart-timed.
            arguments.AddRange(new[] { "-stream_loop", "-1" });
        }
        if (_seekFromEnd)
            arguments.AddRange(new[] { "-sseof", "-0.1" });
        else if (_chartStartSeconds > 0.001)
            arguments.AddRange(new[] { "-ss", _chartStartSeconds.ToString("0.########", CultureInfo.InvariantCulture) });
        arguments.AddRange(new[]
        {
            "-threads", _decoderThreads.ToString(CultureInfo.InvariantCulture),
            "-filter_threads", _filterThreads.ToString(CultureInfo.InvariantCulture), "-i", sourcePath,
            "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", BuildPlaybackFilter(_videoWidth, _videoHeight, _frameRate, sourceWidth, sourceHeight),
            "-pix_fmt", _yuvOutput ? "yuv420p" : "rgba", "-f", "rawvideo", "pipe:1"
        });
        AddArguments(start, arguments.ToArray());

        var process = Process.Start(start)
            ?? throw new InvalidOperationException("FFmpeg could not be started for this skin video.");
        try
        {
            _decoderProcess = process;
            _stderrTask = process.StandardError.ReadToEndAsync();
            _decoderThread = new Thread(DecodeFrames)
            {
                IsBackground = true,
                Name = "TSC skin video decoder",
                Priority = ThreadPriority.BelowNormal
            };
            _decoderThread.Start();
        }
        catch
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
            process.Dispose();
            throw;
        }
    }

    public static SkinVideoPlayer? TryCreate(
        GraphicsDevice graphics,
        string sourcePath,
        out string? error)
        => TryCreateCore(graphics, sourcePath, loop: true, chartStartSeconds: 0.0, out error);

    /// <summary>
    /// Creates a non-looping player whose first frame corresponds to the given
    /// chart-clock time. Audio origin is intentionally not involved.
    /// </summary>
    public static SkinVideoPlayer? TryCreateChartSynchronized(
        GraphicsDevice graphics,
        string sourcePath,
        double chartStartSeconds,
        out string? error)
    {
        var startSeconds = Math.Max(0.0,
            double.IsFinite(chartStartSeconds) ? chartStartSeconds : 0.0);
        if (IsYuvVideoEnabled() && Volatile.Read(ref _sharedYuvSpriteEffect) is not null)
        {
            var yuvPlayer = TryCreateChartSynchronizedYuv(
                graphics, sourcePath, startSeconds, out error);
            if (yuvPlayer is not null)
                return yuvPlayer;

            Program.LogSkin(
                $"SONG_BACKGROUND_VIDEO_YUV_FALLBACK path={sourcePath} reason={error ?? "unknown"}");
        }

        Program.LogSkin(
            $"SONG_BACKGROUND_VIDEO_PIPELINE path={sourcePath} pixel_format=rgba yuv_enabled={IsYuvVideoEnabled().ToString().ToLowerInvariant()} effect_available={(Volatile.Read(ref _sharedYuvSpriteEffect) is not null).ToString().ToLowerInvariant()}");
        return TryCreateRgbaCore(graphics, sourcePath, loop: false,
            chartStartSeconds: startSeconds, out error);
    }

    private static SkinVideoPlayer? TryCreateChartSynchronizedYuv(
        GraphicsDevice graphics,
        string sourcePath,
        double chartStartSeconds,
        out string? error)
    {
        error = null;
        Texture2D? yuvTexture = null;
        try
        {
            var ffmpeg = FfmpegExecutableResolver.FindExecutable();
            if (string.IsNullOrWhiteSpace(ffmpeg))
                throw new FileNotFoundException("FFmpeg is required to play song background videos.");

            FirstYuvFrame firstFrame;
            var seekFromEnd = false;
            try
            {
                firstFrame = DecodeFirstYuvFrame(ffmpeg, sourcePath, chartStartSeconds);
            }
            catch (InvalidDataException) when (chartStartSeconds > 0.001)
            {
                firstFrame = DecodeFirstYuvFrame(ffmpeg, sourcePath, 0.0, seekFromEnd: true);
                seekFromEnd = true;
            }

            yuvTexture = CreateYuvAtlasTexture(graphics, firstFrame.OutputWidth, firstFrame.OutputHeight);
            UploadInitialYuvAtlasTexture(
                yuvTexture, firstFrame.OutputWidth, firstFrame.OutputHeight, firstFrame.Pixels);

            var player = new SkinVideoPlayer(ffmpeg, sourcePath, yuvTexture, firstFrame.FrameRate,
                firstFrame.SourceWidth, firstFrame.SourceHeight, firstFrame.SourceCodec,
                false, chartStartSeconds, seekFromEnd, yuvOutput: true,
                videoWidth: firstFrame.OutputWidth, videoHeight: firstFrame.OutputHeight,
                initialYuvFrame: firstFrame.Pixels,
                fullRange: firstFrame.FullRange, colorMatrix: firstFrame.ColorMatrix);
            player.EnableCpuRgbaFallbackIfRequested();
            yuvTexture = null;
            Program.LogSkin(
                $"SKIN_VIDEO_STARTED path={sourcePath} size={player.Width}x{player.Height} source={firstFrame.SourceWidth}x{firstFrame.SourceHeight} codec={firstFrame.SourceCodec} pixel_format=yuv420p color_matrix={firstFrame.ColorMatrix} full_range={firstFrame.FullRange.ToString().ToLowerInvariant()} fps={player.FrameRate.ToString("0.###", CultureInfo.InvariantCulture)} decoder_threads={player._decoderThreads} filter_threads={player._filterThreads} loop=false chart_start={chartStartSeconds.ToString("0.###", CultureInfo.InvariantCulture)} audio=false");
            return player;
        }
        catch (Exception ex)
        {
            yuvTexture?.Dispose();
            error = ex.Message;
            Program.LogSkin($"SONG_BACKGROUND_VIDEO_YUV_LOAD_FAILED path={sourcePath}{Environment.NewLine}{ex}");
            return null;
        }
    }


    /// <summary>
    /// Decodes the requested chart-time frame without touching the graphics
    /// device. Editor seeks run this work on a background task so dragging the
    /// timeline never waits for FFmpeg to seek and decode a frame on the UI thread.
    /// </summary>
    internal static PreparedChartFrame PrepareChartStartFrame(string sourcePath, double chartStartSeconds)
    {
        var ffmpeg = FfmpegExecutableResolver.FindExecutable();
        if (string.IsNullOrWhiteSpace(ffmpeg))
            throw new FileNotFoundException("FFmpeg is required to play song background videos.");

        var startSeconds = Math.Max(0.0,
            double.IsFinite(chartStartSeconds) ? chartStartSeconds : 0.0);
        var useYuv = IsYuvVideoEnabled() && Volatile.Read(ref _sharedYuvSpriteEffect) is not null;
        if (useYuv)
        {
            try
            {
                FirstYuvFrame firstFrame;
                var seekFromEnd = false;
                try
                {
                    firstFrame = DecodeFirstYuvFrame(ffmpeg, sourcePath, startSeconds);
                }
                catch (InvalidDataException) when (startSeconds > 0.001)
                {
                    // Seeking beyond the video duration should hold its final frame.
                    firstFrame = DecodeFirstYuvFrame(ffmpeg, sourcePath, 0.0, seekFromEnd: true);
                    seekFromEnd = true;
                }

                return new PreparedChartFrame(ffmpeg, firstFrame.Pixels, firstFrame.FrameRate,
                    firstFrame.SourceWidth, firstFrame.SourceHeight, firstFrame.SourceCodec, seekFromEnd,
                    true, firstFrame.OutputWidth, firstFrame.OutputHeight,
                    firstFrame.FullRange, firstFrame.ColorMatrix);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && ex is not StackOverflowException)
            {
                // A driver may reject the packed Color texture or YUV effect. Keep
                // editor seeks working by retrying the first frame through RGBA.
                Program.LogSkin(
                    $"SONG_BACKGROUND_VIDEO_YUV_PREPARE_FALLBACK path={sourcePath} reason={ex.Message}");
            }
        }

        try
        {
            var rgbaFrame = DecodeFirstFrame(ffmpeg, sourcePath, startSeconds);
            return new PreparedChartFrame(ffmpeg, rgbaFrame.Pixels, rgbaFrame.FrameRate,
                rgbaFrame.SourceWidth, rgbaFrame.SourceHeight, rgbaFrame.SourceCodec, false,
                OutputWidth: rgbaFrame.OutputWidth, OutputHeight: rgbaFrame.OutputHeight);
        }
        catch (InvalidDataException) when (startSeconds > 0.001)
        {
            // Seeking beyond the video duration should hold its final frame,
            // not make the background disappear when the chart continues.
            var rgbaLastFrame = DecodeFirstFrame(ffmpeg, sourcePath, 0.0, seekFromEnd: true);
            return new PreparedChartFrame(ffmpeg, rgbaLastFrame.Pixels, rgbaLastFrame.FrameRate,
                rgbaLastFrame.SourceWidth, rgbaLastFrame.SourceHeight, rgbaLastFrame.SourceCodec, true,
                OutputWidth: rgbaLastFrame.OutputWidth, OutputHeight: rgbaLastFrame.OutputHeight);
        }
    }

    /// <summary>Creates a chart-synchronized player from a frame decoded off-thread.</summary>
    internal static SkinVideoPlayer? TryCreateChartSynchronizedFromPrepared(
        GraphicsDevice graphics,
        string sourcePath,
        double chartStartSeconds,
        PreparedChartFrame prepared,
        out string? error)
    {
        error = null;
        Texture2D? texture = null;

        if (prepared.YuvOutput)
        {
            try
            {
                if (Volatile.Read(ref _sharedYuvSpriteEffect) is null)
                    throw new NotSupportedException("The YUV video effect is unavailable.");

                texture = CreateYuvAtlasTexture(graphics, prepared.OutputWidth, prepared.OutputHeight);
                UploadInitialYuvAtlasTexture(
                    texture, prepared.OutputWidth, prepared.OutputHeight, prepared.Pixels);

                var yuvPlayer = new SkinVideoPlayer(prepared.Ffmpeg, sourcePath, texture,
                    prepared.FrameRate, prepared.SourceWidth, prepared.SourceHeight, prepared.SourceCodec,
                    false, chartStartSeconds, prepared.SeekFromEnd, yuvOutput: true,
                    videoWidth: prepared.OutputWidth, videoHeight: prepared.OutputHeight,
                    initialYuvFrame: prepared.Pixels,
                    fullRange: prepared.FullRange, colorMatrix: prepared.ColorMatrix);
                yuvPlayer.EnableCpuRgbaFallbackIfRequested();
                texture = null;
                Program.LogSkin(
                    $"SONG_BACKGROUND_VIDEO_SEEK_READY path={sourcePath} size={yuvPlayer.Width}x{yuvPlayer.Height} source={prepared.SourceWidth}x{prepared.SourceHeight} codec={prepared.SourceCodec} pixel_format=yuv420p color_matrix={prepared.ColorMatrix} full_range={prepared.FullRange.ToString().ToLowerInvariant()} fps={yuvPlayer.FrameRate.ToString("0.###", CultureInfo.InvariantCulture)} decoder_threads={yuvPlayer._decoderThreads} filter_threads={yuvPlayer._filterThreads} chart_time={chartStartSeconds.ToString("0.###", CultureInfo.InvariantCulture)}");
                return yuvPlayer;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && ex is not StackOverflowException)
            {
                texture?.Dispose();
                texture = null;
                Program.LogSkin(
                    $"SONG_BACKGROUND_VIDEO_YUV_SEEK_FALLBACK path={sourcePath} reason={ex.Message}");

                try
                {
                    var rgbaFrame = DecodeFirstFrame(prepared.Ffmpeg, sourcePath,
                        chartStartSeconds, seekFromEnd: prepared.SeekFromEnd);
                    prepared = new PreparedChartFrame(prepared.Ffmpeg, rgbaFrame.Pixels,
                        rgbaFrame.FrameRate, rgbaFrame.SourceWidth, rgbaFrame.SourceHeight,
                        rgbaFrame.SourceCodec, prepared.SeekFromEnd,
                        OutputWidth: rgbaFrame.OutputWidth, OutputHeight: rgbaFrame.OutputHeight);
                }
                catch (Exception fallbackException)
                {
                    error = fallbackException.Message;
                    Program.LogSkin(
                        $"SONG_BACKGROUND_VIDEO_SEEK_FAILED path={sourcePath}{Environment.NewLine}{fallbackException}");
                    return null;
                }
            }
        }

        try
        {
            texture = CreateRgbaTexture(
                graphics, prepared.OutputWidth, prepared.OutputHeight, prepared.Pixels);

            var rgbaPlayer = new SkinVideoPlayer(prepared.Ffmpeg, sourcePath, texture,
                prepared.FrameRate, prepared.SourceWidth, prepared.SourceHeight, prepared.SourceCodec,
                false, chartStartSeconds, prepared.SeekFromEnd);
            texture = null;
            Program.LogSkin(
                $"SONG_BACKGROUND_VIDEO_SEEK_READY path={sourcePath} size={rgbaPlayer.Width}x{rgbaPlayer.Height} source={prepared.SourceWidth}x{prepared.SourceHeight} codec={prepared.SourceCodec} pixel_format=rgba fps={rgbaPlayer.FrameRate.ToString("0.###", CultureInfo.InvariantCulture)} decoder_threads={rgbaPlayer._decoderThreads} filter_threads={rgbaPlayer._filterThreads} chart_time={chartStartSeconds.ToString("0.###", CultureInfo.InvariantCulture)}");
            return rgbaPlayer;
        }
        catch (Exception ex)
        {
            texture?.Dispose();
            error = ex.Message;
            Program.LogSkin($"SONG_BACKGROUND_VIDEO_SEEK_FAILED path={sourcePath}{Environment.NewLine}{ex}");
            return null;
        }
    }

    private static SkinVideoPlayer? TryCreateCore(
        GraphicsDevice graphics,
        string sourcePath,
        bool loop,
        double chartStartSeconds,
        out string? error)
    {
        if (IsYuvVideoEnabled() && Volatile.Read(ref _sharedYuvSpriteEffect) is not null)
        {
            var yuvPlayer = TryCreateYuvCore(
                graphics, sourcePath, loop, chartStartSeconds, out var yuvError);
            if (yuvPlayer is not null)
            {
                error = null;
                return yuvPlayer;
            }

            Program.LogSkin(
                $"SKIN_VIDEO_YUV_FALLBACK path={sourcePath} reason={yuvError ?? "unknown"}");
        }
        else if (IsYuvVideoEnabled())
        {
            Program.LogSkin(
                $"SKIN_VIDEO_YUV_UNAVAILABLE path={sourcePath} reason=effect_unavailable; using_rgba=true");
        }

        return TryCreateRgbaCore(graphics, sourcePath, loop, chartStartSeconds, out error);
    }

    private static SkinVideoPlayer? TryCreateYuvCore(
        GraphicsDevice graphics,
        string sourcePath,
        bool loop,
        double chartStartSeconds,
        out string? error)
    {
        error = null;
        Texture2D? texture = null;
        try
        {
            var ffmpeg = FfmpegExecutableResolver.FindExecutable();
            if (string.IsNullOrWhiteSpace(ffmpeg))
                throw new FileNotFoundException("FFmpeg is required to play YUV video assets in skins.");

            var seekFromEnd = false;
            FirstYuvFrame firstFrame;
            try
            {
                firstFrame = DecodeFirstYuvFrame(ffmpeg, sourcePath, chartStartSeconds);
            }
            catch (InvalidDataException) when (!loop && chartStartSeconds > 0.001)
            {
                // Seeking beyond the video duration should hold its final frame,
                // not make the background disappear when the chart continues.
                firstFrame = DecodeFirstYuvFrame(ffmpeg, sourcePath, 0.0, seekFromEnd: true);
                seekFromEnd = true;
            }

            Program.LogSkin(
                $"SKIN_VIDEO_FIRST_FRAME_READY path={sourcePath} size={firstFrame.OutputWidth}x{firstFrame.OutputHeight} " +
                $"source={firstFrame.SourceWidth}x{firstFrame.SourceHeight} format=yuv420p probe_threads=1 " +
                $"color_matrix={firstFrame.ColorMatrix} full_range={firstFrame.FullRange.ToString().ToLowerInvariant()}");

            texture = CreateYuvAtlasTexture(graphics, firstFrame.OutputWidth, firstFrame.OutputHeight);
            UploadInitialYuvAtlasTexture(
                texture, firstFrame.OutputWidth, firstFrame.OutputHeight, firstFrame.Pixels);

            var player = new SkinVideoPlayer(ffmpeg, sourcePath, texture, firstFrame.FrameRate,
                firstFrame.SourceWidth, firstFrame.SourceHeight, firstFrame.SourceCodec,
                loop, chartStartSeconds, seekFromEnd, yuvOutput: true,
                videoWidth: firstFrame.OutputWidth, videoHeight: firstFrame.OutputHeight,
                initialYuvFrame: firstFrame.Pixels,
                fullRange: firstFrame.FullRange, colorMatrix: firstFrame.ColorMatrix);
            player.EnableCpuRgbaFallbackIfRequested();
            texture = null; // Ownership transfers to the player.
            Program.LogSkin(
                $"SKIN_VIDEO_STARTED path={sourcePath} size={player.Width}x{player.Height} " +
                $"source={firstFrame.SourceWidth}x{firstFrame.SourceHeight} codec={firstFrame.SourceCodec} " +
                $"pixel_format=yuv420p color_matrix={firstFrame.ColorMatrix} " +
                $"full_range={firstFrame.FullRange.ToString().ToLowerInvariant()} " +
                $"fps={player.FrameRate.ToString("0.###", CultureInfo.InvariantCulture)} " +
                $"decoder_threads={player._decoderThreads} filter_threads={player._filterThreads} " +
                $"loop={loop.ToString().ToLowerInvariant()} chart_start={chartStartSeconds.ToString("0.###", CultureInfo.InvariantCulture)} audio=false");
            return player;
        }
        catch (Exception ex)
        {
            texture?.Dispose();
            error = ex.Message;
            Program.LogSkin($"SKIN_VIDEO_YUV_LOAD_FAILED path={sourcePath}{Environment.NewLine}{ex}");
            return null;
        }
    }

    private static SkinVideoPlayer? TryCreateRgbaCore(
        GraphicsDevice graphics,
        string sourcePath,
        bool loop,
        double chartStartSeconds,
        out string? error)
    {
        error = null;
        Texture2D? texture = null;
        try
        {
            var ffmpeg = FfmpegExecutableResolver.FindExecutable();
            if (string.IsNullOrWhiteSpace(ffmpeg))
                throw new FileNotFoundException("FFmpeg is required to play video assets in skins.");

            var seekFromEnd = false;
            FirstRgbaFrame firstFrame;
            try
            {
                firstFrame = DecodeFirstFrame(ffmpeg, sourcePath, chartStartSeconds);
            }
            catch (InvalidDataException) when (!loop && chartStartSeconds > 0.001)
            {
                // Seeking beyond the video duration should hold its final frame,
                // not make the background disappear when the chart continues.
                firstFrame = DecodeFirstFrame(ffmpeg, sourcePath, 0.0, seekFromEnd: true);
                seekFromEnd = true;
            }

            Program.LogSkin(
                $"SKIN_VIDEO_FIRST_FRAME_READY path={sourcePath} size={firstFrame.OutputWidth}x{firstFrame.OutputHeight} " +
                $"source={firstFrame.SourceWidth}x{firstFrame.SourceHeight} format=rgba probe_threads=1");
            texture = CreateRgbaTexture(
                graphics, firstFrame.OutputWidth, firstFrame.OutputHeight, firstFrame.Pixels);

            var player = new SkinVideoPlayer(ffmpeg, sourcePath, texture, firstFrame.FrameRate,
                firstFrame.SourceWidth, firstFrame.SourceHeight, firstFrame.SourceCodec,
                loop, chartStartSeconds, seekFromEnd);
            texture = null; // Ownership transfers to the player.
            Program.LogSkin(
                $"SKIN_VIDEO_STARTED path={sourcePath} size={player.Width}x{player.Height} " +
                $"source={firstFrame.SourceWidth}x{firstFrame.SourceHeight} codec={firstFrame.SourceCodec} " +
                $"pixel_format=rgba fps={player.FrameRate.ToString("0.###", CultureInfo.InvariantCulture)} " +
                $"decoder_threads={player._decoderThreads} filter_threads={player._filterThreads} " +
                $"loop={loop.ToString().ToLowerInvariant()} " +
                $"chart_start={chartStartSeconds.ToString("0.###", CultureInfo.InvariantCulture)} audio=false");
            return player;
        }
        catch (Exception ex)
        {
            texture?.Dispose();
            error = ex.Message;
            Program.LogSkin($"SKIN_VIDEO_LOAD_FAILED path={sourcePath}{Environment.NewLine}{ex}");
            return null;
        }
    }

    /// <summary>
    /// Uploads the newest frame whose presentation time has arrived. Older queued
    /// frames are discarded only when the game itself missed their display times.
    /// </summary>
    public void Update()
    {
        if (_disposed)
            return;

        // Preserve the previous pause behavior: if the asset is not updated for
        // more than half a second, treat that interval as off-screen time rather
        // than jumping the video clock forward when the skin becomes active again.
        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Exchange(ref _lastUpdateTimestamp, now);
        var elapsedTicks = now - previous;
        if (elapsedTicks > 0 && elapsedTicks <= Stopwatch.Frequency / 2)
            Interlocked.Add(ref _playbackElapsedTicks, elapsedTicks);

        var playbackTicks = Interlocked.Read(ref _playbackElapsedTicks);
        var targetFrameIndex = (long)Math.Floor(playbackTicks * (_frameRate / Stopwatch.Frequency));

        UploadFrameAtIndex(targetFrameIndex);
        MaybeLogDiagnostics();
    }

    /// <summary>Uploads the frame corresponding to absolute chart-clock seconds.</summary>
    public void UpdateAt(double chartSeconds)
    {
        if (_disposed)
            return;
        var elapsed = Math.Max(0.0, (double.IsFinite(chartSeconds) ? chartSeconds : 0.0) - _chartStartSeconds);
        var targetFrameIndex = (long)Math.Floor(elapsed * _frameRate);
        UploadFrameAtIndex(targetFrameIndex);
        MaybeLogDiagnostics();
    }

    private void UploadFrameAtIndex(long targetFrameIndex)
    {
        byte[]? frameToUpload = null;
        var frameIndexToUpload = -1L;
        lock (_frameLock)
        {
            if (_disposed)
                return;

            while (_readyFrames.Count > 0 && _readyFrames.Peek().Index <= targetFrameIndex)
            {
                if (frameToUpload is not null)
                {
                    _freeBuffers.Enqueue(frameToUpload);
                    if (_diagnosticsEnabled)
                        Interlocked.Increment(ref _diagnosticSkippedFrames);
                }

                var readyFrame = _readyFrames.Dequeue();
                frameToUpload = readyFrame.Pixels;
                frameIndexToUpload = readyFrame.Index;
            }

            if (frameToUpload is not null)
                Monitor.PulseAll(_frameLock);
        }

        if (frameToUpload is null)
        {
            if (_diagnosticsEnabled && !_decoderReachedEnd &&
                targetFrameIndex > Interlocked.Read(ref _lastUploadedFrameIndex))
                Interlocked.Increment(ref _diagnosticStarvedUpdates);
            return;
        }

        try
        {
            if (!_disposed)
            {
                var uploadStarted = _diagnosticsEnabled ? Stopwatch.GetTimestamp() : 0L;
                if (_yuvOutput)
                {
                    UploadYuvFrame(frameToUpload);
                    // Retain the newest uploaded YUV frame without copying it.
                    // This keeps the optional legacy RGB conversion available
                    // while returning the previous displayed buffer to the pool.
                    lock (_frameLock)
                    {
                        if (!_disposed)
                        {
                            var previousFrame = _latestYuvFrame;
                            _latestYuvFrame = frameToUpload;
                            if (previousFrame is not null)
                                _freeBuffers.Enqueue(previousFrame);
                            frameToUpload = null;
                            Monitor.PulseAll(_frameLock);
                        }
                    }
                }
                else
                {
                    _texture.SetData(frameToUpload);
                }

                if (_diagnosticsEnabled)
                {
                    var uploadTicks = Stopwatch.GetTimestamp() - uploadStarted;
                    Interlocked.Add(ref _diagnosticUploadTicks, uploadTicks);
                    Interlocked.Increment(ref _diagnosticUploadedFrames);
                    UpdateMaximum(ref _diagnosticMaxUploadTicks, uploadTicks);
                    Interlocked.Exchange(ref _lastUploadedFrameIndex, frameIndexToUpload);
                }
            }
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(
                ref _playbackError,
                $"Could not upload a decoded video frame: {ex.Message}",
                null);
        }
        finally
        {
            if (frameToUpload is not null)
            {
                lock (_frameLock)
                {
                    if (!_disposed)
                        _freeBuffers.Enqueue(frameToUpload);
                    Monitor.PulseAll(_frameLock);
                }
            }
        }
    }

    public string? TakePlaybackError()
        => Interlocked.Exchange(ref _playbackError, null);

    private void DecodeFrames()
    {
        byte[]? activeBuffer = null;
        try
        {
            var output = _decoderProcess.StandardOutput.BaseStream;
            while (!_disposed)
            {
                activeBuffer = TakeFreeBuffer();
                if (activeBuffer is null)
                    return;

                var readStarted = _diagnosticsEnabled ? Stopwatch.GetTimestamp() : 0L;
                var hasFrame = ReadFrame(output, activeBuffer);
                if (_diagnosticsEnabled && hasFrame)
                {
                    var readTicks = Stopwatch.GetTimestamp() - readStarted;
                    Interlocked.Add(ref _diagnosticFrameReadTicks, readTicks);
                    Interlocked.Increment(ref _diagnosticDecodedFrames);
                    UpdateMaximum(ref _diagnosticMaxFrameReadTicks, readTicks);
                }

                if (!hasFrame)
                {
                    ReturnFreeBuffer(activeBuffer);
                    activeBuffer = null;
                    break;
                }

                lock (_frameLock)
                {
                    if (_disposed)
                    {
                        _freeBuffers.Enqueue(activeBuffer);
                        activeBuffer = null;
                        Monitor.PulseAll(_frameLock);
                        return;
                    }

                    _readyFrames.Enqueue(new DecodedFrame(_nextDecodedFrameIndex++, activeBuffer));
                    if (_diagnosticsEnabled)
                        UpdateMaximum(ref _diagnosticQueueHighWater, _readyFrames.Count);
                    activeBuffer = null; // Ownership transfers to the ready queue.
                }
            }

            if (!_disposed)
            {
                var stderr = _stderrTask.GetAwaiter().GetResult();
                var exitedSuccessfully = false;
                try
                {
                    _decoderProcess.WaitForExit();
                    exitedSuccessfully = _decoderProcess.ExitCode == 0;
                }
                catch { }
                if (!_loop && exitedSuccessfully)
                    _decoderReachedEnd = true;
                if (_loop || !exitedSuccessfully)
                {
                    var detail = string.IsNullOrWhiteSpace(stderr)
                        ? "FFmpeg stopped decoding before the video was disposed."
                        : stderr.Trim();
                    Interlocked.CompareExchange(ref _playbackError, detail, null);
                }
            }
        }
        catch (Exception ex)
        {
            if (activeBuffer is not null)
                ReturnFreeBuffer(activeBuffer);

            if (!_disposed)
                Interlocked.CompareExchange(ref _playbackError, ex.Message, null);
        }
    }

    private byte[]? TakeFreeBuffer()
    {
        lock (_frameLock)
        {
            while (!_disposed && _freeBuffers.Count == 0)
                Monitor.Wait(_frameLock);

            return _disposed ? null : _freeBuffers.Dequeue();
        }
    }

    private void ReturnFreeBuffer(byte[] buffer)
    {
        lock (_frameLock)
        {
            if (!_disposed)
                _freeBuffers.Enqueue(buffer);
            Monitor.PulseAll(_frameLock);
        }
    }

    private static bool ReadFrame(Stream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static FirstYuvFrame DecodeFirstYuvFrame(
        string ffmpeg, string sourcePath, double seekSeconds, bool seekFromEnd = false)
    {
        var start = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        var arguments = new List<string> { "-hide_banner", "-loglevel", "info", "-nostats" };
        if (seekFromEnd)
            arguments.AddRange(new[] { "-sseof", "-0.1" });
        else if (seekSeconds > 0.001)
            arguments.AddRange(new[] { "-ss", seekSeconds.ToString("0.########", CultureInfo.InvariantCulture) });
        arguments.AddRange(new[]
        {
            "-threads", "1", "-filter_threads", "1", "-filter_complex_threads", "1",
            "-i", sourcePath, "-map", "0:v:0", "-frames:v", "1",
            "-vf", InitialYuvScaleFilter + ",showinfo",
            "-pix_fmt", "yuv420p", "-f", "rawvideo", "pipe:1"
        });
        AddArguments(start, arguments.ToArray());

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("FFmpeg could not probe the song background video.");
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var frameStream = new MemoryStream();
        var copyTask = process.StandardOutput.BaseStream.CopyToAsync(frameStream);

        if (!process.WaitForExit(ProbeTimeoutMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("FFmpeg timed out while reading the first YUV video frame.");
        }

        copyTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        if (process.ExitCode != 0 || frameStream.Length <= 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr)
                ? "The file does not contain a supported video stream."
                : stderr.Trim();
            throw new InvalidDataException(detail);
        }

        var sourceInfo = ParseSourceVideoInfo(stderr);
        if (sourceInfo.Width <= 0 || sourceInfo.Height <= 0)
            throw new InvalidDataException("FFmpeg did not report the source video dimensions.");

        var outputMatch = OutputVideoSizePattern.Match(stderr);
        var outputWidth = sourceInfo.Width;
        var outputHeight = sourceInfo.Height;
        if (outputMatch.Success &&
            int.TryParse(outputMatch.Groups["width"].Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsedWidth) &&
            int.TryParse(outputMatch.Groups["height"].Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsedHeight))
        {
            outputWidth = parsedWidth;
            outputHeight = parsedHeight;
        }
        else
        {
            var scale = Math.Min(1.0, Math.Min(
                MaximumWidth / (double)sourceInfo.Width,
                MaximumHeight / (double)sourceInfo.Height));
            outputWidth = Math.Max(2, (int)Math.Floor(sourceInfo.Width * scale / 2.0) * 2);
            outputHeight = Math.Max(2, (int)Math.Floor(sourceInfo.Height * scale / 2.0) * 2);
        }

        var pixels = frameStream.ToArray();
        var expectedBytes = GetYuvFrameByteCount(outputWidth, outputHeight);
        if (pixels.Length != expectedBytes)
        {
            throw new InvalidDataException(
                $"FFmpeg returned a YUV420 frame with {pixels.Length} bytes; expected {expectedBytes} for {outputWidth}x{outputHeight}.");
        }

        return new FirstYuvFrame(pixels, ParseFrameRate(stderr),
            sourceInfo.Width, sourceInfo.Height, sourceInfo.Codec,
            outputWidth, outputHeight, sourceInfo.FullRange, sourceInfo.ColorMatrix);
    }

    private static FirstRgbaFrame DecodeFirstFrame(
        string ffmpeg, string sourcePath, double seekSeconds, bool seekFromEnd = false)
    {
        var start = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        var arguments = new List<string> { "-hide_banner", "-loglevel", "info", "-nostats" };
        if (seekFromEnd)
            arguments.AddRange(new[] { "-sseof", "-0.1" });
        else if (seekSeconds > 0.001)
            arguments.AddRange(new[] { "-ss", seekSeconds.ToString("0.########", CultureInfo.InvariantCulture) });

        // First-frame probes run while the game may already have one or more
        // realtime decoders active. Keep this short-lived process deliberately
        // single-threaded and avoid the PNG encoder/decoder round-trip: raw RGBA
        // is uploaded directly to a Color texture by the caller.
        arguments.AddRange(new[]
        {
            "-threads", "1", "-filter_threads", "1", "-filter_complex_threads", "1",
            "-i", sourcePath, "-map", "0:v:0", "-frames:v", "1",
            "-vf", InitialScaleFilter + ",setsar=1,showinfo",
            "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1"
        });
        AddArguments(start, arguments.ToArray());

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("FFmpeg could not probe the skin video.");
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var frameStream = new MemoryStream();
        var copyTask = process.StandardOutput.BaseStream.CopyToAsync(frameStream);

        if (!process.WaitForExit(ProbeTimeoutMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("FFmpeg timed out while reading the first frame of the skin video.");
        }

        copyTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        if (process.ExitCode != 0 || frameStream.Length <= 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr)
                ? "The file does not contain a supported video stream."
                : stderr.Trim();
            throw new InvalidDataException(detail);
        }

        var sourceInfo = ParseSourceVideoInfo(stderr);
        if (sourceInfo.Width <= 0 || sourceInfo.Height <= 0)
            throw new InvalidDataException("FFmpeg did not report the source video dimensions.");

        var outputMatch = OutputVideoSizePattern.Match(stderr);
        var outputWidth = sourceInfo.Width;
        var outputHeight = sourceInfo.Height;
        if (outputMatch.Success &&
            int.TryParse(outputMatch.Groups["width"].Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsedWidth) &&
            int.TryParse(outputMatch.Groups["height"].Value, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var parsedHeight))
        {
            outputWidth = parsedWidth;
            outputHeight = parsedHeight;
        }
        else
        {
            var scale = Math.Min(1.0, Math.Min(
                MaximumWidth / (double)sourceInfo.Width,
                MaximumHeight / (double)sourceInfo.Height));
            outputWidth = Math.Max(1, (int)Math.Round(sourceInfo.Width * scale));
            outputHeight = Math.Max(1, (int)Math.Round(sourceInfo.Height * scale));
        }

        var expectedBytes = checked(outputWidth * outputHeight * 4);
        if (expectedBytes > 64 * 1024 * 1024 || frameStream.Length != expectedBytes)
        {
            throw new InvalidDataException(
                $"FFmpeg returned {frameStream.Length} bytes for the first RGBA frame; expected {expectedBytes} for {outputWidth}x{outputHeight}.");
        }

        return new FirstRgbaFrame(frameStream.ToArray(), ParseFrameRate(stderr),
            sourceInfo.Width, sourceInfo.Height, sourceInfo.Codec, outputWidth, outputHeight);
    }

    private static Texture2D CreateRgbaTexture(
        GraphicsDevice graphics, int width, int height, byte[] pixels)
    {
        if (width <= 0 || height <= 0 || pixels.Length != checked(width * height * 4))
            throw new InvalidDataException(
                $"Invalid RGBA video frame dimensions {width}x{height} ({pixels.Length} bytes).");

        var texture = NativeResourceDiagnostics.TrackTexture(
            new Texture2D(graphics, width, height, false, SurfaceFormat.Color),
            NativeResourceCategory.Skin);
        try
        {
            texture.SetData(pixels);
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    private static SourceVideoInfo ParseSourceVideoInfo(string ffmpegInformation)
    {
        var match = InputVideoStreamPattern.Match(ffmpegInformation);
        if (!match.Success ||
            !int.TryParse(match.Groups["width"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var width) ||
            !int.TryParse(match.Groups["height"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var height))
        {
            return new SourceVideoInfo(0, 0, "unknown", false, 0);
        }

        var codec = match.Groups["codec"].Value;
        var metadata = match.Groups["metadata"].Value + match.Groups["tail"].Value;
        var lowerMetadata = metadata.ToLowerInvariant();
        var fullRange = lowerMetadata.Contains("(pc", StringComparison.Ordinal) ||
                        lowerMetadata.Contains(", pc", StringComparison.Ordinal) ||
                        lowerMetadata.Contains("full", StringComparison.Ordinal);
        var colorMatrix = lowerMetadata.Contains("bt2020", StringComparison.Ordinal)
            ? 2
            : lowerMetadata.Contains("bt709", StringComparison.Ordinal)
                ? 1
                : lowerMetadata.Contains("smpte170m", StringComparison.Ordinal) ||
                  lowerMetadata.Contains("bt470", StringComparison.Ordinal) ||
                  lowerMetadata.Contains("smpte240m", StringComparison.Ordinal)
                    ? 0
                    : (width >= 1280 || height > 576 ? 1 : 0);

        return new SourceVideoInfo(width, height,
            string.IsNullOrWhiteSpace(codec) ? "unknown" : codec.ToLowerInvariant(),
            fullRange, colorMatrix);
    }

    private static double ParseFrameRate(string ffmpegInformation)
    {
        var match = FrameRatePattern.Match(ffmpegInformation);
        if (!match.Success ||
            !double.TryParse(match.Groups["fps"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var frameRate) ||
            !double.IsFinite(frameRate) || frameRate <= 0)
        {
            return DefaultFrameRate;
        }

        // A background does not benefit from decoding more frames than a 60 Hz
        // display can present. Keep unusual metadata from creating huge queues or
        // excessive texture uploads as well.
        return Math.Clamp(frameRate, 1.0, MaximumFrameRate);
    }

    private static string BuildPlaybackFilter(
        int width, int height, double frameRate, int sourceWidth, int sourceHeight)
    {
        var filters = new List<string>(4);

        // The first frame determines the output texture dimensions. If the input
        // already has those dimensions, scale/pad/setsar only add a full-frame
        // software filter pass before pixel-format conversion. Keep them only when
        // the source actually needs to be resized or padded.
        if (sourceWidth != width || sourceHeight != height)
        {
            filters.Add($"scale={width}:{height}:force_original_aspect_ratio=decrease");
            filters.Add($"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2");
            filters.Add("setsar=1");
        }

        // Keep the fps filter: rawvideo has no timestamps, so a stable output
        // cadence is required by the frame-index presentation clock. This also
        // normalizes variable-frame-rate sources.
        var fps = frameRate.ToString("0.########", CultureInfo.InvariantCulture);
        filters.Add($"fps=fps={fps}:round=near");
        return string.Join(",", filters);
    }

    private static int ResolveDecoderThreadCount()
    {
        var configured = Environment.GetEnvironmentVariable("TSC_VIDEO_DECODER_THREADS");
        if (int.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out var requested))
            return Math.Clamp(requested, 1, 8);

        // Avoid giving every video decoder every logical core. Use a conservative
        // fraction of the machine's logical processors, capped to limit contention
        // with the game thread and other active video assets.
        var processorCount = Math.Max(1, Environment.ProcessorCount);
        return processorCount <= 2 ? 1 : Math.Clamp(processorCount / 4, 2, 4);
    }

    private static int ResolveFilterThreadCount()
        => Math.Clamp(Environment.ProcessorCount / 4, 1, 2);

    private static bool IsYuvCpuRgbaFallbackEnabled()
    {
        var value = Environment.GetEnvironmentVariable("TSC_VIDEO_YUV_CPU_RGBA");
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsYuvVideoEnabled()
    {
        // YUV420 is the normal video path. Set TSC_VIDEO_USE_YUV=0 (or false/no/off)
        // to force the legacy RGBA pipeline for troubleshooting or unsupported drivers.
        var value = Environment.GetEnvironmentVariable("TSC_VIDEO_USE_YUV");
        if (string.IsNullOrWhiteSpace(value))
            return true;

        return !string.Equals(value, "0", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(value, "no", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(value, "off", StringComparison.OrdinalIgnoreCase);
    }

    private static int ResolveYuvDebugPlane()
    {
        var value = Environment.GetEnvironmentVariable("TSC_VIDEO_YUV_DEBUG");
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var plane)
            ? Math.Clamp(plane, 0, 3)
            : 0;
    }

    private static bool IsYuvPlaneDiagnosticsEnabled()
    {
        var value = Environment.GetEnvironmentVariable("TSC_VIDEO_YUV_DIAGNOSTICS");
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDiagnosticsEnabled()
    {
        var value = Environment.GetEnvironmentVariable("TSC_VIDEO_DIAGNOSTICS");
        return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private void MaybeLogDiagnostics()
    {
        if (!_diagnosticsEnabled)
            return;

        var now = Stopwatch.GetTimestamp();
        var previous = Interlocked.Read(ref _diagnosticWindowStartTimestamp);
        var elapsedTicks = now - previous;
        if (elapsedTicks < Stopwatch.Frequency * DiagnosticsIntervalSeconds ||
            Interlocked.CompareExchange(ref _diagnosticWindowStartTimestamp, now, previous) != previous)
        {
            return;
        }

        var elapsedSeconds = elapsedTicks / (double)Stopwatch.Frequency;
        var decodedFrames = Interlocked.Exchange(ref _diagnosticDecodedFrames, 0);
        var frameReadTicks = Interlocked.Exchange(ref _diagnosticFrameReadTicks, 0);
        var maxFrameReadTicks = Interlocked.Exchange(ref _diagnosticMaxFrameReadTicks, 0);
        var uploadedFrames = Interlocked.Exchange(ref _diagnosticUploadedFrames, 0);
        var uploadTicks = Interlocked.Exchange(ref _diagnosticUploadTicks, 0);
        var maxUploadTicks = Interlocked.Exchange(ref _diagnosticMaxUploadTicks, 0);
        var yuvTextureSetTicks = Interlocked.Exchange(ref _diagnosticYuvTextureSetTicks, 0);
        var skippedFrames = Interlocked.Exchange(ref _diagnosticSkippedFrames, 0);
        var starvedUpdates = Interlocked.Exchange(ref _diagnosticStarvedUpdates, 0);
        var queueHighWater = Interlocked.Exchange(ref _diagnosticQueueHighWater, 0);
        int queueDepth;
        lock (_frameLock)
            queueDepth = _readyFrames.Count;

        var averageReadMs = decodedFrames > 0
            ? frameReadTicks * 1000.0 / Stopwatch.Frequency / decodedFrames
            : 0.0;
        var averageUploadMs = uploadedFrames > 0
            ? uploadTicks * 1000.0 / Stopwatch.Frequency / uploadedFrames
            : 0.0;
        var averageYuvSetDataMs = uploadedFrames > 0
            ? yuvTextureSetTicks * 1000.0 / Stopwatch.Frequency / uploadedFrames
            : 0.0;
        var usesYuvAtlasUpload = _yuvOutput && _rgbaFallbackTexture is null;
        var uploadBytesPerFrame = usesYuvAtlasUpload
            ? _frameBytes
            : (_yuvOutput ? checked((long)_videoWidth * _videoHeight * 4L) : _frameBytes);
        var uploadMegabytesPerSecond = uploadedFrames * (double)uploadBytesPerFrame /
            elapsedSeconds / (1024.0 * 1024.0);
        var message =
            $"VIDEO_PLAYER_STATS file={Path.GetFileName(_sourcePath)} codec={_sourceCodec} source={_sourceWidth}x{_sourceHeight} size={Width}x{Height} fps={_frameRate.ToString("0.###", CultureInfo.InvariantCulture)} " +
            $"decoder_threads={_decoderThreads} filter_threads={_filterThreads} " +
            $"pixel_format={(usesYuvAtlasUpload ? "yuv420p-alpha8-atlas" : "rgba")} upload_bytes_per_frame={uploadBytesPerFrame} color_matrix={_colorMatrix} full_range={_fullRange.ToString().ToLowerInvariant()} " +
            $"decoded_fps={(decodedFrames / elapsedSeconds).ToString("0.##", CultureInfo.InvariantCulture)} " +
            $"uploaded_fps={(uploadedFrames / elapsedSeconds).ToString("0.##", CultureInfo.InvariantCulture)} " +
            $"upload_avg_ms={averageUploadMs.ToString("0.###", CultureInfo.InvariantCulture)} " +
            $"upload_max_ms={(maxUploadTicks * 1000.0 / Stopwatch.Frequency).ToString("0.###", CultureInfo.InvariantCulture)} " +
            $"texture_setdata_avg_ms={averageYuvSetDataMs.ToString("0.###", CultureInfo.InvariantCulture)} " +
            $"frame_read_avg_ms={averageReadMs.ToString("0.###", CultureInfo.InvariantCulture)} " +
            $"frame_read_max_ms={(maxFrameReadTicks * 1000.0 / Stopwatch.Frequency).ToString("0.###", CultureInfo.InvariantCulture)} " +
            $"upload_mb_s={uploadMegabytesPerSecond.ToString("0.##", CultureInfo.InvariantCulture)} " +
            $"skipped={skippedFrames} starved_updates={starvedUpdates} queue={queueDepth}/{queueHighWater}";

        // Log I/O is kept off the graphics thread. Diagnostics are opt-in because
        // per-frame instrumentation is intended for short profiling sessions.
        _ = Task.Run(() => Program.LogSkin(message));
    }

    private static void UpdateMaximum(ref long target, long value)
    {
        var current = Interlocked.Read(ref target);
        while (value > current)
        {
            var observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
                return;
            current = observed;
        }
    }

    private static void UpdateMaximum(ref int target, int value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
                return;
            current = observed;
        }
    }

    private static void AddArguments(ProcessStartInfo start, params string[] arguments)
    {
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        lock (_frameLock)
        {
            _readyFrames.Clear();
            _freeBuffers.Clear();
            Monitor.PulseAll(_frameLock);
        }

        try
        {
            if (!_decoderProcess.HasExited)
                _decoderProcess.Kill(entireProcessTree: true);
        }
        catch
        {
            // The decoder may already have exited or be closing its output pipe.
        }

        try { _decoderProcess.WaitForExit(1000); } catch { }
        try { _decoderThread.Join(500); } catch { }
        try { _ = _stderrTask.GetAwaiter().GetResult(); } catch { }
        try { _decoderProcess.Dispose(); } catch { }
        _texture.Dispose();
        _rgbaFallbackTexture?.Dispose();
    }
}
