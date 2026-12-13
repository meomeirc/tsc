using Microsoft.Xna.Framework;

namespace TSC.Ares;

public enum NoteType
{
    Single = 0,
    SingleLong = 1,
    LinkHead = 2,
    LinkTail = 3,
    Vibrato = 4,
    End = 5
}

public enum SuperFlickFamily
{
    None,
    Outer,
    Inner
}

/// <summary>Bundle layout selected when creating a new editor chart.</summary>
public enum ChartBundleTemplate
{
    Tsc,
    Bold,
    Tsts
}

public sealed class ChartEvent
{
    public int Tick { get; set; }
    public int Track { get; set; }
    public int Attr { get; set; }
    public int RawType { get; set; }
    public int TypeIndex { get; set; }
    public int Duration { get; set; }
    public NoteType NoteType { get; set; }
    public int EventIndex { get; set; }
    public int LinePair { get; set; } = -1;
    public int? TwinPairId { get; set; }
    // Editor-only note-pattern membership. These identifiers are persisted by
    // NoteGroupMetadataCodec in reserved track-31..40 metadata events (older
    // TSC-455 files may contain the distributed encoding on tracks 31..63).
    public int? NoteGroupId { get; set; }
    public int? NoteGroupInstanceId { get; set; }
    public int? NoteGroupMemberId { get; set; }
    public bool LoopReconstructed { get; set; }
    public string? LoopPhase { get; set; }
    public string? Kind { get; set; }
    public float Value { get; set; }
    public int Instrument { get; set; }
    public int Velocity { get; set; } = 127;
    public int Pan { get; set; } = 64;

    public int EndTick => Tick + Math.Max(1, Duration);
    public bool IsHoldNote => NoteType is NoteType.SingleLong or NoteType.Vibrato;
    // Small/ordinary flick notes: 10=left, 30=up, 50=right.
    // These do not change gear/bank and are intentionally separate from SuperFlick.
    public bool IsFlick => Attr is 10 or 50;
    public int FlickDirection => IsFlick ? Attr / 10 : 0;

    // ARES SuperFlick attributes are exact path identifiers, not a general
    // direction field. Keep this explicit so unrelated/unknown attributes are
    // never treated as SuperFlicks by integer division.
    public bool IsSuperFlick => Attr is 20 or 40 or 60 or 70 or 80 or 90;

    /// <summary>Resolve the SuperFlick side from both its raw attribute and source bank.</summary>
    public string? GetSuperFlickSide()
    {
        if (!IsSuperFlick)
            return null;

        // Attr 60/70 are bank-aware path IDs:
        //   1K/3K source: 70=left, 60=right (open-start -> 2K from either bank)
        //   2K source: 60=left, 70=right (2K->1K)
        var sourceBank = GearState.Position(Track)?.Bank;
        if (Attr is 60 or 70)
        {
            if (sourceBank == "Center")
                return Attr == 60 ? "left" : "right";
            return Attr == 70 ? "left" : "right";
        }

        return Attr switch
        {
            20 or 80 => "left",
            40 or 90 => "right",
            _ => null
        };
    }

    /// <summary>
    /// Attr 60/70 notes authored in either outer bank are open-start SuperFlicks:
    /// the same logical path is visible/usable from both the 1K and 3K banks.
    /// Center-bank 60/70 events retain their existing 2K->1K behavior.
    /// </summary>
    public bool IsOpenStartSuperFlick
    {
        get
        {
            if (Attr is not (60 or 70))
                return false;
            var bank = GearState.Position(Track)?.Bank;
            return bank is "Forward" or "Backward";
        }
    }

    /// <summary>Canonical bank identity used to deduplicate an open-start visual.</summary>
    public string? GetSuperFlickVisualBankKey()
    {
        var position = GearState.Position(Track);
        if (position is null)
            return null;
        return IsOpenStartSuperFlick ? "OpenStart" : position.Value.Bank;
    }

    /// <summary>
    /// Whether this event's bank-wide SuperFlick visual occupies the specified bank
    /// on its own side. Open-start 60/70 paths occupy both outer banks.
    /// </summary>
    public bool OccupiesSuperFlickVisualBank(string bank)
    {
        var position = GearState.Position(Track);
        if (position is null || !IsSuperFlick)
            return false;
        if (string.Equals(position.Value.Bank, bank, StringComparison.OrdinalIgnoreCase))
            return true;
        return IsOpenStartSuperFlick && (bank is "Forward" or "Backward");
    }

    /// <summary>
    /// Whether this SuperFlick reserves the physical track. A normal SuperFlick
    /// reserves every track in its authored bank; an open-start 60/70 also
    /// reserves every track in the other outer bank on the same side.
    /// </summary>
    public bool OccupiesSuperFlickVisualTrack(int track)
        => SuperFlickVisualFootprintContainsTrack(Attr, Track, track);

    /// <summary>Tests whether a SuperFlick's visual footprint contains a physical track.</summary>
    public static bool SuperFlickVisualFootprintContainsTrack(int attr, int superFlickTrack, int candidateTrack)
    {
        var sourcePosition = GearState.Position(superFlickTrack);
        var targetPosition = GearState.Position(candidateTrack);
        if (sourcePosition is null || targetPosition is null ||
            !string.Equals(sourcePosition.Value.Side, targetPosition.Value.Side, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(sourcePosition.Value.Bank, targetPosition.Value.Bank, StringComparison.OrdinalIgnoreCase))
            return true;

        var openStart = (attr is 60 or 70) &&
            (sourcePosition.Value.Bank is "Forward" or "Backward");
        return openStart && (targetPosition.Value.Bank is "Forward" or "Backward");
    }

    /// <summary>Tests whether two authored SuperFlicks have overlapping bank-wide visuals.</summary>
    public static bool SuperFlickVisualFootprintsOverlap(int firstAttr, int firstTrack, int secondAttr, int secondTrack)
    {
        var first = GearState.Position(firstTrack);
        var second = GearState.Position(secondTrack);
        if (first is null || second is null ||
            !string.Equals(first.Value.Side, second.Value.Side, StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(first.Value.Bank, second.Value.Bank, StringComparison.OrdinalIgnoreCase))
            return true;

        static bool IsOuterBank(string bank) => bank is "Forward" or "Backward";
        var firstOpenStart = (firstAttr is 60 or 70) && IsOuterBank(first.Value.Bank);
        var secondOpenStart = (secondAttr is 60 or 70) && IsOuterBank(second.Value.Bank);
        return (firstOpenStart && IsOuterBank(second.Value.Bank)) ||
               (secondOpenStart && IsOuterBank(first.Value.Bank));
    }

    /// <summary>Visual side of the authored SuperFlick strip.</summary>
    public string? GetSuperFlickRenderSide() => GetSuperFlickSide();

    /// <summary>
    /// Resolve the visual family from the authored path and source track.
    /// 20/40 are outer 1K&lt;-&gt;3K paths; 80/90 are outer 2K-&gt;3K paths.
    /// For 60/70, either outer bank is the same open-start inner path into 2K;
    /// Center retains the outer 2K-&gt;1K path. Outer banks use 70=left/60=right;
    /// Center uses 60=left/70=right.
    /// The route state is intentionally not used to select a different family:
    /// malformed events must still render as authored for debugging.
    /// </summary>
    public SuperFlickFamily GetSuperFlickFamily(GearState? state = null)
    {
        _ = state; // Kept for call-site compatibility; the path is attribute/track-defined.
        if (!IsSuperFlick)
            return SuperFlickFamily.None;
        return Attr switch
        {
            20 or 40 or 80 or 90 => SuperFlickFamily.Outer,
            60 or 70 => GearState.Position(Track)?.Bank == "Center"
                ? SuperFlickFamily.Outer
                : SuperFlickFamily.Inner,
            _ => SuperFlickFamily.None
        };
    }

    /// <summary>
    /// Returns the bank where the event was authored. Open-start 60/70 visuals
    /// additionally render in the other outer bank; this value remains the source
    /// bank for editing/debug metadata. Gear state only decides whether it is hittable.
    /// </summary>
    public string? GetSuperFlickSourceBank(GearState? state = null)
    {
        _ = state; // Kept for call-site compatibility.
        return IsSuperFlick
            ? GearState.Position(Track)?.Bank ?? (Attr is 80 or 90 ? "Center" : null)
            : null;
    }

}


/// <summary>Reusable note-pattern definition stored inside the chart.</summary>
public sealed class NoteGroupDefinition
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public List<NoteGroupMember> Members { get; set; } = new();
}

/// <summary>One relative note in a reusable note-pattern definition.</summary>
public sealed record NoteGroupMember(
    int Id,
    int TickOffset,
    int TrackOffset,
    int Attr,
    int Duration,
    int Instrument,
    int Velocity,
    int Pan,
    NoteType NoteType,
    int ChainGroup,
    int OriginalLinePair);

/// <summary>Maps one canonical group lane to its physical lane in a placed instance.</summary>
public sealed record NoteGroupTrackMapping(int CanonicalTrack, int Track);

/// <summary>One placed copy of a note group. Track mappings allow bank-aware placement without resizing the pattern.</summary>
public sealed record NoteGroupInstance(
    int GroupId,
    int InstanceId,
    int StartTick,
    int StartTrack,
    bool IsMirrored = false,
    List<NoteGroupTrackMapping>? TrackMap = null);

public sealed class ChartTrack
{
    public int TrackIndex { get; init; }
    public List<ChartEvent> Events { get; } = new();
}

/// <summary>Raw B2 instrument-table entry preserved for ARES re-export.</summary>
public sealed record AresInstrumentDefinition(int InstrumentNumber, bool Streamed, uint Reference);

public readonly record struct LinkSegment(ChartEvent Head, ChartEvent Tail);

public sealed class AresChart
{
    // Optional song/chart metadata used by the standalone TSC format.
    public string? Name { get; set; }
    public string? Artist { get; set; }
    public string? Series { get; set; }
    public string? Mapper { get; set; }
    public string? Description { get; set; }
    public string? Element { get; set; }
    // Song-wide values stored in song.json rather than in the ARES event stream.
    public string? Version { get; set; } = "1.0.0";
    public string? ScPasscode { get; set; }
    public string? Difficulty { get; set; }
    // Per-difficulty judgement timing windows (milliseconds). These are stored
    // in song.json for TSC, TSTS, and BOLD bundles. BOLD also retains its FPK
    // metadata entry for compatibility with the editor's package metadata.
    public double PerfectPlusWindowMs { get; set; } = 30.0;
    public double PerfectWindowMs { get; set; } = 70.0;
    public double GoodWindowMs { get; set; } = 120.0;
    public int? Level { get; set; }
    public string? MusicPath { get; set; }
    public string? PreviewPath { get; set; }
    // The selected source-audio preview range is editor metadata. It is stored
    // in the reserved-track metadata payload, never in song.json.
    public int? PreviewStartMilliseconds { get; set; }
    public int? PreviewEndMilliseconds { get; set; }
    public bool HasPreviewRange => PreviewStartMilliseconds.HasValue &&
        PreviewEndMilliseconds.HasValue && PreviewStartMilliseconds.Value >= 0 &&
        PreviewEndMilliseconds.Value > PreviewStartMilliseconds.Value;
    public string? AlbumPath { get; set; }
    public string? AlbumBigPath { get; set; }
    public uint RawMagic { get; set; }
    // ARES/B2 has a fixed-width track table in original-game charts. Retain the
    // source count through TSC edits so empty auxiliary tracks are not discarded.
    public int AresTrackCount { get; set; } = 64;
    // The outer 28-byte ARES header contains opaque fields and the stream keys.
    // TSC stores this as opaque round-trip metadata when a chart originated as ARES.
    public byte[]? AresHeaderTemplate { get; set; }
    public int TicksPerMeasure { get; set; } = 192;
    // Song-wide metadata BPM (song.json `bpm`), used as the base BPM for
    // metadata-driven behavior such as MMOD. This is independent of the actual
    // chart starting tempo stored in InitialTempo and the tick-0 tempo event.
    public double MetadataBpm { get; set; } = 120;
    public double InitialTempo { get; set; } = 120;
    public int PlayTick { get; set; }
    public double PlayTime { get; set; }
    public List<ChartTrack> Tracks { get; } = new();
    public List<ChartEvent> Events { get; } = new();
    public List<string> InstrumentNames { get; } = new();
    public List<uint> InstrumentNameHuffmanFrequencies { get; } = new();
    public List<int> InstrumentNameReferences { get; } = new();
    public List<AresInstrumentDefinition> Instruments { get; } = new();
    public List<LinkSegment> Links { get; } = new();
    public List<(int Tick, double Bpm)> TempoEvents { get; } = new();
    public List<NoteGroupDefinition> NoteGroups { get; } = new();
    public List<NoteGroupInstance> NoteGroupInstances { get; } = new();
    public int InitialGearAttr { get; set; }
    public int AudioOriginTick { get; set; }
    public bool MainLoopGenerated { get; set; }
    public int MainLoopGeneratedEvents { get; set; }
    public int MainLoopLateGeneratedEvents { get; set; }
    public int MainLoopBridgeGeneratedEvents { get; set; }
    public int? MainLoopEndTargetTick { get; set; }
    public bool LateCallbackDetected { get; set; }
    public int? LateCallbackRawSeed { get; set; }
    public int? LateCallbackTargetSeed { get; set; }
    public int LateCallbackPeriod { get; set; }
    public int LateCallbackTargetStep { get; set; }
    public bool MainLoopDetected { get; set; }
    public int? MainLoopSourceTick { get; set; }
    public int? MainLoopTargetTick { get; set; }

    public double TicksPerBeat => TicksPerMeasure / 4.0;

    public ChartTrack? FindTrack(int index) => Tracks.FirstOrDefault(t => t.TrackIndex == index);
}

public readonly record struct TempoSegment(int Tick, double Bpm);

public sealed class TempoMap
{
    private readonly List<TempoSegment> _segments;
    private readonly double _ticksPerBeat;
    private readonly double[] _secondsAtSegmentStart;

    public TempoMap(AresChart chart)
    {
        _ticksPerBeat = chart.TicksPerBeat;
        _segments = new List<TempoSegment> { new(0, chart.InitialTempo) };
        _segments.AddRange(chart.TempoEvents.Where(x => x.Bpm > 0).Select(x => new TempoSegment(x.Tick, x.Bpm)));
        _segments.Sort((a, b) => a.Tick.CompareTo(b.Tick));

        _secondsAtSegmentStart = new double[_segments.Count];
        var seconds = 0.0;
        for (var i = 1; i < _segments.Count; i++)
        {
            var previous = _segments[i - 1];
            var segment = _segments[i];
            var deltaTicks = Math.Max(0.0, segment.Tick - previous.Tick);
            seconds += deltaTicks / _ticksPerBeat * 60.0 / Math.Max(1e-9, previous.Bpm);
            _secondsAtSegmentStart[i] = seconds;
        }
    }

    public double InitialBpm => _segments[0].Bpm;
    public double TicksPerBeat => _ticksPerBeat;
    public IReadOnlyList<TempoSegment> Segments => _segments;

    private int SegmentIndexAtTick(double tick)
    {
        var lo = 0;
        var hi = _segments.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (_segments[mid].Tick <= tick)
                lo = mid + 1;
            else
                hi = mid;
        }
        return Math.Max(0, lo - 1);
    }

    private int SegmentIndexAtSeconds(double seconds)
    {
        var lo = 0;
        var hi = _secondsAtSegmentStart.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (_secondsAtSegmentStart[mid] <= seconds)
                lo = mid + 1;
            else
                hi = mid;
        }
        return Math.Max(0, lo - 1);
    }

    public double BpmAt(double tick) => _segments[SegmentIndexAtTick(tick)].Bpm;

    public double TickToSeconds(double tick)
    {
        if (tick <= 0)
            return 0;
        var index = SegmentIndexAtTick(tick);
        var segment = _segments[index];
        return _secondsAtSegmentStart[index] +
               (tick - segment.Tick) / _ticksPerBeat * 60.0 / Math.Max(1e-9, segment.Bpm);
    }

    public double SecondsToTick(double seconds)
    {
        if (seconds <= 0)
            return 0;
        var index = SegmentIndexAtSeconds(seconds);
        var segment = _segments[index];
        return segment.Tick +
               (seconds - _secondsAtSegmentStart[index]) * segment.Bpm * _ticksPerBeat / 60.0;
    }

    // This is a spatial coordinate, not elapsed time: every chart tick occupies
    // the same distance regardless of the tempo at that tick. BPM affects how
    // quickly playback advances through ticks, but never stretches the chart space.
    public double ScrollUnitsAtTick(double tick) => tick;

    public double ScrollUnitsBetweenTicks(double fromTick, double toTick) => toTick - fromTick;
}
