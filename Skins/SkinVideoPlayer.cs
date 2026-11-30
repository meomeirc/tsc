using Microsoft.Xna.Framework.Graphics;
using TSC.Rendering;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace TSC;

/// <summary>
/// Decodes a looping, silent skin video ahead of playback into a small bounded
/// RGBA frame queue. Frames are uploaded on the graphics thread when
/// SkinAssetStore.Update is called.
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
    private volatile bool _disposed;
    private string? _playbackError;
    private long _lastUpdateTimestamp;
    private long _playbackElapsedTicks;
    private long _nextDecodedFrameIndex;

    private readonly record struct DecodedFrame(long Index, byte[] Pixels);

    public Texture2D Texture { get; }
    public int Width => Texture.Width;
    public int Height => Texture.Height;
    public double FrameRate => _frameRate;

    private SkinVideoPlayer(string ffmpeg, string sourcePath, Texture2D texture, double frameRate)
    {
        Texture = texture;
        _frameRate = frameRate;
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
        AddArguments(start,
            "-hide_banner", "-loglevel", "error", "-nostats",
            "-stream_loop", "-1", "-threads", "2", "-filter_threads", "1", "-i", sourcePath,
            "-map", "0:v:0", "-an", "-sn", "-dn",
            "-vf", BuildPlaybackFilter(texture.Width, texture.Height, _frameRate),
            "-pix_fmt", "rgba", "-f", "rawvideo", "pipe:1");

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
    {
        error = null;
        Texture2D? texture = null;
        try
        {
            var ffmpeg = FfmpegExecutableResolver.FindExecutable();
            if (string.IsNullOrWhiteSpace(ffmpeg))
                throw new FileNotFoundException("FFmpeg is required to play video assets in skins.");

            var firstFrame = DecodeFirstFrame(ffmpeg, sourcePath);
            using (var stream = new MemoryStream(firstFrame.Pixels, writable: false))
            {
                texture = NativeResourceDiagnostics.TrackTexture(
                    Texture2D.FromStream(graphics, stream),
                    NativeResourceCategory.Skin);
            }

            var player = new SkinVideoPlayer(ffmpeg, sourcePath, texture, firstFrame.FrameRate);
            texture = null; // Ownership transfers to the player.
            Program.LogSkin(
                $"SKIN_VIDEO_STARTED path={sourcePath} size={player.Width}x{player.Height} fps={player.FrameRate.ToString("0.###", CultureInfo.InvariantCulture)} loop=true audio=false");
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
            if (!_disposed)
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
                var detail = string.IsNullOrWhiteSpace(stderr)
                    ? "FFmpeg stopped decoding before the skin video was disposed."
                    : stderr.Trim();
                Interlocked.CompareExchange(ref _playbackError, detail, null);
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

    private static (byte[] Pixels, double FrameRate) DecodeFirstFrame(string ffmpeg, string sourcePath)
    {
        var start = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        AddArguments(start,
            "-hide_banner", "-loglevel", "info", "-nostats", "-threads", "2", "-filter_threads", "1", "-i", sourcePath,
            "-map", "0:v:0", "-frames:v", "1",
            "-vf", InitialScaleFilter,
            "-f", "image2pipe", "-vcodec", "png", "pipe:1");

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
