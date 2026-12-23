using Microsoft.Xna.Framework.Graphics;
using TSC.Rendering;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace TSC;

/// <summary>
/// Decodes a silent video ahead of playback into a small bounded
/// RGBA frame queue. Frames are uploaded on the graphics thread when
/// SkinAssetStore.Update is called. Skin-owned videos use a stopwatch; song
/// background videos use the chart clock and stop at the end of the file.
/// </summary>
internal sealed class SkinVideoPlayer : IDisposable
{
    private const int MaximumWidth = 1920;
    private const int MaximumHeight = 1080;
    private const int ProbeTimeoutMilliseconds = 15000;
    private const int FrameBufferCount = 4;
    private const double DefaultFrameRate = 30.0;
    private const double MaximumFrameRate = 60.0;

    private static readonly Regex FrameRatePattern = new(
        @"(?<fps>\d+(?:\.\d+)?)\s+fps\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static string InitialScaleFilter =>
        $"scale=w='min({MaximumWidth},iw)':h='min({MaximumHeight},ih)':force_original_aspect_ratio=decrease";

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
    private volatile bool _disposed;
    private string? _playbackError;
    private long _lastUpdateTimestamp;
    private long _playbackElapsedTicks;
    private long _nextDecodedFrameIndex;

    private readonly record struct DecodedFrame(long Index, byte[] Pixels);

    internal readonly record struct PreparedChartFrame(
        string Ffmpeg, byte[] Pixels, double FrameRate, bool SeekFromEnd);

    public Texture2D Texture { get; }
    public int Width => Texture.Width;
    public int Height => Texture.Height;
    public double FrameRate => _frameRate;

    private SkinVideoPlayer(
        string ffmpeg,
        string sourcePath,
        Texture2D texture,
        double frameRate,
        bool loop,
        double chartStartSeconds,
        bool seekFromEnd)
    {
        Texture = texture;
        _frameRate = frameRate;
        _loop = loop;
        _seekFromEnd = seekFromEnd;
        _chartStartSeconds = Math.Max(0.0, chartStartSeconds);
        _lastUpdateTimestamp = Stopwatch.GetTimestamp();

        var frameBytes = checked(texture.Width * texture.Height * 4);
        for (var i = 0; i < FrameBufferCount; i++)
            _freeBuffers.Enqueue(new byte[frameBytes]);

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
            "-threads", "2", "-filter_threads", "1", "-i", sourcePath,
            "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", BuildPlaybackFilter(texture.Width, texture.Height, _frameRate),
            "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1"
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
        => TryCreateCore(graphics, sourcePath, loop: false,
            chartStartSeconds: Math.Max(0.0, double.IsFinite(chartStartSeconds) ? chartStartSeconds : 0.0), out error);

    /// <summary>
    /// Decodes the requested chart-time frame without touching the graphics
    /// device. Editor seeks run this work on a background task so dragging the
    /// timeline never waits for FFmpeg to seek and decode a PNG on the UI thread.
    /// </summary>
    internal static PreparedChartFrame PrepareChartStartFrame(string sourcePath, double chartStartSeconds)
    {
        var ffmpeg = FfmpegExecutableResolver.FindExecutable();
        if (string.IsNullOrWhiteSpace(ffmpeg))
            throw new FileNotFoundException("FFmpeg is required to play song background videos.");

        var startSeconds = Math.Max(0.0,
            double.IsFinite(chartStartSeconds) ? chartStartSeconds : 0.0);
        try
        {
            var firstFrame = DecodeFirstFrame(ffmpeg, sourcePath, startSeconds);
            return new PreparedChartFrame(ffmpeg, firstFrame.Pixels, firstFrame.FrameRate, false);
        }
        catch (InvalidDataException) when (startSeconds > 0.001)
        {
            // Seeking beyond the video duration should hold its final frame,
            // not make the background disappear when the chart continues.
            var lastFrame = DecodeFirstFrame(ffmpeg, sourcePath, 0.0, seekFromEnd: true);
            return new PreparedChartFrame(ffmpeg, lastFrame.Pixels, lastFrame.FrameRate, true);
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
        try
        {
            using (var stream = new MemoryStream(prepared.Pixels, writable: false))
            {
                texture = NativeResourceDiagnostics.TrackTexture(
                    Texture2D.FromStream(graphics, stream),
                    NativeResourceCategory.Skin);
            }

            var player = new SkinVideoPlayer(prepared.Ffmpeg, sourcePath, texture,
                prepared.FrameRate, false, chartStartSeconds, prepared.SeekFromEnd);
            texture = null;
            Program.LogSkin(
                $"SONG_BACKGROUND_VIDEO_SEEK_READY path={sourcePath} size={player.Width}x{player.Height} fps={player.FrameRate.ToString("0.###", CultureInfo.InvariantCulture)} chart_time={chartStartSeconds.ToString("0.###", CultureInfo.InvariantCulture)}");
            return player;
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
        error = null;
        Texture2D? texture = null;
        try
        {
            var ffmpeg = FfmpegExecutableResolver.FindExecutable();
            if (string.IsNullOrWhiteSpace(ffmpeg))
                throw new FileNotFoundException("FFmpeg is required to play video assets in skins.");

            var seekFromEnd = false;
            (byte[] Pixels, double FrameRate) firstFrame;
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

            using (var stream = new MemoryStream(firstFrame.Pixels, writable: false))
            {
                texture = NativeResourceDiagnostics.TrackTexture(
                    Texture2D.FromStream(graphics, stream),
                    NativeResourceCategory.Skin);
            }

            var player = new SkinVideoPlayer(ffmpeg, sourcePath, texture, firstFrame.FrameRate,
                loop, chartStartSeconds, seekFromEnd);
            texture = null; // Ownership transfers to the player.
            Program.LogSkin(
                $"SKIN_VIDEO_STARTED path={sourcePath} size={player.Width}x{player.Height} fps={player.FrameRate.ToString("0.###", CultureInfo.InvariantCulture)} loop={loop.ToString().ToLowerInvariant()} chart_start={chartStartSeconds.ToString("0.###", CultureInfo.InvariantCulture)} audio=false");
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
    }

    /// <summary>Uploads the frame corresponding to absolute chart-clock seconds.</summary>
    public void UpdateAt(double chartSeconds)
    {
        if (_disposed)
            return;
        var elapsed = Math.Max(0.0, (double.IsFinite(chartSeconds) ? chartSeconds : 0.0) - _chartStartSeconds);
        var targetFrameIndex = (long)Math.Floor(elapsed * _frameRate);
        UploadFrameAtIndex(targetFrameIndex);
    }

    private void UploadFrameAtIndex(long targetFrameIndex)
    {
        byte[]? frameToUpload = null;
        lock (_frameLock)
        {
            if (_disposed)
                return;

            while (_readyFrames.Count > 0 && _readyFrames.Peek().Index <= targetFrameIndex)
            {
                if (frameToUpload is not null)
                    _freeBuffers.Enqueue(frameToUpload);

                frameToUpload = _readyFrames.Dequeue().Pixels;
            }

            if (frameToUpload is not null)
                Monitor.PulseAll(_frameLock);
        }

        if (frameToUpload is null)
            return;

        try
        {
            if (!_disposed && Texture is not null)
                Texture.SetData(frameToUpload);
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
            lock (_frameLock)
            {
                if (!_disposed)
                    _freeBuffers.Enqueue(frameToUpload);
                Monitor.PulseAll(_frameLock);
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

                if (!ReadFrame(output, activeBuffer))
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

    private static (byte[] Pixels, double FrameRate) DecodeFirstFrame(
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
            "-threads", "2", "-filter_threads", "1", "-i", sourcePath,
            "-map", "0:v:0", "-frames:v", "1",
            "-vf", InitialScaleFilter,
            "-f", "image2pipe", "-vcodec", "png", "pipe:1"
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

        if (frameStream.Length > 64L * 1024 * 1024)
            throw new InvalidDataException("The first decoded video frame is unexpectedly large.");

        return (frameStream.ToArray(), ParseFrameRate(stderr));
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

    private static string BuildPlaybackFilter(int width, int height, double frameRate)
    {
        // Keep a fixed output size for rawvideo even if a source changes its
        // resolution mid-stream. Preserve its aspect ratio and pad if needed.
        // Normalize VFR input to a steady cadence using the source's reported rate.
        var fps = frameRate.ToString("0.########", CultureInfo.InvariantCulture);
        return $"scale={width}:{height}:force_original_aspect_ratio=decrease," +
               $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=fps={fps}:round=near";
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
        Texture.Dispose();
    }
}
