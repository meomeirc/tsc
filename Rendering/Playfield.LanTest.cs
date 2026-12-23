using Microsoft.Xna.Framework;
using Rectangle = Microsoft.Xna.Framework.Rectangle;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using TSC.Ares;

namespace TSC.Rendering;

public sealed partial class Playfield
{
    private const int EditorLanTestPort = 8765;
    private const int EditorLanTestSegmentPaddingBeats = 5;
    private readonly object _editorLanTestSync = new();
    private LanEditorTestService? _editorLanTestService;
    private string? _editorLanTestWorkspace;
    private int _editorLanTestGeneration;
    private volatile bool _editorLanTestBusy;
    private volatile bool _editorLanTestRunning;
    private string _editorLanTestStatus = "Not running";
    private string _editorLanTestDetails = "Start Local Test to prepare this song for ReSONANCE.";
    private string _editorLanTestAddress = string.Empty;
    private string _editorLanTestChartSummary = "No charts exported";
    private bool _editorLanTestLegacyMode;
    private bool _editorLanTestDataStale;
    private long _editorLanTestChangeRevision;
    private AdbReverseBridge? _editorLanTestAdbBridge;
    private string _editorLanTestAdbStatus = "Enabled — server stopped";
    private string _editorLanTestAdbDetails = "Start Local Test to connect an Android device through ADB.";
    private bool _editorLanTestAdbAvailable;
    private bool _editorLanTestTransportChangePending;
    private string[] _editorLanTestAdbDevices = [];
    private readonly HashSet<string> _editorLanTestAdbWirelessSerials = new(StringComparer.Ordinal);
    private bool _editorLanTestAdbWizardOpen;
    private string _editorLanTestAdbWizardMode = "USB";
    // Segment markers are session-only and store time relative to the music origin,
    // not raw ticks, so they stay aligned when the active difficulty changes.
    private double? _editorLanTestSegmentStartAudioOffsetSeconds;
    private double? _editorLanTestSegmentEndAudioOffsetSeconds;
    private bool _editorLanTestSegmentStartPlacementPending;
    private bool _editorLanTestSegmentEndPlacementPending;

    private bool IsEditorLanTestSegmentActive =>
        _editorLanTestSegmentStartAudioOffsetSeconds.HasValue ||
        _editorLanTestSegmentEndAudioOffsetSeconds.HasValue;
    private string _editorLanTestAdbPairAddress = string.Empty;
    private string _editorLanTestAdbPairCode = string.Empty;

    private sealed record EditorLanTestSnapshot(
        byte[] MusicBytes,
        Dictionary<string, byte[]> Charts,
        byte[]? MetadataPacket,
        byte[] SongJsonBytes,
        byte[]? CoverBytes,
        byte[]? PreviewBytes,
        byte[]? VideoBytes,
        string VideoExtension,
        long Revision,
        string ChartSummary);

    private bool IsEditorLanTestMusicAvailable()
    {
        if (_editorSharedMusicBytes is { Length: > 0 } || _loadedMusicBytes is { Length: > 0 } ||
            _editorDifficultyStates.Values.Any(state => state.MusicBytes is { Length: > 0 }))
            return true;

        if (!string.IsNullOrWhiteSpace(_tstsWorkingDirectory) &&
            (File.Exists(Path.Combine(_tstsWorkingDirectory, "song.opus")) ||
             File.Exists(Path.Combine(_tstsWorkingDirectory, "music.opus"))))
            return true;

        if (string.IsNullOrWhiteSpace(_loadedSourcePath))
            return false;

        var directory = Path.GetDirectoryName(_loadedSourcePath);
        if (string.IsNullOrWhiteSpace(directory))
            return false;

        foreach (var candidate in new[]
        {
            !string.IsNullOrWhiteSpace(_chart?.MusicPath) ? Path.Combine(directory, _chart.MusicPath) : string.Empty,
            Path.Combine(directory, "music.opus"),
            Path.Combine(directory, "song.opus"),
            Path.Combine(directory, "..", "music.opus"),
            Path.Combine(directory, "..", "song.opus")
        })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                return true;
        }

        return false;
    }

    private bool HasEditorLanTestChartContent(AresChart chart)
        => chart.Events.Any(ev => ev.Kind == "Note" && ev.RawType == 1 && ev.Track is >= 0 and <= 15);

    private string GetEditorLanTestChartSummary()
    {
        if (_chart is null)
            return "Open a chart first";

        var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
        var names = new List<string>();
        foreach (var code in EditorDifficultyCodes)
        {
            if (!IsEditorDifficultyEnabled(code))
                continue;

            if (string.Equals(code, activeCode, StringComparison.OrdinalIgnoreCase))
            {
                names.Add(GetEditorLanTestServiceDifficulty(code));
                continue;
            }

            if (_editorDifficultyStates.TryGetValue(code, out var state) &&
                (state.HasSourceChart || HasEditorLanTestChartContent(state.Chart)))
                names.Add(GetEditorLanTestServiceDifficulty(code));
        }

        return names.Count == 0 ? "No enabled charts" : string.Join(" · ", names);
    }

    private static string GetEditorLanTestServiceDifficulty(string code)
        => code.ToLowerInvariant() switch
        {
            "ez" => "easy",
            "nm" => "normal",
            "hd" => "hard",
            "ex" => "expert",
            "xt" => "sc",
            _ => throw new InvalidOperationException($"Unsupported editor difficulty: {code}")
        };

    private EditorLanTestSnapshot CaptureEditorLanTestSnapshot()
    {
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("Open a chart in the editor before starting Local Test.");

        if (!_editorDifficultySessionActive)
            InitializeEditorDifficultySession();

        SyncSharedEditorMetadataToDifficultyStates();
        StoreActiveEditorDifficulty();

        // The active difficulty defines the time window. Segment bounds are
        // stored relative to its audio origin so the same music interval can be
        // mapped into every enabled difficulty's own tempo map.
        var segmentActive = IsEditorLanTestSegmentActive;
        double segmentStartOffset = 0;
        double segmentEndOffset = 0;
        double segmentPaddingSeconds = 0;
        if (segmentActive)
        {
            var activeTempo = new TempoMap(_chart);
            var activeOriginSeconds = activeTempo.TickToSeconds(_chart.AudioOriginTick);
            var activeEndTick = GetEditorLanTestChartEndTick();
            segmentStartOffset = _editorLanTestSegmentStartAudioOffsetSeconds ??
                (activeTempo.TickToSeconds(0) - activeOriginSeconds);
            segmentEndOffset = _editorLanTestSegmentEndAudioOffsetSeconds ??
                (activeTempo.TickToSeconds(activeEndTick) - activeOriginSeconds);
            if (segmentEndOffset <= segmentStartOffset)
                throw new InvalidOperationException("The test segment end must be after its start.");

            // Five beats of count-in before the selected chart position. It is
            // measured using the BPM at the selected start so all difficulties
            // receive the same real-time audio lead-in.
            var selectedStartTick = activeTempo.SecondsToTick(activeOriginSeconds + segmentStartOffset);
            var selectedStartBpm = activeTempo.BpmAt(selectedStartTick);
            segmentPaddingSeconds = EditorLanTestSegmentPaddingBeats * 60.0 / selectedStartBpm;
        }

        // Segment audio is encoded once from the untouched source, with trimming
        // and the committed volume filter in the same FFmpeg pass. Full-chart
        // testing continues to use the existing export path.
        byte[]? music;
        try
        {
            music = segmentActive
                ? CreateEditorLanTestSegmentMusicBytes(segmentStartOffset, segmentEndOffset, segmentPaddingSeconds)
                : GetEditorMusicBytesForExport();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
        {
            throw new InvalidOperationException($"Could not prepare the song audio for Local Test: {ex.Message}", ex);
        }

        if (music is not { Length: > 0 } && !string.IsNullOrWhiteSpace(_tstsWorkingDirectory))
        {
            foreach (var name in new[] { "song.opus", "music.opus" })
            {
                var path = Path.Combine(_tstsWorkingDirectory, name);
                if (File.Exists(path))
                {
                    try { music = File.ReadAllBytes(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new InvalidOperationException($"Could not read the song music: {ex.Message}", ex);
                    }
                    break;
                }
            }
        }

        // External ARES charts commonly sit beside song.opus rather than music.opus.
        // Match the availability probe so the button cannot appear enabled for audio
        // that the export path then fails to locate.
        if (music is not { Length: > 0 } && !string.IsNullOrWhiteSpace(_loadedSourcePath))
        {
            var sourceDirectory = Path.GetDirectoryName(_loadedSourcePath);
            if (!string.IsNullOrWhiteSpace(sourceDirectory))
            {
                var candidates = new List<string>();
                if (!string.IsNullOrWhiteSpace(_chart.MusicPath))
                    candidates.Add(Path.Combine(sourceDirectory, _chart.MusicPath));
                candidates.Add(Path.Combine(sourceDirectory, "music.opus"));
                candidates.Add(Path.Combine(sourceDirectory, "song.opus"));
                candidates.Add(Path.Combine(sourceDirectory, "..", "music.opus"));
                candidates.Add(Path.Combine(sourceDirectory, "..", "song.opus"));

                foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!File.Exists(candidate))
                        continue;
                    try
                    {
                        music = File.ReadAllBytes(candidate);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new InvalidOperationException($"Could not read the song music: {ex.Message}", ex);
                    }
                    break;
                }
            }
        }

        if (music is not { Length: > 0 })
            throw new InvalidOperationException("No song music is loaded. Use INFO → MEDIA → MUSIC to import it first.");

        var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
        var charts = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var packageChartModels = new Dictionary<string, AresChart>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in EditorDifficultyCodes)
        {
            if (!IsEditorDifficultyEnabled(code))
                continue;

            AresChart? chart;
            byte[]? headerTemplate;
            if (string.Equals(code, activeCode, StringComparison.OrdinalIgnoreCase))
            {
                chart = _chart;
                headerTemplate = _loadedAresHeaderTemplate;
            }
            else if (_editorDifficultyStates.TryGetValue(code, out var state) &&
                     (state.HasSourceChart || HasEditorLanTestChartContent(state.Chart)))
            {
                chart = state.Chart;
                headerTemplate = state.AresHeaderTemplate;
            }
            else
            {
                continue;
            }

            var serverDifficulty = GetEditorLanTestServiceDifficulty(code);
            var exportChart = segmentActive
                ? LocalTestSegmentBuilder.CreateSegment(
                    chart,
                    segmentStartOffset,
                    segmentEndOffset,
                    segmentPaddingSeconds,
                    clampEndToChartEnd: !_editorLanTestSegmentEndAudioOffsetSeconds.HasValue)
                : chart;
            charts[serverDifficulty] = AresWriter.BuildBytes(exportChart, headerTemplate);
            packageChartModels[serverDifficulty] = chart;
        }

        if (charts.Count == 0)
            throw new InvalidOperationException("No enabled ARES charts are available to test.");

        var order = new[] { "easy", "normal", "hard", "expert", "sc" };
        var scPasscode = packageChartModels.TryGetValue("sc", out var scMetadataChart)
            ? scMetadataChart.ScPasscode
            : null;
        var metadataPacket = CaptureEditorLanTestMetadataPacket(scPasscode,
            out var packageCoverBytes, out var packagePreviewBytes);
        LanEditorTestMetadataPayload? metadataPayload = null;
        if (metadataPacket is { Length: > 0 })
        {
            try { metadataPayload = LanEditorTestMetadataPacket.Decode(metadataPacket); }
            catch (InvalidDataException ex) { TSC.Program.LogRuntime("LAN_TEST_METADATA_DECODE_FAILED error=" + ex.Message); }
        }
        var songJsonBytes = BuildEditorLanTestSongJson(packageChartModels, metadataPayload);
        var coverBytes = metadataPayload?.Cover ?? packageCoverBytes;
        var previewBytes = packagePreviewBytes ?? metadataPayload?.Preview;
        byte[]? videoBytes = null;
        var videoExtension = ".webm";
        bool includeBackgroundVideo;
        lock (_editorLanTestSync)
            includeBackgroundVideo = !_editorLanTestLegacyMode;
        if (includeBackgroundVideo)
        {
            var videoPath = ResolveSongBackgroundVideoPath();
            if (!string.IsNullOrWhiteSpace(videoPath) && File.Exists(videoPath))
            {
                try
                {
                    videoBytes = File.ReadAllBytes(videoPath);
                    videoExtension = string.Equals(Path.GetExtension(videoPath), ".mp4", StringComparison.OrdinalIgnoreCase) ? ".mp4" : ".webm";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException("Could not read the background video for Local Test: " + ex.Message, ex);
                }
            }
        }
        return new EditorLanTestSnapshot(music.ToArray(), charts, metadataPacket, songJsonBytes,
            coverBytes, previewBytes, videoBytes, videoExtension,
            _editorLanTestChangeRevision,
            string.Join(" · ", charts.Keys.OrderBy(name => Array.IndexOf(order, name))));
    }

    private byte[] BuildEditorLanTestSongJson(
        IReadOnlyDictionary<string, AresChart> charts,
        LanEditorTestMetadataPayload? metadata)
    {
        var source = _chart ?? throw new InvalidOperationException("Open a chart before exporting Local Test metadata.");
        var root = new JsonObject
        {
            ["schema"] = 3,
            ["title"] = metadata?.Title ?? (string.IsNullOrWhiteSpace(source.Name) ? "Local Test" : source.Name),
            ["artist"] = metadata?.Artist ?? (string.IsNullOrWhiteSpace(source.Artist) ? "Unknown" : source.Artist),
            ["audio_format"] = "ogg-opus",
            ["description"] = source.Description ?? string.Empty,
            ["mapper"] = source.Mapper ?? string.Empty,
            ["version"] = source.Version ?? "1.0.0",
            ["element"] = string.IsNullOrWhiteSpace(source.Element) ? "DANCER" : source.Element
        };
        var bpm = metadata?.Bpm ?? source.MetadataBpm;
        if (double.IsFinite(bpm) && bpm is > 0 and <= 10000)
            root["bpm"] = bpm;

        var levels = new JsonObject();
        var windows = new JsonObject();
        foreach (var (difficulty, chart) in charts)
        {
            if (chart.Level.HasValue)
                levels[difficulty] = chart.Level.Value;

            var editorDifficulty = GetEditorDifficultyCode(difficulty);
            if (!IsEditorCustomJudgementWindowsEnabled(editorDifficulty))
                continue;

            static int Window(double value)
                => checked((int)Math.Clamp(Math.Round(value, MidpointRounding.AwayFromZero), 1, int.MaxValue));
            var perfectPlus = Window(chart.PerfectPlusWindowMs);
            var perfect = Math.Max(perfectPlus, Window(chart.PerfectWindowMs));
            var good = Math.Max(perfect, Window(chart.GoodWindowMs));
            windows[difficulty] = new JsonObject
            {
                ["perfect_plus"] = perfectPlus,
                ["perfect"] = perfect,
                ["good"] = good
            };
        }
        if (levels.Count > 0)
            root["difficulty_levels"] = levels;
        if (windows.Count > 0)
            root["judgment_windows_ms"] = windows;

        if (charts.TryGetValue("sc", out var scChart) && !string.IsNullOrWhiteSpace(scChart.ScPasscode))
            root["sc_passcode"] = scChart.ScPasscode;

        return Encoding.UTF8.GetBytes(root.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true
        }) + Environment.NewLine);
    }

    private byte[] CreateEditorLanTestSegmentMusicBytes(
        double startAudioOffsetSeconds, double endAudioOffsetSeconds, double leadingPaddingSeconds)
    {
        var (sourceBytes, sourceExtension) = GetEditorLanTestSegmentMusicSource();
        if (sourceBytes is not { Length: > 0 })
            throw new InvalidOperationException("The original session audio is unavailable, so a safe segment copy cannot be created.");

        // Start the music up to five beats before the selected chart position.
        // If that would precede the source file, prepend the missing part as
        // silence so the temporary audio and chart both begin at tick zero.
        var requestedSourceStart = startAudioOffsetSeconds - leadingPaddingSeconds;
        var startSeconds = Math.Max(0, requestedSourceStart);
        var leadingSilenceSeconds = Math.Max(0, -requestedSourceStart);
        var endSeconds = Math.Max(0, endAudioOffsetSeconds);
        var sourceDurationSeconds = endSeconds - startSeconds;
        var durationSeconds = sourceDurationSeconds + leadingSilenceSeconds;
        if (!double.IsFinite(durationSeconds) || sourceDurationSeconds <= 0.001 || durationSeconds <= 0.001)
            throw new InvalidOperationException("The selected segment contains no music. Move the end marker later.");

        var ffmpeg = FindTstsFfmpegExecutable();
        if (ffmpeg is null)
            throw ExternalDependencyPrompts.CreateFfmpegNotFoundException("trim a Local Test segment");

        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "TSC-local-test-segment-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryDirectory);
        var extension = NormalizeEditorAudioSourceExtension("source" + sourceExtension);
        var inputPath = Path.Combine(temporaryDirectory, "source" + extension);
        var outputPath = Path.Combine(temporaryDirectory, "segment.opus");
        try
        {
            File.WriteAllBytes(inputPath, sourceBytes);
            var arguments = new List<string>
            {
                "-hide_banner", "-loglevel", "error", "-y", "-i", inputPath,
                "-ss", startSeconds.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture),
                "-t", durationSeconds.ToString("0.########", System.Globalization.CultureInfo.InvariantCulture),
                "-map", "0:a:0", "-vn", "-ac", "2", "-ar", "48000"
            };
            var audioFilters = new List<string>();
            if (leadingSilenceSeconds > 0.001)
            {
                var delayMilliseconds = checked((long)Math.Round(
                    leadingSilenceSeconds * 1000.0, MidpointRounding.AwayFromZero));
                audioFilters.Add($"adelay={delayMilliseconds}:all=1");
            }
            if (_editorMusicVolumePercent < 100)
            {
                var gain = Math.Clamp(_editorMusicVolumePercent, 0, 100) / 100.0;
                audioFilters.Add("volume=" + gain.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + ":precision=double");
            }
            if (audioFilters.Count > 0)
            {
                arguments.Add("-af");
                arguments.Add(string.Join(",", audioFilters));
            }
            arguments.AddRange(new[]
            {
                "-c:a", "libopus", "-b:a", "160k", "-application", "audio",
                "-vbr", "on", "-f", "opus", outputPath
            });
            RunEditorPreviewFfmpeg(ffmpeg, arguments);
            if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                throw new InvalidDataException("FFmpeg produced an empty audio segment.");
            return File.ReadAllBytes(outputPath);
        }
        finally
        {
            try { Directory.Delete(temporaryDirectory, recursive: true); } catch { }
        }
    }

    private (byte[]? Bytes, string Extension) GetEditorLanTestSegmentMusicSource()
    {
        if (_editorOriginalMusicSourceBytes is { Length: > 0 } source)
            return (source.ToArray(), _editorOriginalMusicSourceExtension);
        if (_editorOriginalMusicOpusBytes is { Length: > 0 } originalOpus)
            return (originalOpus.ToArray(), ".opus");
        if (_editorSharedMusicBytes is { Length: > 0 } shared)
            return (shared.ToArray(), ".opus");
        if (_loadedMusicBytes is { Length: > 0 } loaded)
            return (loaded.ToArray(), ".opus");
        var stateMusic = _editorDifficultyStates.Values
            .Select(state => state.MusicBytes)
            .FirstOrDefault(bytes => bytes is { Length: > 0 });
        if (stateMusic is { Length: > 0 })
            return (stateMusic.ToArray(), ".opus");

        if (!string.IsNullOrWhiteSpace(_tstsWorkingDirectory))
        {
            foreach (var name in new[] { "song.opus", "music.opus" })
            {
                var path = Path.Combine(_tstsWorkingDirectory, name);
                if (File.Exists(path))
                    return (File.ReadAllBytes(path), ".opus");
            }
        }

        if (!string.IsNullOrWhiteSpace(_loadedSourcePath))
        {
            var sourcePath = Path.GetFullPath(_loadedSourcePath);
            var directory = Directory.Exists(sourcePath) ? sourcePath : Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                var candidates = new List<string>();
                if (!string.IsNullOrWhiteSpace(_chart?.MusicPath))
                    candidates.Add(Path.Combine(directory, _chart.MusicPath));
                candidates.AddRange(new[]
                {
                    Path.Combine(directory, "music.opus"),
                    Path.Combine(directory, "song.opus"),
                    Path.Combine(directory, "..", "music.opus"),
                    Path.Combine(directory, "..", "song.opus")
                });
                foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!File.Exists(candidate))
                        continue;
                    return (File.ReadAllBytes(candidate), Path.GetExtension(candidate));
                }
            }
        }

        return (null, ".opus");
    }

    private void ArmEditorLanTestSegmentPlacement(bool isStart)
    {
        if (!_chartEditorMode || _chart is null || _tempo is null)
        {
            _statusMessage = "Open a chart before placing a Local Test segment marker.";
            return;
        }
        if (_editorPanelsViewEnabled || _editorPreviewMode)
        {
            _statusMessage = "Switch to the main chart view before placing a test segment marker.";
            return;
        }

        var alreadyPending = isStart
            ? _editorLanTestSegmentStartPlacementPending
            : _editorLanTestSegmentEndPlacementPending;
        _editorLanTestSegmentStartPlacementPending = !alreadyPending && isStart;
        _editorLanTestSegmentEndPlacementPending = !alreadyPending && !isStart;
        _statusMessage = alreadyPending
            ? "Test segment marker placement cancelled."
            : isStart
                ? "Tap a visible lane to set the Local Test start position. Escape cancels."
                : "Tap a visible lane to set the Local Test end position. Escape cancels.";
    }

    private void SetEditorLanTestSegmentPosition(bool isStart, int tick)
    {
        if (_chart is null || _tempo is null)
            return;
        var offset = _tempo.TickToSeconds(tick) - _tempo.TickToSeconds(_chart.AudioOriginTick);
        var defaultStart = _tempo.TickToSeconds(0) - _tempo.TickToSeconds(_chart.AudioOriginTick);
        var defaultEndTick = GetEditorLanTestChartEndTick();
        if (tick < 0 || tick > defaultEndTick)
        {
            _statusMessage = $"Choose a position between tick 0 and the chart ending at tick {defaultEndTick:N0}.";
            return;
        }
        var defaultEnd = _tempo.TickToSeconds(defaultEndTick) - _tempo.TickToSeconds(_chart.AudioOriginTick);
        var start = isStart ? offset : _editorLanTestSegmentStartAudioOffsetSeconds ?? defaultStart;
        var end = isStart ? _editorLanTestSegmentEndAudioOffsetSeconds ?? defaultEnd : offset;
        if (end <= start)
        {
            _statusMessage = isStart
                ? "The start must be before the current end marker. Choose an earlier tick or clear the end."
                : "The end must be after the current start marker. Choose a later tick.";
            return;
        }

        if (isStart)
        {
            _editorLanTestSegmentStartAudioOffsetSeconds = offset;
            _editorLanTestSegmentStartPlacementPending = false;
            _statusMessage = $"Local Test start set to tick {tick:N0}.";
        }
        else
        {
            _editorLanTestSegmentEndAudioOffsetSeconds = offset;
            _editorLanTestSegmentEndPlacementPending = false;
            _statusMessage = $"Local Test end set to tick {tick:N0}.";
        }
        MarkEditorLanTestSegmentChanged();
    }

    private void ClearEditorLanTestSegment()
    {
        _editorLanTestSegmentStartAudioOffsetSeconds = null;
        _editorLanTestSegmentEndAudioOffsetSeconds = null;
        _editorLanTestSegmentStartPlacementPending = false;
        _editorLanTestSegmentEndPlacementPending = false;
        MarkEditorLanTestSegmentChanged();
        _statusMessage = "Local Test segment cleared. The full chart will be tested.";
    }

    private void ClearEditorLanTestSegmentState()
    {
        _editorLanTestSegmentStartAudioOffsetSeconds = null;
        _editorLanTestSegmentEndAudioOffsetSeconds = null;
        _editorLanTestSegmentStartPlacementPending = false;
        _editorLanTestSegmentEndPlacementPending = false;
    }

    private void MarkEditorLanTestSegmentChanged()
    {
        lock (_editorLanTestSync)
        {
            _editorLanTestChangeRevision++;
            if (_editorLanTestRunning || _editorLanTestBusy)
                _editorLanTestDataStale = true;
        }
    }

    private int GetEditorLanTestChartEndTick()
    {
        if (_chart is null || _tempo is null)
            return 0;

        // When the chart has a music duration, use the same absolute chart-clock
        // end that drives the timeline scrubber and HUD. Charts without a saved
        // music duration fall back to their explicit PlayTick/event extent.
        if (_chart.PlayTime > 0)
        {
            var chartEndTick = _tempo.SecondsToTick(ChartDuration());
            if (double.IsFinite(chartEndTick))
                return (int)Math.Clamp(Math.Round(chartEndTick, MidpointRounding.ToEven), 0, int.MaxValue);
        }

        return Math.Max(0, _chart.PlayTick > 0
            ? _chart.PlayTick
            : _chart.Events.Select(ev => ev.EndTick).DefaultIfEmpty(0).Max());
    }

    private int GetEditorLanTestSegmentDisplayTick(bool isStart)
    {
        if (_chart is null || _tempo is null)
            return 0;
        var offset = isStart
            ? _editorLanTestSegmentStartAudioOffsetSeconds
            : _editorLanTestSegmentEndAudioOffsetSeconds;
        if (!offset.HasValue)
            return isStart ? 0 : GetEditorLanTestChartEndTick();

        var absoluteSeconds = _tempo.TickToSeconds(_chart.AudioOriginTick) + offset.Value;
        var tick = _tempo.SecondsToTick(absoluteSeconds);
        if (!double.IsFinite(tick))
            return 0;
        return (int)Math.Clamp(Math.Round(tick, MidpointRounding.ToEven), 0, int.MaxValue);
    }

    private string GetEditorLanTestSegmentPositionLabel(bool isStart)
    {
        if (_chart is null || _tempo is null)
            return FormatEditorLanTestSegmentValue(0, 0);

        var tick = GetEditorLanTestSegmentDisplayTick(isStart);
        // Match the editor timeline and HUD: display chart-clock time from tick
        // zero. AudioOriginTick is only used when building the temporary music
        // slice; it must not make the editor-facing START label negative.
        var chartSeconds = _tempo.TickToSeconds(Math.Max(0, tick));
        return FormatEditorLanTestSegmentValue(tick, chartSeconds);
    }

    private static string FormatEditorLanTestSegmentValue(int ticks, double seconds)
    {
        var tickLabel = Math.Max(0, ticks).ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        return $"{tickLabel} ticks · {FormatEditorLanTestSegmentSeconds(seconds)}";
    }

    private static string FormatEditorLanTestSegmentSeconds(double seconds)
    {
        if (!double.IsFinite(seconds))
            return "0.000s";
        return Math.Max(0.0, seconds).ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + "s";
    }

    private static byte[] CreateEditorLanTestAttenuatedPreviewBytes(byte[] sourcePreviewBytes)
    {
        if (sourcePreviewBytes.Length == 0)
            throw new InvalidDataException("The Local Test preview is empty.");

        // A 6x amplitude reduction is approximately -15.56 dB. Work from a
        // temporary copy so the original preview.opus in the chart/source is
        // never rewritten or replaced.
        const string gain = "1/6";
        var ffmpeg = FindTstsFfmpegExecutable();
        if (ffmpeg is null)
            throw ExternalDependencyPrompts.CreateFfmpegNotFoundException("reduce the Local Test preview volume");

        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "TSC-local-test-preview-volume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryDirectory);
        var inputPath = Path.Combine(temporaryDirectory, "source-preview.opus");
        var outputPath = Path.Combine(temporaryDirectory, "lan-test-preview.opus");
        try
        {
            File.WriteAllBytes(inputPath, sourcePreviewBytes);
            RunEditorPreviewFfmpeg(ffmpeg, new[]
            {
                "-hide_banner", "-loglevel", "error", "-y", "-i", inputPath,
                "-map", "0:a:0", "-vn",
                "-af", $"volume={gain}:precision=double",
                "-ac", "2", "-ar", "48000",
                "-c:a", "libopus", "-b:a", "160k", "-application", "audio", "-vbr", "on", "-f", "opus",
                outputPath
            });

            if (!File.Exists(outputPath))
                throw new InvalidDataException("FFmpeg did not create the attenuated Local Test preview.");

            var outputInfo = new FileInfo(outputPath);
            if (outputInfo.Length is <= 0 or > LanEditorTestMetadataPacket.MaxPreviewBytes)
                throw new InvalidDataException("The attenuated Local Test preview is empty or exceeds the 8 MiB metadata limit.");

            return File.ReadAllBytes(outputPath);
        }
        finally
        {
            try { Directory.Delete(temporaryDirectory, recursive: true); } catch { }
        }
    }

    private byte[]? CaptureEditorLanTestMetadataPacket(
        string? scPasscode, out byte[]? packageCoverBytes, out byte[]? packagePreviewBytes)
    {
        packageCoverBytes = null;
        packagePreviewBytes = null;
        if (_chart is null)
            return null;

        var title = _chart.Name;
        var artist = _chart.Artist;
        var bpm = _chart.MetadataBpm;

        var coverCandidates = new List<byte[]>();
        if (_editorSharedAlbumBytes is { Length: > 0 })
            coverCandidates.Add(_editorSharedAlbumBytes);
        if (_editorSharedAlbumBigBytes is { Length: > 0 })
            coverCandidates.Add(_editorSharedAlbumBigBytes);

        // Prefer the shared in-memory artwork. For charts opened from disk or a
        // TSTS working directory, try the original asset first (especially WebP),
        // then Song Select's usable/cached artwork path. This avoids needlessly
        // converting a compact WebP into a larger PNG for the metadata packet.
        try
        {
            var roots = new List<string>();
            void AddRoot(string? directory)
            {
                if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
                {
                    var full = Path.GetFullPath(directory);
                    if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                        roots.Add(full);
                }
            }

            AddRoot(_tstsWorkingDirectory);
            if (!string.IsNullOrWhiteSpace(_loadedSourcePath))
            {
                var sourcePath = Path.GetFullPath(_loadedSourcePath);
                AddRoot(Directory.Exists(sourcePath) ? sourcePath : Path.GetDirectoryName(sourcePath));
                AddRoot(GetSongAssetDirectoryForChartPath(sourcePath));
            }

            void AddCoverFile(string path)
            {
                if (!File.Exists(path))
                    return;
                var info = new FileInfo(path);
                if (info.Length is > 0 and <= LanEditorTestMetadataPacket.MaxImageBytes)
                    coverCandidates.Add(File.ReadAllBytes(path));
            }

            foreach (var reference in new[] { _chart.AlbumPath, _chart.AlbumBigPath })
            {
                if (string.IsNullOrWhiteSpace(reference))
                    continue;
                if (Path.IsPathRooted(reference))
                    AddCoverFile(reference);
                else
                    foreach (var root in roots)
                        AddCoverFile(Path.Combine(root, reference));
            }

            foreach (var root in roots)
            {
                foreach (var name in new[] { "cover.webp", "cover.png", "cover.jpg", "cover.jpeg", "album.png", "album.jpg", "album.jpeg", "album.webp", "album_big.png", "album_big.jpg", "album_big.jpeg", "album_big.webp" })
                    AddCoverFile(Path.Combine(root, name));
            }

        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // A missing/unreadable cover only disables live metadata; chart and
            // music Local Test remain available.
        }

        // Package mode needs the artwork independently of whether the live metadata
        // packet can be encoded (for example, when title/artist fields are missing).
        // TSTS packaging later converts these original bytes to cover.webp.
        packageCoverBytes = coverCandidates.FirstOrDefault()?.ToArray();

        // Live metadata v2 carries the exact preview audio and SC passcode used by
        // the external TST LAN test helper. The preview remains plain Ogg Opus; it
        // is never passed through the full-song game-resource wrapper.
        byte[]? previewBytes = null;
        try
        {
            var sourcePreviewBytes = GetExistingEditorPreviewBytes();
            if (sourcePreviewBytes is { Length: > 0 })
            {
                packagePreviewBytes = sourcePreviewBytes.ToArray();
                // Attenuate only the copy embedded in Local Test metadata. The
                // editor's source preview and all in-memory preview assets remain
                // byte-for-byte untouched.
                previewBytes = CreateEditorLanTestAttenuatedPreviewBytes(sourcePreviewBytes);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                   ArgumentException or NotSupportedException or InvalidOperationException or
                                   System.ComponentModel.Win32Exception)
        {
            // Preview metadata is optional for Local Test. Fall back to the legacy
            // v1 packet so charts/music still work and older clients retain metadata.
        }

        // Keep the validation beside the metadata-packet encoding so nullable-flow
        // analysis can prove that title and artist are non-null at every Encode call.
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(artist) ||
            !double.IsFinite(bpm) || bpm <= 0 || bpm > 1_000_000)
            return null;

        foreach (var cover in coverCandidates)
        {
            if (previewBytes is { Length: > 0 })
            {
                try
                {
                    return LanEditorTestMetadataPacket.EncodeV2(
                        9999992, title, artist, bpm, cover, scPasscode, previewBytes);
                }
                catch (InvalidDataException)
                {
                    // A missing/oversized/non-Opus preview or invalid SC passcode
                    // disables only v2 metadata. Keep legacy title/artist/BPM/cover.
                }
            }

            try
            {
                return LanEditorTestMetadataPacket.Encode(9999992, title, artist, bpm, cover);
            }
            catch (InvalidDataException)
            {
                // Try the next available cover candidate. An invalid or oversized
                // image must not prevent Local Test from serving charts and music.
            }
        }

        // Only run Song Select's conversion/cache fallback when the original bytes
        // were missing or unsuitable. Most bundles take the fast path above.
        try
        {
            var artworkPath = ResolveResultArtworkPath(preferBig: false);
            if (!string.IsNullOrWhiteSpace(artworkPath) && File.Exists(artworkPath))
            {
                var info = new FileInfo(artworkPath);
                if (info.Length is > 0 and <= LanEditorTestMetadataPacket.MaxImageBytes)
                {
                    var artwork = File.ReadAllBytes(artworkPath);
                    packageCoverBytes ??= artwork.ToArray();
                    if (previewBytes is { Length: > 0 })
                    {
                        try
                        {
                            return LanEditorTestMetadataPacket.EncodeV2(
                                9999992, title, artist, bpm, artwork, scPasscode, previewBytes);
                        }
                        catch (InvalidDataException)
                        {
                            // Preserve the legacy metadata path if v2-only fields are unsuitable.
                        }
                    }
                    return LanEditorTestMetadataPacket.Encode(9999992, title, artist, bpm, artwork);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or InvalidDataException)
        {
            // A missing/unreadable/unsupported cover only disables live metadata.
        }

        return null;
    }

    private void ToggleEditorLanTestLegacyMode()
    {
        lock (_editorLanTestSync)
        {
            if (_editorLanTestBusy || _editorLanTestRunning)
            {
                _statusMessage = "Stop Local Test before changing the transfer mode.";
                return;
            }
            _editorLanTestLegacyMode = !_editorLanTestLegacyMode;
            _editorLanTestDetails = _editorLanTestLegacyMode
                ? "LEGACY enabled: test plays download chart.ares and music.opus separately."
                : "Package mode enabled: test plays download one complete .tsts archive.";
            _statusMessage = _editorLanTestDetails;
        }
    }

    private void StartEditorLanTest()
    {
        lock (_editorLanTestSync)
        {
            if (_editorLanTestBusy)
            {
                _statusMessage = "Local Test is already preparing or refreshing.";
                return;
            }
            if (_editorLanTestRunning)
            {
                _statusMessage = "Local Test is already running. Use Refresh Test Data or Stop in INFO → TEST.";
                return;
            }
        }

        EditorLanTestSnapshot snapshot;
        try
        {
            snapshot = CaptureEditorLanTestSnapshot();
        }
        catch (Exception ex)
        {
            SetEditorLanTestFailure(ex.Message);
            return;
        }

        var workspace = Path.Combine(UserDataPaths.RootDirectory, "State", "LanTest", Guid.NewGuid().ToString("N"));
        int generation;
        bool legacyMode;
        lock (_editorLanTestSync)
        {
            if (_editorLanTestBusy || _editorLanTestRunning)
                return;
            legacyMode = _editorLanTestLegacyMode;
            generation = Interlocked.Increment(ref _editorLanTestGeneration);
            _editorLanTestWorkspace = workspace;
            _editorLanTestBusy = true;
            _editorLanTestRunning = false;
            _editorLanTestStatus = "Preparing";
            _editorLanTestDetails = legacyMode
                ? "Preparing separate chart.ares and resource-OPUS music downloads…"
                : "Building a complete .tsts package with music, enabled charts and metadata…";
            _editorLanTestAddress = _skin.GameConfig.UseAdb ? "localhost:8765 (ADB reverse)" : BuildEditorLanTestAddressList();
            _editorLanTestChartSummary = snapshot.ChartSummary;
            _editorLanTestDataStale = false;
        }

        _ = Task.Run(() => StartEditorLanTestWorker(snapshot, workspace, generation, legacyMode));
    }

    private void FocusEditorLanTestAdbTextField(string field, string buttonId, Rectangle fallbackBounds = default)
    {
        if (!IsEditorLanTestAdbTextField(field) || !_editorLanTestAdbWizardOpen)
            return;
        if (!_chartEditorInterfaceRuntime.TryGetUiButtonBounds(buttonId, out var bounds) || bounds.IsEmpty)
            bounds = fallbackBounds;
        if (bounds.IsEmpty) return;
        var alreadyEditingField = string.Equals(_editorMetaEditingField, field, StringComparison.OrdinalIgnoreCase);
        if (!alreadyEditingField && _editorMetaEditingField is not null)
            CommitEditorMetaFieldOnBlur();
        if (!alreadyEditingField)
        {
            _editorMetaEditingField = field;
            _editorMetaInputText = GetEditorMetaFieldValue(field, string.Empty);
            _editorMetaInputCaretIndex = _editorMetaInputText.Length;
            _editorMetaSelectionAnchor = _editorMetaInputCaretIndex;
            _editorMetaInputReplaceOnNextKey = false;
        }
        _editorTextActiveFieldId = "meta:" + field;
        _editorTextActiveBounds = bounds;
        var pointer = new Microsoft.Xna.Framework.Point(
            (int)MathF.Round(_chartEditorInterfaceRuntime.UiPointerX),
            (int)MathF.Round(_chartEditorInterfaceRuntime.UiPointerY));
        PlaceEditorMetaCaretFromClick(bounds, pointer, _projection.ScalePixels(1f));
        _editorMetaSelectionAnchor = _editorMetaInputCaretIndex;
        BeginEditorTextFieldMouseSelection("meta:" + field, bounds,
            _editorMetaInputCaretIndex, ref _editorMetaSelectionAnchor);
    }

    private void ToggleEditorLanTestAdb()
    {
        bool enabled;
        bool running;
        lock (_editorLanTestSync)
        {
            if (_editorLanTestBusy)
            {
                _statusMessage = "Wait for Local Test to finish before changing ADB mode.";
                return;
            }
            enabled = !_skin.GameConfig.UseAdb;
            _skin.GameConfig.UseAdb = enabled;
            try
            {
                SkinConfigStore.SaveGameConfig(UserDataPaths.GameConfigPath, _skin.GameConfig);
            }
            catch (Exception ex)
            {
                _skin.GameConfig.UseAdb = !enabled;
                _statusMessage = $"Could not save USE ADB setting: {ex.Message}";
                return;
            }
            running = _editorLanTestRunning;
        }

        if (running)
        {
            RestartEditorLanTestTransport();
            return;
        }
        if (enabled)
        {
            _editorLanTestAdbStatus = "Enabled — server stopped";
            _editorLanTestAdbDetails = "Start Local Test to connect an Android device through ADB.";
        }
        else
        {
            _editorLanTestAdbWizardOpen = false;
            StopEditorLanTestAdbBridge();
            _editorLanTestAdbStatus = "Disabled";
            _editorLanTestAdbDetails = "ADB is disabled. Local Test will be available over LAN.";
            _editorLanTestAdbAvailable = false;
            _editorLanTestAdbDevices = [];
        }
    }

    private void RestartEditorLanTestTransport()
    {
        LanEditorTestService? previousService;
        string workspace;
        int generation;
        bool adbOnly;
        bool legacyMode;
        lock (_editorLanTestSync)
        {
            if (!_editorLanTestRunning || string.IsNullOrWhiteSpace(_editorLanTestWorkspace))
                return;
            if (_editorLanTestBusy)
            {
                _editorLanTestTransportChangePending = true;
                return;
            }

            adbOnly = _skin.GameConfig.UseAdb;
            legacyMode = _editorLanTestLegacyMode;
            _editorLanTestTransportChangePending = false;
            workspace = _editorLanTestWorkspace;
            generation = _editorLanTestGeneration;
            previousService = _editorLanTestService;
            _editorLanTestService = null;
            _editorLanTestBusy = true;
            _editorLanTestRunning = false;
            _editorLanTestStatus = "Switching transport";
            _editorLanTestAddress = string.Empty;
            _editorLanTestDetails = adbOnly
                ? "Switching Local Test to ADB-only mode…"
                : "Switching Local Test to LAN mode…";
        }

        _ = Task.Run(async () =>
        {
            LanEditorTestService? nextService = null;
            try
            {
                await StopEditorLanTestAdbBridgeAsync().ConfigureAwait(false);
                try { previousService?.Dispose(); } catch (Exception ex)
                {
                    TSC.Program.LogRuntime($"LOCAL_TEST_TRANSPORT_STOP_FAILED error={ex.Message}");
                }
                EnsureEditorLanTestGeneration(generation);

                var audioDirectory = Path.Combine(workspace, "audio");
                var chartDirectory = Path.Combine(workspace, "charts");
                var packagePath = legacyMode ? null : Path.Combine(workspace, "LocalTest.tsts");
                nextService = new LanEditorTestService(audioDirectory, chartDirectory, EditorLanTestPort,
                    adbOnly, line => HandleEditorLanTestServerOutput(line, generation), packagePath);

                lock (_editorLanTestSync)
                {
                    EnsureEditorLanTestGeneration(generation);
                    if (!_editorLanTestBusy || !string.Equals(_editorLanTestWorkspace, workspace, StringComparison.Ordinal))
                        throw new OperationCanceledException("Local Test transport switch was canceled.");

                    _editorLanTestService = nextService;
                    nextService.Start();
                    _editorLanTestRunning = true;
                    _editorLanTestBusy = false;
                    if (adbOnly)
                    {
                        _editorLanTestAdbStatus = "Starting";
                        _editorLanTestAdbDetails = "Looking for Android devices…";
                        _editorLanTestAdbAvailable = false;
                        _editorLanTestAdbDevices = [];
                    }
                    else
                    {
                        _editorLanTestAdbStatus = "Disabled";
                        _editorLanTestAdbDetails = "ADB is disabled. Local Test is available over LAN.";
                        _editorLanTestAdbAvailable = false;
                        _editorLanTestAdbDevices = [];
                    }
                    _editorLanTestStatus = "Running";
                    _editorLanTestAddress = adbOnly ? "localhost:8765 (ADB reverse)" : BuildEditorLanTestAddressList();
                    _editorLanTestDetails = legacyMode
                        ? adbOnly
                            ? "LEGACY mode: separate chart/music downloads over ADB reverse on localhost TCP 8765."
                            : "LEGACY mode: separate chart/music downloads over LAN TCP/UDP 8765."
                        : adbOnly
                            ? "Package mode: complete .tsts downloads over ADB reverse on localhost TCP 8765."
                            : "Package mode: complete .tsts downloads over LAN TCP/UDP 8765.";
                }

                if (adbOnly)
                    StartEditorLanTestAdbBridge();
            }
            catch (OperationCanceledException)
            {
                try { nextService?.Dispose(); } catch { }
            }
            catch (Exception ex)
            {
                try { nextService?.Dispose(); } catch { }
                SetEditorLanTestFailure(ex.Message, generation: generation);
            }
        });
    }

    private void OpenEditorLanTestAdbWizard()
    {
        if (!_editorLanTestRunning)
        {
            _statusMessage = "Start Local Test before connecting a device.";
            return;
        }
        if (!_skin.GameConfig.UseAdb)
        {
            _statusMessage = "Turn on USE ADB before connecting a device.";
            return;
        }
        _editorLanTestAdbWizardOpen = true;
        _editorLanTestAdbWizardMode = "USB";
        CancelEditorMetaField();
    }

    private void CloseEditorLanTestAdbWizard()
    {
        CommitEditorMetaFieldOnBlur();
        _editorLanTestAdbWizardOpen = false;
        _editorLanTestAdbPairCode = string.Empty;
    }

    private void StartEditorLanTestAdbBridge()
    {
        AdbReverseBridge bridge;
        lock (_editorLanTestSync)
        {
            if (!_editorLanTestRunning || !_skin.GameConfig.UseAdb || _editorLanTestAdbBridge is not null)
                return;
            bridge = new AdbReverseBridge(EditorLanTestPort, UpdateEditorLanTestAdbSnapshot, _editorLanTestAdbWirelessSerials);
            _editorLanTestAdbBridge = bridge;
            _editorLanTestAdbStatus = "Starting";
            _editorLanTestAdbDetails = "Looking for Android devices…";
            _editorLanTestAdbAvailable = false;
        }
        try { bridge.Start(); }
        catch (Exception ex)
        {
            SetEditorLanTestAdbActionStatus("ADB ERROR", ex.Message + " Connect an Android device through ADB to continue.");
            TSC.Program.LogRuntime($"ADB_BRIDGE_START_FAILED error={ex.Message}");
        }
    }

    private void StopEditorLanTestAdbBridge()
    {
        _ = Task.Run(StopEditorLanTestAdbBridgeAsync);
    }

    private async Task StopEditorLanTestAdbBridgeAsync()
    {
        AdbReverseBridge? bridge;
        lock (_editorLanTestSync) bridge = _editorLanTestAdbBridge;
        if (bridge is null) return;

        try { await bridge.StopAsync().ConfigureAwait(false); }
        catch (Exception ex) { TSC.Program.LogRuntime($"ADB_BRIDGE_STOP_FAILED error={ex.Message}"); }
        finally
        {
            lock (_editorLanTestSync)
            {
                if (ReferenceEquals(_editorLanTestAdbBridge, bridge))
                    _editorLanTestAdbBridge = null;
            }
        }
    }

    private void UpdateEditorLanTestAdbSnapshot(AdbBridgeSnapshot snapshot)
    {
        lock (_editorLanTestSync)
        {
            if (_editorLanTestAdbBridge is null || !_skin.GameConfig.UseAdb || !_editorLanTestRunning)
                return;
            _editorLanTestAdbStatus = snapshot.Status;
            _editorLanTestAdbDetails = snapshot.Details;
            _editorLanTestAdbAvailable = snapshot.Available;
            _editorLanTestAdbDevices = snapshot.Devices.ToArray();
        }
    }

    private void SetEditorLanTestAdbActionStatus(string status, string details)
    {
        lock (_editorLanTestSync)
        {
            if (!_skin.GameConfig.UseAdb || !_editorLanTestRunning) return;
            _editorLanTestAdbStatus = status;
            _editorLanTestAdbDetails = details;
        }
    }

    private void PairEditorLanTestWirelessDevice()
    {
        var address = _editorLanTestAdbPairAddress.Trim();
        var code = _editorLanTestAdbPairCode.Trim();
        AdbReverseBridge? bridge;
        lock (_editorLanTestSync) bridge = _editorLanTestAdbBridge;
        if (bridge is null)
        {
            SetEditorLanTestAdbActionStatus("ADB NOT READY", "Turn on USE ADB and start Local Test before pairing.");
            return;
        }
        SetEditorLanTestAdbActionStatus("PAIRING…", "Pairing with the Android device. Check your phone for the pairing prompt.");
        _ = Task.Run(async () =>
        {
            try
            {
                await bridge.PairWirelessAsync(address, code).ConfigureAwait(false);
                _editorLanTestAdbPairCode = string.Empty;
            }
            catch (Exception ex)
            {
                SetEditorLanTestAdbActionStatus("PAIRING FAILED", ex.Message);
            }
        });
    }

    private void DisconnectEditorLanTestWirelessDevice(string serial)
    {
        AdbReverseBridge? bridge;
        lock (_editorLanTestSync) bridge = _editorLanTestAdbBridge;
        if (bridge is null) return;
        _ = Task.Run(async () =>
        {
            try { await bridge.DisconnectWirelessAsync(serial).ConfigureAwait(false); }
            catch (Exception ex) { SetEditorLanTestAdbActionStatus("DISCONNECT FAILED", ex.Message); }
        });
    }

    private static bool IsEditorLanTestAdbTextField(string? field)
        => field is "adb_pair_address" or "adb_pair_code";

    private void RefreshEditorLanTest()
    {
        lock (_editorLanTestSync)
        {
            if (!_editorLanTestRunning || _editorLanTestBusy || string.IsNullOrWhiteSpace(_editorLanTestWorkspace))
            {
                _statusMessage = "Start Local Test before refreshing its data.";
                return;
            }
        }

        EditorLanTestSnapshot snapshot;
        try
        {
            snapshot = CaptureEditorLanTestSnapshot();
        }
        catch (Exception ex)
        {
            SetEditorLanTestFailure(ex.Message, preserveRunningService: true);
            return;
        }

        string workspace;
        int generation;
        bool legacyMode;
        lock (_editorLanTestSync)
        {
            if (!_editorLanTestRunning || _editorLanTestBusy || string.IsNullOrWhiteSpace(_editorLanTestWorkspace))
                return;
            workspace = _editorLanTestWorkspace;
            generation = _editorLanTestGeneration;
            legacyMode = _editorLanTestLegacyMode;
            _editorLanTestBusy = true;
            _editorLanTestStatus = "Refreshing";
            _editorLanTestDetails = legacyMode
                ? "Updating the separate chart.ares and resource-OPUS music files. New test plays will use the refreshed data."
                : "Rebuilding the complete .tsts package. New test plays will use the refreshed package.";
        }

        _ = Task.Run(() => RefreshEditorLanTestWorker(snapshot, workspace, generation, legacyMode));
    }

    private void StopEditorLanTest()
    {
        Interlocked.Increment(ref _editorLanTestGeneration);
        LanEditorTestService? service;
        string? workspace;
        lock (_editorLanTestSync)
        {
            service = _editorLanTestService;
            _editorLanTestService = null;
            workspace = _editorLanTestWorkspace;
            _editorLanTestWorkspace = null;
            _editorLanTestBusy = false;
            _editorLanTestRunning = false;
            _editorLanTestTransportChangePending = false;
            _editorLanTestStatus = "Stopped";
            _editorLanTestDetails = "The local server is stopped.";
            _editorLanTestAddress = string.Empty;
            _editorLanTestDataStale = false;
        }

        try { service?.Dispose(); } catch (Exception ex) { TSC.Program.LogRuntime($"LAN_TEST_STOP_FAILED error={ex.Message}"); }
        StopEditorLanTestAdbBridge();
        _editorLanTestAdbWizardOpen = false;
        lock (_editorLanTestSync)
        {
            _editorLanTestAdbStatus = _skin.GameConfig.UseAdb ? "Waiting for Local Test" : "Disabled";
            _editorLanTestAdbDetails = _skin.GameConfig.UseAdb
                ? "Start Local Test to reconnect an Android device."
                : "ADB is disabled. Local Test will be available over LAN.";
            _editorLanTestAdbAvailable = false;
            _editorLanTestAdbDevices = [];
        }
        DeleteEditorLanTestWorkspace(workspace);
    }

    private void StartEditorLanTestWorker(EditorLanTestSnapshot snapshot, string workspace, int generation, bool legacyMode)
    {
        LanEditorTestService? service = null;
        try
        {
            EnsureEditorLanTestGeneration(generation);
            WriteEditorLanTestFiles(snapshot, workspace, generation, legacyMode);
            EnsureEditorLanTestGeneration(generation);

            var audioDirectory = Path.Combine(workspace, "audio");
            var chartDirectory = Path.Combine(workspace, "charts");
            bool adbOnly;
            lock (_editorLanTestSync)
            {
                EnsureEditorLanTestGeneration(generation);
                adbOnly = _skin.GameConfig.UseAdb;
                var packagePath = legacyMode ? null : Path.Combine(workspace, "LocalTest.tsts");
                service = new LanEditorTestService(audioDirectory, chartDirectory, EditorLanTestPort,
                    adbOnly, line => HandleEditorLanTestServerOutput(line, generation), packagePath);
                _editorLanTestService = service;
                service.Start();
                _editorLanTestRunning = true;
                _editorLanTestBusy = false;
                _editorLanTestStatus = "Running";
                _editorLanTestAddress = adbOnly ? "localhost:8765 (ADB reverse)" : BuildEditorLanTestAddressList();
                _editorLanTestDetails = _editorLanTestDataStale
                    ? "The chart changed while Local Test was starting. Refresh Test Data before playing."
                    : legacyMode
                        ? adbOnly
                            ? "LEGACY mode: separate chart/music downloads over ADB reverse on localhost TCP 8765."
                            : "LEGACY mode: separate chart/music downloads over LAN TCP/UDP 8765."
                        : adbOnly
                            ? "Package mode: complete .tsts downloads over ADB reverse on localhost TCP 8765."
                            : "Package mode: complete .tsts downloads over LAN TCP/UDP 8765.";
            }
            TSC.Program.LogRuntime($"LAN_TEST_STARTED port={EditorLanTestPort} workspace={workspace}");
            if (adbOnly)
                StartEditorLanTestAdbBridge();
        }
        catch (OperationCanceledException)
        {
            try { service?.Dispose(); } catch { }
            DeleteEditorLanTestWorkspace(workspace);
        }
        catch (Exception ex)
        {
            SetEditorLanTestFailure(ex.Message, workspace, generation);
        }
    }

    private void RefreshEditorLanTestWorker(EditorLanTestSnapshot snapshot, string workspace, int generation, bool legacyMode)
    {
        try
        {
            EnsureEditorLanTestGeneration(generation);
            WriteEditorLanTestFiles(snapshot, workspace, generation, legacyMode);
            EnsureEditorLanTestGeneration(generation);

            LanEditorTestService service;
            lock (_editorLanTestSync)
            {
                if (generation != _editorLanTestGeneration || !_editorLanTestRunning || _editorLanTestService is null)
                    throw new OperationCanceledException();
                service = _editorLanTestService;
            }
            service.RefreshDataNow();

            EnsureEditorLanTestGeneration(generation);
            lock (_editorLanTestSync)
            {
                if (generation != _editorLanTestGeneration || !_editorLanTestRunning)
                    throw new OperationCanceledException();
                _editorLanTestBusy = false;
                _editorLanTestStatus = "Running";
                _editorLanTestChartSummary = snapshot.ChartSummary;
                _editorLanTestDataStale = _editorLanTestChangeRevision != snapshot.Revision;
                _editorLanTestDetails = _editorLanTestDataStale
                    ? "Refresh finished, but the chart changed again during export. Refresh once more before testing."
                    : "Test data refreshed. The next test play will use the updated chart and music.";
            }
            TSC.Program.LogRuntime($"LAN_TEST_REFRESHED workspace={workspace} charts={snapshot.ChartSummary}");
            RestartEditorLanTestTransportIfPending();
        }
        catch (OperationCanceledException)
        {
            // Stop or song replacement invalidated this background operation.
        }
        catch (Exception ex)
        {
            SetEditorLanTestFailure(ex.Message, preserveRunningService: true, generation: generation);
            RestartEditorLanTestTransportIfPending();
        }
    }

    private void RestartEditorLanTestTransportIfPending()
    {
        bool pending;
        lock (_editorLanTestSync)
        {
            pending = _editorLanTestTransportChangePending && _editorLanTestRunning && !_editorLanTestBusy;
            if (pending)
                _editorLanTestTransportChangePending = false;
        }
        if (pending)
            RestartEditorLanTestTransport();
    }

    private void WriteEditorLanTestFiles(EditorLanTestSnapshot snapshot, string workspace, int generation, bool legacyMode)
    {
        Directory.CreateDirectory(workspace);
        var updateMarker = Path.Combine(workspace, ".lan-test-writing");
        File.WriteAllText(updateMarker, DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            if (!legacyMode)
            {
                EnsureEditorLanTestGeneration(generation);
                WriteEditorLanTestPackage(snapshot, Path.Combine(workspace, "LocalTest.tsts"));
                var packageMetadataPath = Path.Combine(workspace, "metadata.bin");
                if (snapshot.MetadataPacket is { Length: > 0 } packageMetadata)
                    AtomicWriteEditorLanTestFile(packageMetadataPath, packageMetadata);
                else if (File.Exists(packageMetadataPath))
                    File.Delete(packageMetadataPath);
                EnsureEditorLanTestGeneration(generation);
                return;
            }

            var audioDirectory = Path.Combine(workspace, "audio");
            var chartDirectory = Path.Combine(workspace, "charts");
            Directory.CreateDirectory(audioDirectory);
            Directory.CreateDirectory(chartDirectory);
            EnsureEditorLanTestGeneration(generation);

            var outputMusic = Path.Combine(audioDirectory, "song.opus");
            if (snapshot.MusicBytes.AsSpan().StartsWith("OggS"u8))
            {
                byte[] resource;
                try
                {
                    resource = LanGameResourceOpus.Encode(snapshot.MusicBytes);
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidOperationException("Could not convert music to resource-OPUS: " + ex.Message, ex);
                }
                AtomicWriteEditorLanTestFile(outputMusic, resource);
            }
            else
            {
                // Already-wrapped resource-OPUS is copied unchanged, but validate it before publishing it.
                try
                {
                    LanGameResourceOpus.ValidateGameResource(snapshot.MusicBytes);
                }
                catch (InvalidDataException ex)
                {
                    throw new InvalidOperationException("The loaded music is neither standard Ogg Opus nor a valid GameResource Opus file: " + ex.Message, ex);
                }
                AtomicWriteEditorLanTestFile(outputMusic, snapshot.MusicBytes);
            }

            EnsureEditorLanTestGeneration(generation);
            var expectedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var chart in snapshot.Charts)
            {
                var path = Path.Combine(chartDirectory, chart.Key + ".ares");
                expectedFiles.Add(Path.GetFileName(path));
                AtomicWriteEditorLanTestFile(path, chart.Value);
            }

            // This workspace is owned by the current LAN-test session, so stale ARES
            // exports can safely be removed after the new charts have been written.
            foreach (var stale in Directory.EnumerateFiles(chartDirectory, "*.ares", SearchOption.TopDirectoryOnly))
            {
                if (!expectedFiles.Contains(Path.GetFileName(stale)))
                    File.Delete(stale);
            }

            var metadataPath = Path.Combine(workspace, "metadata.bin");
            if (snapshot.MetadataPacket is { Length: > 0 } metadataPacket)
                AtomicWriteEditorLanTestFile(metadataPath, metadataPacket);
            else if (File.Exists(metadataPath))
                File.Delete(metadataPath);

            EnsureEditorLanTestGeneration(generation);
        }
        finally
        {
            try { if (File.Exists(updateMarker)) File.Delete(updateMarker); } catch { }
        }
    }

    private static void WriteEditorLanTestPackage(EditorLanTestSnapshot snapshot, string destination)
    {
        byte[] music;
        try
        {
            music = snapshot.MusicBytes.AsSpan().StartsWith("OggS"u8)
                ? snapshot.MusicBytes
                : LanGameResourceOpus.DecodeGameResource(snapshot.MusicBytes);
            LanGameResourceOpus.ValidateOggOpusData(music);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException("Could not prepare plain Ogg Opus for the complete .tsts package: " + ex.Message, ex);
        }

        byte[]? coverWebp = null;
        var coverTemporary = destination + "." + Guid.NewGuid().ToString("N") + ".cover.webp";
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (snapshot.CoverBytes is { Length: > 0 } cover)
            {
                // TSC's TSTS loader uses the canonical cover.webp asset name.
                // Reuse the same lossless conversion path as normal TSTS exports.
                WriteImportedTstsCover(cover, coverTemporary);
                coverWebp = File.ReadAllBytes(coverTemporary);
            }

            long unpackedBytes = snapshot.SongJsonBytes.LongLength + music.LongLength +
                snapshot.Charts.Values.Sum(chart => chart.LongLength) +
                (coverWebp?.LongLength ?? 0) + (snapshot.PreviewBytes?.LongLength ?? 0) +
                (snapshot.VideoBytes?.LongLength ?? 0);
            if (unpackedBytes > 128L * 1024 * 1024)
                throw new InvalidOperationException("The .tsts package contents exceed ReSONANCE's 128 MiB unpacked limit. Shorten the background video or remove it from the test package; LEGACY mode does not transfer background video.");

            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: false))
            {
                AddTstsEntry(archive, "song.json", snapshot.SongJsonBytes);
                AddTstsEntry(archive, "song.opus", music);
                foreach (var difficulty in new[] { "easy", "normal", "hard", "expert", "sc" })
                {
                    if (snapshot.Charts.TryGetValue(difficulty, out var chartBytes))
                        AddTstsEntry(archive, $"charts/{difficulty}.ares", chartBytes);
                }
                if (coverWebp is { Length: > 0 })
                    AddTstsEntry(archive, "cover.webp", coverWebp);
                if (snapshot.PreviewBytes is { Length: > 0 } preview)
                    AddTstsEntry(archive, "preview.opus", preview);
                if (snapshot.VideoBytes is { Length: > 0 } video)
                    AddTstsEntry(archive, "video" + (snapshot.VideoExtension == ".mp4" ? ".mp4" : ".webm"), video);
            }

            var info = new FileInfo(temporary);
            if (info.Length is <= 0 or > 32L * 1024 * 1024)
                throw new InvalidOperationException("The complete .tsts package exceeds ReSONANCE's 32 MiB Local Test download limit. Shorten the test segment or reduce/remove the background video; LEGACY mode does not transfer background video.");
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            try { if (File.Exists(coverTemporary)) File.Delete(coverTemporary); } catch { }
        }
    }

    private static void AddTstsEntry(ZipArchive archive, string name, byte[] bytes)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var output = entry.Open();
        output.Write(bytes, 0, bytes.Length);
    }

    private static void AtomicWriteEditorLanTestFile(string destination, byte[] bytes)
    {
        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    private void HandleEditorLanTestServerOutput(string line, int generation)
    {
        TSC.Program.LogRuntime("LAN_TEST_SERVER " + line);
        LanEditorTestService? cleanupService = null;
        string? cleanupWorkspace = null;
        lock (_editorLanTestSync)
        {
            if (generation != _editorLanTestGeneration)
                return;

            if (line.StartsWith("Ready:", StringComparison.OrdinalIgnoreCase))
            {
                if (_editorLanTestRunning)
                    _editorLanTestStatus = "Running";
                _editorLanTestDetails = line;
            }
            else if (line.StartsWith("Not ready:", StringComparison.OrdinalIgnoreCase))
            {
                _editorLanTestDetails = line;
                _editorLanTestStatus = "Export unavailable";
            }
            else if (line.Contains("Editor service listening", StringComparison.OrdinalIgnoreCase))
            {
                _editorLanTestRunning = true;
                _editorLanTestBusy = false;
                _editorLanTestStatus = "Running";
                _editorLanTestAddress = _skin.GameConfig.UseAdb ? "localhost:8765 (ADB reverse)" : BuildEditorLanTestAddressList();
                _editorLanTestDetails = _editorLanTestDataStale
                    ? "The chart changed while Local Test was starting. Refresh Test Data before playing."
                    : _skin.GameConfig.UseAdb
                        ? "ADB-only service listening on localhost TCP 8765. LAN access and discovery are disabled."
                        : "LAN service listening on TCP/UDP 8765. Select an available difficulty in ReSONANCE.";
            }
            else if (line.Contains("Address already in use", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("Only one usage of each socket address", StringComparison.OrdinalIgnoreCase))
            {
                _editorLanTestStatus = "Port 8765 is busy";
                _editorLanTestDetails = line;
            }
            else if (line.Contains("stopped unexpectedly", StringComparison.OrdinalIgnoreCase))
            {
                _editorLanTestRunning = false;
                _editorLanTestBusy = false;
                _editorLanTestTransportChangePending = false;
                _editorLanTestStatus = "Server stopped unexpectedly";
                _editorLanTestDetails = line;
                cleanupService = _editorLanTestService;
                _editorLanTestService = null;
                cleanupWorkspace = _editorLanTestWorkspace;
                _editorLanTestWorkspace = null;
                _editorLanTestAddress = string.Empty;
                _editorLanTestAdbStatus = _skin.GameConfig.UseAdb ? "Waiting for Local Test" : "Disabled";
                _editorLanTestAdbDetails = _skin.GameConfig.UseAdb
                    ? "Start Local Test to reconnect an Android device."
                    : "ADB is disabled. Local Test will be available over LAN.";
                _editorLanTestAdbAvailable = false;
                _editorLanTestAdbDevices = [];
            }
            else if (line.Equals("LAN editor service stopped", StringComparison.OrdinalIgnoreCase) &&
                     _editorLanTestStatus == "Server stopped unexpectedly")
            {
                // Keep the actual listener failure visible while its remaining socket is cleaned up.
            }
            else if (!string.IsNullOrWhiteSpace(line))
            {
                _editorLanTestDetails = line;
            }
        }

        if (cleanupService is not null || cleanupWorkspace is not null)
        {
            StopEditorLanTestAdbBridge();
            _ = Task.Run(() =>
            {
                try { cleanupService?.Dispose(); } catch (Exception ex) { TSC.Program.LogRuntime($"LAN_TEST_STOP_FAILED error={ex.Message}"); }
                DeleteEditorLanTestWorkspace(cleanupWorkspace);
            });
        }
    }

    private void SetEditorLanTestFailure(
        string message, string? workspace = null, int? generation = null, bool preserveRunningService = false)
    {
        LanEditorTestService? service = null;
        string? cleanupWorkspace = workspace;
        lock (_editorLanTestSync)
        {
            if (generation.HasValue && generation.Value != _editorLanTestGeneration)
                return;

            _editorLanTestBusy = false;
            if (!preserveRunningService)
                _editorLanTestTransportChangePending = false;
            var portBusy = message.Contains("Address already in use", StringComparison.OrdinalIgnoreCase) ||
                           message.Contains("Only one usage of each socket address", StringComparison.OrdinalIgnoreCase) ||
                           message.Contains("address is already in use", StringComparison.OrdinalIgnoreCase);
            _editorLanTestStatus = portBusy ? "Port 8765 is busy" : "Error";
            _editorLanTestDetails = string.IsNullOrWhiteSpace(message) ? "Unknown LAN-test error." : message;
            _statusMessage = "Local Test: " + _editorLanTestDetails;
            if (!preserveRunningService)
            {
                _editorLanTestRunning = false;
                service = _editorLanTestService;
                _editorLanTestService = null;
                cleanupWorkspace ??= _editorLanTestWorkspace;
                _editorLanTestWorkspace = null;
                _editorLanTestAddress = string.Empty;
                _editorLanTestAdbStatus = _skin.GameConfig.UseAdb ? "Waiting for Local Test" : "Disabled";
                _editorLanTestAdbDetails = _skin.GameConfig.UseAdb
                    ? "Start Local Test to reconnect an Android device."
                    : "ADB is disabled. Local Test will be available over LAN.";
                _editorLanTestAdbAvailable = false;
                _editorLanTestAdbDevices = [];
                _editorLanTestAdbWizardOpen = false;
            }
        }

        try { service?.Dispose(); } catch { }
        if (!preserveRunningService)
        {
            StopEditorLanTestAdbBridge();
            DeleteEditorLanTestWorkspace(cleanupWorkspace);
        }
        TSC.Program.LogRuntime($"LAN_TEST_FAILED error={message}");
    }

    private void EnsureEditorLanTestGeneration(int generation)
    {
        if (generation != Volatile.Read(ref _editorLanTestGeneration))
            throw new OperationCanceledException("LAN test was stopped or the song changed.");
    }

    private static void DeleteEditorLanTestWorkspace(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace)) return;
        try
        {
            var full = Path.GetFullPath(workspace);
            var root = Path.GetFullPath(Path.Combine(UserDataPaths.RootDirectory, "State", "LanTest"))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && Directory.Exists(full))
                Directory.Delete(full, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            TSC.Program.LogRuntime($"LAN_TEST_WORKSPACE_CLEANUP_FAILED path={workspace} error={ex.Message}");
        }
    }

    private static string BuildEditorLanTestAddressList()
    {
        try
        {
            var addresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up &&
                                  adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                  adapter.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(item => item.Address)
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork &&
                                  !IPAddress.IsLoopback(address) &&
                                  !address.GetAddressBytes().AsSpan(0, 1).SequenceEqual(new byte[] { 169 }))
                .Select(address => address.ToString())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(address => address.StartsWith("192.168.", StringComparison.Ordinal) ? 0 :
                    address.StartsWith("10.", StringComparison.Ordinal) ? 1 :
                    address.StartsWith("172.", StringComparison.Ordinal) ? 2 : 3)
                .Take(4)
                .ToArray();
            return addresses.Length == 0 ? "No LAN IPv4 address detected" : string.Join("  ·  ", addresses.Select(address => $"{address}:{EditorLanTestPort}"));
        }
        catch (Exception ex) when (ex is NetworkInformationException or SocketException or InvalidOperationException)
        {
            return "Could not detect a LAN IPv4 address";
        }
    }

    private void AddEditorLanTestUiState(Dictionary<string, object?> state)
    {
        string status;
        string details;
        string address;
        bool running;
        bool busy;
        bool stale;
        bool legacyMode;
        string adbStatus;
        string adbDetails;
        string[] adbDevices;
        lock (_editorLanTestSync)
        {
            status = _editorLanTestStatus;
            details = _editorLanTestDetails;
            address = _editorLanTestAddress;
            running = _editorLanTestRunning;
            busy = _editorLanTestBusy;
            stale = _editorLanTestDataStale;
            legacyMode = _editorLanTestLegacyMode;
            adbStatus = _editorLanTestAdbStatus;
            adbDetails = _editorLanTestAdbDetails;
            adbDevices = _editorLanTestAdbDevices.ToArray();
        }

        var musicAvailable = IsEditorLanTestMusicAvailable();
        var chartSummary = GetEditorLanTestChartSummary();
        state["meta_test_status"] = status;
        state["meta_test_details"] = details;
        state["meta_test_address"] = address;
        state["meta_test_running"] = running;
        state["meta_test_busy"] = busy;
        state["meta_test_data_stale"] = running && stale;
        state["meta_test_legacy_enabled"] = legacyMode;
        state["meta_test_transfer_mode"] = legacyMode ? "LEGACY · SEPARATE FILES" : "PACKAGE · COMPLETE .TSTS";
        state["meta_test_music_available"] = musicAvailable;
        state["meta_test_chart_summary"] = chartSummary;
        var segmentStartTick = GetEditorLanTestSegmentDisplayTick(isStart: true);
        var segmentEndTick = GetEditorLanTestSegmentDisplayTick(isStart: false);
        var segmentLengthTicks = Math.Max(0, segmentEndTick - segmentStartTick);
        var segmentLengthSeconds = _tempo is null ? 0.0 : Math.Max(0,
            _tempo.TickToSeconds(segmentEndTick) - _tempo.TickToSeconds(segmentStartTick));
        var segmentLengthLabel = FormatEditorLanTestSegmentValue(segmentLengthTicks, segmentLengthSeconds);
        state["meta_test_segment_active"] = IsEditorLanTestSegmentActive;
        state["meta_test_segment_start_label"] = GetEditorLanTestSegmentPositionLabel(isStart: true);
        state["meta_test_segment_end_label"] = GetEditorLanTestSegmentPositionLabel(isStart: false);
        state["meta_test_segment_length"] = IsEditorLanTestSegmentActive
            ? segmentLengthLabel : $"Full chart · {segmentLengthLabel}";
        state["meta_test_segment_start_pending"] = _editorLanTestSegmentStartPlacementPending;
        state["meta_test_segment_end_pending"] = _editorLanTestSegmentEndPlacementPending;
        state["meta_test_segment_clear_enabled"] = IsEditorLanTestSegmentActive;
        state["meta_test_segment_controls_enabled"] = _chartEditorMode && _chart is not null && !busy &&
            !_editorPanelsViewEnabled && !_editorPreviewMode;
        state["meta_test_start_enabled"] = !busy && !running && _chartEditorMode && _chart is not null &&
            musicAvailable && chartSummary is not ("No enabled charts" or "Open a chart first");
        state["meta_test_refresh_enabled"] = running && !busy;
        state["meta_test_stop_enabled"] = running;
        state["meta_test_adb_enabled"] = _skin.GameConfig.UseAdb;
        state["meta_test_adb_status"] = _skin.GameConfig.UseAdb ? adbStatus : "Disabled";
        state["meta_test_adb_details"] = adbDetails;
        state["meta_test_adb_devices"] = adbDevices;
        state["meta_test_adb_wizard_open"] = _editorLanTestAdbWizardOpen;
        state["meta_test_adb_wizard_mode"] = _editorLanTestAdbWizardMode;
        state["meta_test_adb_pair_address"] = _editorLanTestAdbPairAddress;
        state["meta_test_adb_pair_code"] = _editorLanTestAdbPairCode;
        state["meta_test_adb_edit_field"] = IsEditorLanTestAdbTextField(_editorMetaEditingField) ? _editorMetaEditingField : string.Empty;
        state["meta_test_adb_edit_value"] = IsEditorLanTestAdbTextField(_editorMetaEditingField) ? _editorMetaInputText : string.Empty;
        if (IsEditorLanTestAdbTextField(_editorMetaEditingField))
        {
            var adbMetrics = GetEditorTextFieldMetrics(_editorMetaInputText, _editorMetaInputCaretIndex, _editorMetaSelectionAnchor);
            state["meta_test_adb_caret_offset"] = adbMetrics.CaretOffset;
            state["meta_test_adb_selection_offset"] = adbMetrics.SelectionOffset;
            state["meta_test_adb_selection_width"] = adbMetrics.SelectionWidth;
            state["meta_test_adb_text_width"] = adbMetrics.TextWidth;
        }
        else
        {
            state["meta_test_adb_caret_offset"] = 0;
            state["meta_test_adb_selection_offset"] = 0;
            state["meta_test_adb_selection_width"] = 0;
            state["meta_test_adb_text_width"] = 0;
        }
    }
}
