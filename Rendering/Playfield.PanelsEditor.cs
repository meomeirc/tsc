using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using System.Globalization;
using TSC.Ares;
using TSC.Input;
using Color = Microsoft.Xna.Framework.Color;
using Point = Microsoft.Xna.Framework.Point;
using Rectangle = Microsoft.Xna.Framework.Rectangle;
using Keys = Microsoft.Xna.Framework.Input.Keys;

namespace TSC.Rendering;

public sealed partial class Playfield
{
    private bool _editorPanelUsingSharedDrag;
    private int _editorPanelDragStartPointerTrack;
    private int _editorPanelDragTickOffset;
    private int _editorPanelDragEndTickOffset;
    private bool _editorPanelsMarqueeArmed;
    private bool _editorPanelsMarqueeSelecting;
    private bool _editorPanelsPlacementPending;
    private int _editorPanelsPendingPlacementTick;
    private int _editorPanelsPendingPlacementTrack = -1;
    private bool _editorPanelsConnectorClickPending;
    private int _editorPanelsPendingConnectorTick;
    private ChartEvent? _editorPanelsPendingConnectorNote;
    private bool _editorPanelsPendingConnectorAdditive;
    private ChartEvent? _editorPanelsPendingSelectNote;
    private bool _editorPanelsPendingSelectAdditive;
    private ChartEvent? _editorPanelsPendingSelectedMoveNote;
    private bool _editorPanelsPendingSelectedMoveDurationGrip;
    private bool _editorPanelsPendingSelectedMoveTouch;
    private int _editorPanelsPendingSelectedMoveTick;
    private int _editorPanelsPendingSelectedMoveTrack = -1;
    private Vector2 _editorPanelsMarqueeStart;
    private Vector2 _editorPanelsMarqueeCurrent;
    private double _editorPanelsMarqueeStartTick;
    private double _editorPanelsMarqueeCurrentTick;
    private float _editorPanelsMarqueeStartTrackCoord;
    private float _editorPanelsMarqueeCurrentTrackCoord;
    private bool _editorPanelsHoverValid;
    private int _editorPanelsHoverTick = -1;
    private int _editorPanelsHoverTrack = -1;
    private bool _editorPanelsConnectorAwaitTarget;
    private bool _editorPanelsConnectorPreviewValid;
    private int _editorPanelsConnectorPreviewTick = -1;
    private readonly Dictionary<(int Tick, int Track), ChartEvent> _editorPanelEventsByCell = new();
    private readonly Dictionary<int, int> _editorPanelsNextEventIndexByTrack = new();
    private bool _editorPanelAnimationBankCopyModalOpen;
    private string? _editorPanelAnimationBankCopySourceCode;
    private bool _editorPanelAnimationBankCopyPreserveTiming = true;
    private readonly List<string> _editorPanelAnimationBankCopyAvailableSources = new();

    private static Color GetEditorPanelsAttributeColor(int attr) => attr switch
    {
        101 => new Color(255, 59, 48),   // red
        102 => new Color(255, 149, 0),   // orange
        103 => new Color(255, 214, 10),  // yellow
        104 => new Color(52, 199, 89),   // green
        105 => new Color(48, 209, 232),  // cyan
        106 => new Color(0, 122, 255),   // blue
        107 => new Color(175, 82, 222),  // purple
        108 => new Color(255, 45, 146),  // pink
        _ => Color.White
    };

    private static bool IsEditorPanelAnimationTrackEvent(ChartEvent ev)
        => ev.Kind == "Note" && ev.Track is >= 17 and <= 20 && ev.Attr is >= 101 and <= 108;

    // Reconstructed callback-loop copies are runtime panel cues too, but only
    // authored RawType=1 notes should be directly selectable/editable in the panel.
    private static bool IsEditorPanelAnimationEvent(ChartEvent ev)
        => IsEditorPanelAnimationTrackEvent(ev) && ev.RawType == 1;

    // All panel animation attributes use the same short 6-tick placement default.
    private int GetDefaultEditorPanelAnimationDuration(int attr)
    {
        return 6;
    }

    private Rectangle GetEditorPanelsTrackAreaBounds(int virtualWidth, int virtualHeight)
    {
        var unit = _projection.ScalePixels(1f);
        var gap = Math.Max(8, (int)MathF.Round(12f * unit));
        var leftMargin = Math.Max(3, (int)MathF.Round(8f * unit));
        var preferredWidth = Math.Max(112, (int)MathF.Round(288f * unit));
        // The attribute toolbar occupies the upper-right corner. Put the four
        // full-height animation tracks entirely to its left so the buttons never
        // cover notes or make their hit areas unreachable.
        var toolbar = GetEditorTopStripPanelBounds(virtualWidth, virtualHeight);
        var right = Math.Max(leftMargin + 1, toolbar.Left - gap);
        var width = Math.Min(preferredWidth, Math.Max(1, right - leftMargin));
        var x = Math.Max(leftMargin, right - width);
        var top = Math.Max(2, (int)MathF.Round(7f * unit));
        var bottomMargin = Math.Max(3, (int)MathF.Round(7f * unit));
        return new Rectangle(x, top, Math.Max(1, right - x), Math.Max(1, virtualHeight - top - bottomMargin));
    }

    private Rectangle GetEditorPanelsTrackColumnBounds(int track, int virtualWidth, int virtualHeight)
    {
        if (track is < 17 or > 20)
            return Rectangle.Empty;
        var area = GetEditorPanelsTrackAreaBounds(virtualWidth, virtualHeight);
        var unit = _projection.ScalePixels(1f);
        var gap = Math.Max(1, (int)MathF.Round(3f * unit));
        var columnWidth = Math.Max(1, (area.Width - gap * 3) / 4);
        var index = track - 17;
        var x = area.X + index * (columnWidth + gap);
        var width = index == 3 ? area.Right - x : columnWidth;
        return new Rectangle(x, area.Y, Math.Max(1, width), area.Height);
    }

    private float GetEditorPanelsPixelsPerTravelUnit()
    {
        // ScrollPixelsAtTicks is expressed in chart travel units, not screen pixels.
        // The gameplay lane spreads those units across its configured travel length.
        // Apply the same average travel-to-screen ratio here, but keep the overlay
        // linear so animation cues fall at one steady speed in both 2D and 3D views.
        var travelLength = Math.Max(1f, _projection.LaneTravelDistanceForNormalizedX(0f));
        var screenLength = Math.Max(1f, _projection.JudgeY - _projection.LaneStartY);
        return screenLength / travelLength;
    }

    private float GetEditorPanelsTickY(double tick, double currentTick, GearState currentState)
    {
        _ = currentState;
        var travelPixels = _projection.ScrollPixelsAtTicks(Math.Max(0.0, tick), currentTick);
        return _projection.JudgeY - travelPixels * GetEditorPanelsPixelsPerTravelUnit();
    }

    private double GetEditorPanelsContinuousTickAtY(float y, double currentTick, GearState currentState)
    {
        if (_chart is null || _tempo is null || !float.IsFinite(y))
            return Math.Max(0.0, currentTick);

        // Invert the actual tempo-map scroll curve. Keep this continuous for the
        // orange drag preview; the committed empty-tick selector is snapped later.
        var lowTick = 0.0;
        var highTick = Math.Min(1_000_000_000.0,
            Math.Max(currentTick + 10_000.0, _chart.PlayTick + 10_000.0));
        while (highTick < 1_000_000_000.0 && GetEditorPanelsTickY(highTick, currentTick, currentState) > y)
            highTick = Math.Min(1_000_000_000.0, Math.Max(highTick + 1.0, highTick * 2.0));

        for (var i = 0; i < 48; i++)
        {
            var midTick = (lowTick + highTick) * 0.5;
            if (GetEditorPanelsTickY(midTick, currentTick, currentState) > y)
                lowTick = midTick;
            else
                highTick = midTick;
        }

        return Math.Clamp((lowTick + highTick) * 0.5, 0.0, 1_000_000_000.0);
    }

    private int GetEditorPanelsSnappedTickAtY(float y, double currentTick, GearState currentState)
    {
        // Snap the continuous tick directly. Rounding to an integer first can
        // shift the halfway point between grid lines and cause inconsistent drops.
        var continuousTick = GetEditorPanelsContinuousTickAtY(y, currentTick, currentState);
        var snap = Math.Max(1, (int)Math.Round(GetEditorSnapTicks(), MidpointRounding.AwayFromZero));
        return Math.Max(0, (int)Math.Round(
            Math.Round(continuousTick / snap, MidpointRounding.AwayFromZero) * snap,
            MidpointRounding.AwayFromZero));
    }

    private int SnapPanelTickAtOrAfter(int tick)
    {
        var snap = Math.Max(1, (int)Math.Round(GetEditorSnapTicks(), MidpointRounding.AwayFromZero));
        return Math.Max(0, (int)Math.Ceiling(Math.Max(0, tick) / (double)snap) * snap);
    }

    private float GetEditorPanelsTrackCoordinateAtX(float x, int virtualWidth, int virtualHeight)
    {
        var area = GetEditorPanelsTrackAreaBounds(virtualWidth, virtualHeight);
        var clampedX = Math.Clamp(x, area.Left, area.Right);
        var c0 = GetEditorPanelsTrackColumnBounds(17, virtualWidth, virtualHeight).Center.X;
        var c1 = GetEditorPanelsTrackColumnBounds(18, virtualWidth, virtualHeight).Center.X;
        var c2 = GetEditorPanelsTrackColumnBounds(19, virtualWidth, virtualHeight).Center.X;
        var c3 = GetEditorPanelsTrackColumnBounds(20, virtualWidth, virtualHeight).Center.X;

        // Track centers are the X anchors, just as lane centers are in gameplay.
        // Piecewise interpolation keeps the exact visual column centers aligned
        // even when integer rounding makes the edge columns slightly different.
        if (clampedX <= c0)
            return 17f + 0.5f * ((clampedX - area.Left) / Math.Max(1f, c0 - area.Left));
        if (clampedX <= c1)
            return 17.5f + (clampedX - c0) / Math.Max(1f, c1 - c0);
        if (clampedX <= c2)
            return 18.5f + (clampedX - c1) / Math.Max(1f, c2 - c1);
        if (clampedX <= c3)
            return 19.5f + (clampedX - c2) / Math.Max(1f, c3 - c2);
        return 20.5f + 0.5f * ((clampedX - c3) / Math.Max(1f, area.Right - c3));
    }

    private int SnapPanelTick(int tick)
    {
        var snap = Math.Max(1, (int)Math.Round(GetEditorSnapTicks(), MidpointRounding.AwayFromZero));
        return Math.Max(0, (int)Math.Round(tick / (double)snap, MidpointRounding.AwayFromZero) * snap);
    }

    private int GetEditorPanelsTrackAtX(float x, int virtualWidth, int virtualHeight)
    {
        for (var track = 17; track <= 20; track++)
        {
            var column = GetEditorPanelsTrackColumnBounds(track, virtualWidth, virtualHeight);
            if (x >= column.Left && x < column.Right)
                return track;
        }
        var area = GetEditorPanelsTrackAreaBounds(virtualWidth, virtualHeight);
        var fraction = Math.Clamp((x - area.Left) / Math.Max(1f, area.Width), 0f, 0.9999f);
        return 17 + Math.Clamp((int)(fraction * 4f), 0, 3);
    }

    private bool TryMapEditorPanelsPointToCell(Vector2 point, double currentTick, GearState currentState,
        int virtualWidth, int virtualHeight, out int tick, out int track)
    {
        tick = 0;
        track = -1;
        if (!GetEditorPanelsTrackAreaBounds(virtualWidth, virtualHeight).Contains((int)point.X, (int)point.Y))
            return false;
        track = GetEditorPanelsTrackAtX(point.X, virtualWidth, virtualHeight);
        tick = GetEditorPanelsSnappedTickAtY(point.Y, currentTick, currentState);
        return true;
    }

    private Rectangle GetEditorPanelsNoteHeadBounds(ChartEvent ev, double currentTick, GearState currentState,
        int virtualWidth, int virtualHeight)
    {
        var column = GetEditorPanelsTrackColumnBounds(ev.Track, virtualWidth, virtualHeight);
        if (column.IsEmpty)
            return Rectangle.Empty;
        var startY = GetEditorPanelsTickY(ev.Tick, currentTick, currentState);
        if (!float.IsFinite(startY))
            return Rectangle.Empty;

        var unit = _projection.ScalePixels(1f);
        var headHeight = Math.Max(28, (int)MathF.Round(32f * unit));
        var xInset = Math.Max(2, (int)MathF.Round(3f * unit));
        return new Rectangle(column.X + xInset,
            (int)MathF.Round(Math.Clamp(startY - headHeight * 0.5f, -100000f, 100000f)),
            Math.Max(1, column.Width - xInset * 2), headHeight);
    }

    private Rectangle GetEditorPanelsNoteBounds(ChartEvent ev, double currentTick, GearState currentState,
        int virtualWidth, int virtualHeight)
    {
        var column = GetEditorPanelsTrackColumnBounds(ev.Track, virtualWidth, virtualHeight);
        if (column.IsEmpty)
            return Rectangle.Empty;
        var head = GetEditorPanelsNoteHeadBounds(ev, currentTick, currentState, virtualWidth, virtualHeight);
        if (head.IsEmpty)
            return Rectangle.Empty;
        var top = head.Top;
        var bottom = head.Bottom;
        if (ev.Duration > 6)
        {
            var endY = GetEditorPanelsTickY(ev.EndTick, currentTick, currentState);
            if (!float.IsFinite(endY))
                return Rectangle.Empty;
            top = Math.Min(top, (int)MathF.Floor(endY));
            bottom = Math.Max(bottom, (int)MathF.Ceiling(endY));
        }
        // Include a visible resize grip for long cues, even when their true
        // endpoint is only a pixel or two from the head. Duration-six cues have none.
        if (ev.Duration > 6)
        {
            var gripY = GetEditorPanelsDurationGripY(ev, currentTick, currentState, virtualWidth, virtualHeight);
            var gripPadding = Math.Max(3, (int)MathF.Round(5f * _projection.ScalePixels(1f)));
            top = Math.Min(top, (int)MathF.Floor(gripY) - gripPadding);
            bottom = Math.Max(bottom, (int)MathF.Ceiling(gripY) + gripPadding);
        }
        return new Rectangle(column.X, top, column.Width, Math.Max(1, bottom - top));
    }

    private float GetEditorPanelsDurationGripY(ChartEvent ev, double currentTick, GearState currentState,
        int virtualWidth, int virtualHeight)
    {
        _ = virtualWidth;
        _ = virtualHeight;
        if (ev.Duration <= 6)
            return float.NaN;
        var startY = GetEditorPanelsTickY(ev.Tick, currentTick, currentState);
        var endY = GetEditorPanelsTickY(ev.EndTick, currentTick, currentState);
        var head = GetEditorPanelsNoteHeadBounds(ev, currentTick, currentState, virtualWidth, virtualHeight);
        var shortStub = Math.Max(3f, _projection.ScalePixels(3f));
        var actualDelta = endY - startY;
        // Very short long-note endpoints can land inside the head. Extend their
        // handle a few pixels past the head so durations above six remain resizable.
        // Duration-six animation cues intentionally have no endpoint grip.
        if (MathF.Abs(actualDelta) < Math.Max(28f, _projection.ScalePixels(32f)) * 0.55f)
            return head.IsEmpty ? startY - shortStub : head.Top - shortStub;
        return endY;
    }

    private Rectangle GetEditorPanelsDurationEndMarkerBounds(ChartEvent ev, float gripY,
        double currentTick, GearState currentState, int virtualWidth, int virtualHeight)
    {
        var head = GetEditorPanelsNoteHeadBounds(ev, currentTick, currentState, virtualWidth, virtualHeight);
        if (head.IsEmpty || !float.IsFinite(gripY))
            return Rectangle.Empty;
        var markerWidth = Math.Max(1, (int)MathF.Round(head.Width * 0.5f));
        return new Rectangle(head.X + (head.Width - markerWidth) / 2,
            (int)MathF.Round(gripY - head.Height * 0.5f), markerWidth, head.Height);
    }

    private ChartEvent? FindEditorPanelsNoteAtPoint(Vector2 point, double currentTick, GearState currentState,
        int virtualWidth, int virtualHeight, out bool durationGrip, out bool noteHead)
    {
        durationGrip = false;
        noteHead = false;
        if (_chart is null)
            return null;
        ChartEvent? best = null;
        var bestScore = float.MaxValue;
        var gripTolerance = Math.Max(8f, _projection.ScalePixels(6f));
        var gripWidth = Math.Max(24f, _projection.ScalePixels(28f));
        var trackIndex = GetEditorPanelsTrackAtX(point.X, virtualWidth, virtualHeight);
        var source = _chart.FindTrack(trackIndex)?.Events;
        if (source is null)
            return null;

        foreach (var ev in source)
        {
            if (!IsEditorPanelAnimationEvent(ev))
                continue;
            var rect = GetEditorPanelsNoteBounds(ev, currentTick, currentState, virtualWidth, virtualHeight);
            var head = GetEditorPanelsNoteHeadBounds(ev, currentTick, currentState, virtualWidth, virtualHeight);
            var column = GetEditorPanelsTrackColumnBounds(ev.Track, virtualWidth, virtualHeight);
            if (rect.IsEmpty || column.IsEmpty || !column.Contains((int)point.X, (int)point.Y))
                continue;

            var gripY = ev.Duration > 6
                ? GetEditorPanelsDurationGripY(ev, currentTick, currentState, virtualWidth, virtualHeight)
                : float.NaN;
            var selectedForHighlight = (_selectedEventKey.HasValue && KeyOf(ev) == _selectedEventKey.Value) ||
                                       _editorMultiSelectedEvents.Contains(ev);
            // When selected, the visible end handle is a half-width hollow box.
            // Hit-test that same footprint so dragging anywhere on the highlight
            // resizes the duration instead of falling through to a head/body move.
            var selectedEndBounds = selectedForHighlight && ev.Duration > 6 && float.IsFinite(gripY)
                ? GetEditorPanelsDurationEndMarkerBounds(ev, gripY, currentTick, currentState,
                    virtualWidth, virtualHeight)
                : Rectangle.Empty;
            var inGripX = MathF.Abs(point.X - column.Center.X) <= gripWidth * 0.5f;
            var hitHead = !head.IsEmpty && head.Contains((int)point.X, (int)point.Y);
            var isGrip = !_editorConnectorMode && !hitHead && ev.Duration > 6 && float.IsFinite(gripY) &&
                         ((!selectedEndBounds.IsEmpty && selectedEndBounds.Contains((int)point.X, (int)point.Y)) ||
                          (inGripX && MathF.Abs(point.Y - gripY) <= gripTolerance));
            var hitNote = rect.Contains((int)point.X, (int)point.Y);
            if (!isGrip && !hitNote)
                continue;

            // While an animation tool is armed, its note head remains the one
            // unambiguous selection target. The body and endpoint are placement
            // surfaces, so rank a head hit above a body/grip hit when notes overlap.
            var headDistance = Vector2.DistanceSquared(point,
                new Vector2(head.Center.X, GetEditorPanelsTickY(ev.Tick, currentTick, currentState)));
            var score = hitHead ? -2000f + headDistance :
                isGrip ? -1000f + MathF.Abs(point.Y - gripY) : headDistance;
            if (score < bestScore)
            {
                best = ev;
                bestScore = score;
                durationGrip = isGrip;
                noteHead = hitHead;
            }
        }
        return best;
    }

    private void OpenEditorPanelAnimationBankCopyModal()
    {
        if (!_chartEditorMode || !_editorPanelsViewEnabled || _chart is null)
            return;

        // Keep any unsaved changes in the active difficulty before resolving sibling
        // charts. HasEditorDifficultyChart lazily loads an available sibling into the
        // same per-difficulty state dictionary used by the difficulty switcher.
        StoreActiveEditorDifficulty();
        var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
        _editorPanelAnimationBankCopyAvailableSources.Clear();
        foreach (var code in EditorDifficultyCodes)
        {
            if (string.Equals(code, activeCode, StringComparison.OrdinalIgnoreCase))
                continue;
            if (HasEditorDifficultyChart(code))
                _editorPanelAnimationBankCopyAvailableSources.Add(code);
        }

        _editorPanelAnimationBankCopySourceCode = _editorPanelAnimationBankCopyAvailableSources.FirstOrDefault();
        // Preserve song time by default so copied cues keep their real-time placement
        // when the source and destination difficulties use different tempo maps.
        _editorPanelAnimationBankCopyPreserveTiming = true;
        _editorPanelAnimationBankCopyModalOpen = true;
        _statusMessage = _editorPanelAnimationBankCopyAvailableSources.Count > 0
            ? "Choose a difficulty and how to copy its animation bank."
            : "No other difficulty charts are available to copy animations from.";
    }

    private void CloseEditorPanelAnimationBankCopyModal()
    {
        _editorPanelAnimationBankCopyModalOpen = false;
        _editorPanelAnimationBankCopySourceCode = null;
        _editorPanelAnimationBankCopyPreserveTiming = true;
    }

    private void SelectEditorPanelAnimationBankCopySource(string? difficultyCode)
    {
        if (!_editorPanelAnimationBankCopyModalOpen || string.IsNullOrWhiteSpace(difficultyCode))
            return;
        var normalized = GetEditorDifficultyCode(difficultyCode);
        if (!_editorPanelAnimationBankCopyAvailableSources.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            return;
        _editorPanelAnimationBankCopySourceCode = normalized;
    }

    private void ToggleEditorPanelAnimationBankCopyPreserveTiming()
    {
        if (!_editorPanelAnimationBankCopyModalOpen)
            return;
        _editorPanelAnimationBankCopyPreserveTiming = !_editorPanelAnimationBankCopyPreserveTiming;
    }

    private static ChartEvent CloneEditorPanelAnimationEvent(ChartEvent source, int eventIndex)
        => new()
        {
            Tick = source.Tick,
            Track = source.Track,
            Attr = source.Attr,
            RawType = source.RawType,
            // Recompute the ARES type definition for the destination chart; a
            // source difficulty's type-table index is not portable across charts.
            TypeIndex = -1,
            Duration = source.Duration,
            NoteType = source.NoteType,
            EventIndex = eventIndex,
            LinePair = -1,
            TwinPairId = null,
            LoopReconstructed = source.LoopReconstructed,
            LoopPhase = source.LoopPhase,
            Kind = "Note",
            Value = source.Value,
            Instrument = source.Instrument,
            Velocity = source.Velocity,
            Pan = source.Pan
        };

    private void ApplyEditorPanelAnimationBankCopy(bool merge)
    {
        if (!_chartEditorMode || !_editorPanelsViewEnabled || _chart is null)
            return;
        var sourceCode = _editorPanelAnimationBankCopySourceCode;
        if (string.IsNullOrWhiteSpace(sourceCode) ||
            !_editorPanelAnimationBankCopyAvailableSources.Contains(sourceCode, StringComparer.OrdinalIgnoreCase) ||
            !HasEditorDifficultyChart(sourceCode) ||
            !_editorDifficultyStates.TryGetValue(sourceCode, out var sourceState))
        {
            _statusMessage = "Choose an available source difficulty first.";
            return;
        }

        var preserveTiming = _editorPanelAnimationBankCopyPreserveTiming;
        if (preserveTiming && _tempo is null)
        {
            _statusMessage = "Cannot preserve animation timing because the destination tempo map is unavailable.";
            return;
        }
        var sourceTempo = preserveTiming ? new TempoMap(sourceState.Chart) : null;
        var destinationTempo = preserveTiming ? _tempo : null;
        var sourceAudioOriginSeconds = sourceTempo?.TickToSeconds(sourceState.Chart.AudioOriginTick) ?? 0.0;
        var destinationAudioOriginSeconds = destinationTempo?.TickToSeconds(_chart.AudioOriginTick) ?? 0.0;
        var sourceNotes = sourceState.Chart.Events
            .Where(IsEditorPanelAnimationTrackEvent)
            .OrderBy(ev => ev.Tick)
            .ThenBy(ev => ev.Track)
            .ThenBy(ev => ev.EventIndex)
            .Select(ev =>
            {
                if (sourceTempo is null || destinationTempo is null)
                    return (Event: ev, Tick: ev.Tick, Duration: ev.Duration);

                // Keep each cue at the same elapsed chart/song time, not at the
                // same musical tick. Convert both boundaries so long cues retain
                // their real-time duration when the source and destination tempo
                // maps or ticks-per-beat differ.
                var startSeconds = sourceTempo.TickToSeconds(ev.Tick) - sourceAudioOriginSeconds;
                var endSeconds = sourceTempo.TickToSeconds(ev.EndTick) - sourceAudioOriginSeconds;
                var mappedStartSeconds = destinationAudioOriginSeconds + startSeconds;
                var mappedEndSeconds = destinationAudioOriginSeconds + endSeconds;
                var mappedStart = (int)Math.Clamp(Math.Round(destinationTempo.SecondsToTick(mappedStartSeconds),
                    MidpointRounding.AwayFromZero), 0.0, int.MaxValue);
                var mappedEnd = mappedStart < int.MaxValue
                    ? (int)Math.Clamp(Math.Round(destinationTempo.SecondsToTick(mappedEndSeconds),
                        MidpointRounding.AwayFromZero), (double)mappedStart + 1.0, int.MaxValue)
                    : int.MaxValue;
                return (Event: ev, Tick: mappedStart, Duration: Math.Max(1, mappedEnd - mappedStart));
            })
            .ToArray();
        var currentNotes = _chart.Events.Where(IsEditorPanelAnimationTrackEvent).ToHashSet();
        var existingCells = _chart.Events
            .Where(IsEditorPanelAnimationTrackEvent)
            .Select(ev => (ev.Tick, ev.Track))
            .ToHashSet();
        var undoSnapshot = CaptureEditorChartSnapshot();
        if (undoSnapshot is null)
        {
            _statusMessage = "Could not capture the current chart for Undo.";
            return;
        }

        if (!merge)
        {
            if (currentNotes.Count > 0)
                DeleteEditorEvents(currentNotes);
            existingCells.Clear();
        }

        var added = 0;
        var skipped = 0;
        var nextEventIndexByTrack = new Dictionary<int, int>();
        foreach (var sourceItem in sourceNotes)
        {
            var source = sourceItem.Event;
            var cell = (sourceItem.Tick, source.Track);
            // Keep panel-track cells unique in both modes. MERGE also protects
            // destination cells; OVERRIDE starts with an empty occupancy set.
            if (!existingCells.Add(cell))
            {
                skipped++;
                continue;
            }
            if (!nextEventIndexByTrack.TryGetValue(source.Track, out var nextEventIndex))
            {
                nextEventIndex = _chart.Tracks
                    .Where(track => track.TrackIndex == source.Track)
                    .SelectMany(track => track.Events)
                    .Select(ev => ev.EventIndex)
                    .DefaultIfEmpty(-1)
                    .Max() + 1;
            }

            var destination = GetOrCreateEditorTrack(source.Track);
            var clone = CloneEditorPanelAnimationEvent(source, nextEventIndex);
            clone.Tick = sourceItem.Tick;
            clone.Duration = sourceItem.Duration;
            if (preserveTiming)
                clone.NoteType = clone.Duration > 6 ? NoteType.SingleLong : NoteType.Single;
            InsertEditorPanelEventIntoTrack(destination, clone);
            nextEventIndexByTrack[source.Track] = nextEventIndex + 1;
            added++;
        }

        // An empty-source override is still meaningful when it clears existing
        // notes. Avoid an Undo entry only when the operation truly changes nothing.
        var changed = added > 0 || (!merge && currentNotes.Count > 0);
        if (!changed)
        {
            CloseEditorPanelAnimationBankCopyModal();
            _statusMessage = merge
                ? $"No new animation notes to merge from {GetEditorDifficultyName(sourceCode)}."
                : $"{GetEditorDifficultyName(sourceCode)} has no animation notes, and the current bank is already empty.";
            return;
        }

        if (!CommitEditorUndoSnapshot(undoSnapshot))
        {
            RestoreEditorChartSnapshot(undoSnapshot);
            _statusMessage = "Copy cancelled because the editor could not commit the change to Undo history.";
            return;
        }

        ClearEditorMultiSelection();
        _editorSelectedGridCells.Clear();
        _editorPanelsSelectedEmptyCell = null;
        _selectedEventKey = null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = false;
        _editorPanelsConnectorAwaitTarget = false;
        _editorPanelsConnectorPreviewValid = false;
        _editorPanelsConnectorClickPending = false;
        RefreshAfterEditorMutation();
        StoreActiveEditorDifficulty();
        CloseEditorPanelAnimationBankCopyModal();

        var sourceName = GetEditorDifficultyName(sourceCode);
        var timingLabel = preserveTiming ? " at preserved song times" : " at matching ticks";
        _statusMessage = merge
            ? $"Merged {added} animation note(s) from {sourceName}{timingLabel}; skipped {skipped} occupied cell(s)."
            : skipped > 0
                ? $"Replaced the animation bank with {added} note(s) from {sourceName}{timingLabel}; skipped {skipped} cue(s) that share a destination cell."
                : $"Replaced the animation bank with {added} note(s) from {sourceName}{timingLabel}.";
    }

    private void ToggleEditorPanelsView()
    {
        if (!_chartEditorMode || _chart is null)
            return;

        _editorPanelsViewEnabled = !_editorPanelsViewEnabled;
        CloseEditorPanelAnimationBankCopyModal();
        _editorMenuSection = EditorMenuSection.None;
        _editorSelectLineDragging = false;
        _editorSelectLineStartTrack = -1;
        _editorBpmInputFocused = false;
        _editorBpmInputReplaceOnNextKey = false;
        _editorBpmPlacementPending = false;
        _editorSelectedTempoEvent = null;
        _editorConnectorMode = false;
        _editorPanelsConnectorAwaitTarget = false;
        _editorPanelsConnectorPreviewValid = false;
        _editorPanelsConnectorPreviewTick = -1;
        _editorSuperFlickTool = EditorSuperFlickTool.None;
        _editorSuperFlickPlacementPending = false;
        _editorPanelUsingSharedDrag = false;
        _editorPanelsMarqueeArmed = false;
        _editorPanelsMarqueeSelecting = false;
        _editorPanelsPlacementPending = false;
        _editorPanelsPendingPlacementTrack = -1;
        _editorPanelsConnectorClickPending = false;
        _editorPanelsPendingConnectorNote = null;
        _editorPanelsPendingSelectNote = null;
        _editorPanelsHoverValid = false;
        _editorPanelsHoverTick = -1;
        _editorPanelsHoverTrack = -1;
        _hoverBeatTick = null;
        _hoverTrack = null;
        CloseEditorMetaPanel();
        _editorMetaBbCodeStripOpen = false;
        _editorMetaBbCodeStripField = null;
        _editorRectSelecting = false;
        _editorRectSelectionArmed = false;
        ClearEditorMultiSelection();
        _editorSelectedGridCells.Clear();
        _editorPanelsSelectedEmptyCell = null;
        _editorSelectReferenceLineTick = null;
        _selectedEventKey = null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = false;
        _editorPlacementEnabled = false;
        _editorAttr = 0;
        _editorNoteType = NoteType.Single;
        _editorDuration = 6;
        _editorTrack = Math.Clamp(_editorTrack, 0, 15);
        CancelEditorMetaField();
        // Panels view is always collapsed, but it must not overwrite the user's
        // preferred LANE layout. Returning to LANE restores that preference in 2D;
        // 3D remains collapsed until the user switches back to 2D.
        _compact = _editorPanelsViewEnabled
            ? true
            : (_topDownViewEnabled ? _editorPreferredCompact : true);
        _projection.Compact = _compact;
        _projection.InvalidateGeometryCaches();
        InvalidateLaneMeshCache();
        _editorHoverCacheValid = false;
        _statusMessage = _editorPanelsViewEnabled
            ? "Panels view ON. Collapsed mode is locked. Select attr 101–108 and edit tracks 17–20."
            : "Panels view OFF. Gameplay-note editing restored.";
    }

    private void ToggleEditorPanelsConnectorTool()
    {
        if (!_editorPanelsViewEnabled)
            return;
        var alreadyActive = _editorConnectorMode;
        _editorConnectorMode = !alreadyActive;
        _editorPlacementEnabled = false;
        _editorSuperFlickTool = EditorSuperFlickTool.None;
        _editorPanelsConnectorAwaitTarget = !alreadyActive &&
            GetSelectedEditorDurationSelection().Any(ev => ev.Track is >= 17 and <= 20 && ev.Attr is >= 101 and <= 108);
        _editorPanelsConnectorClickPending = false;
        _editorPanelsPendingConnectorNote = null;
        _editorPanelsPendingSelectNote = null;
        _editorPanelsPlacementPending = false;
        _editorPanelsPendingPlacementTrack = -1;
        _editorPanelsMarqueeArmed = false;
        _editorPanelsMarqueeSelecting = false;
        _editorPanelsConnectorPreviewValid = false;
        _editorPanelsHoverValid = false;
        if (alreadyActive)
        {
            _editorPanelsConnectorAwaitTarget = false;
            _statusMessage = "Panel connector tool off.";
        }
        else if (_editorPanelsConnectorAwaitTarget)
        {
            _statusMessage = "Panel connector ready. Move to any later tick and click to set the selected animation notes' duration end.";
        }
        else
        {
            _statusMessage = "Panel connector: click a source animation note, then click any later tick to set its duration end.";
        }
    }

    private void RefreshEditorPanelsConnectorAwaitTargetFromSelection()
    {
        if (!_editorConnectorMode)
            return;
        _editorPanelsConnectorAwaitTarget = GetSelectedEditorDurationSelection()
            .Any(IsEditorPanelAnimationEvent);
        _editorPanelsConnectorPreviewValid = false;
    }

    private void SelectEditorPanelAttribute(int attr)
    {
        if (!_editorPanelsViewEnabled || attr is < 101 or > 108)
            return;
        var alreadyActive = _editorPanelsSelectedAttr == attr && _editorPlacementEnabled;
        _editorPanelsSelectedAttr = attr;
        _editorAttr = _editorPanelsSelectedAttr;
        _editorPlacementEnabled = !alreadyActive;
        _editorConnectorMode = false;
        _editorPanelsConnectorAwaitTarget = false;
        _editorPanelsConnectorPreviewValid = false;
        _editorPanelsConnectorClickPending = false;
        _editorPanelsPendingConnectorNote = null;
        _editorPanelsPendingSelectNote = null;
        _editorPanelsPlacementPending = false;
        _editorPanelsPendingPlacementTrack = -1;
        _editorPanelsMarqueeArmed = false;
        _editorPanelsMarqueeSelecting = false;
        _editorNoteType = NoteType.Single;
        _editorDuration = GetDefaultEditorPanelAnimationDuration(_editorPanelsSelectedAttr);
        _editorSuperFlickTool = EditorSuperFlickTool.None;
        _editorSelectedTempoEvent = null;
        _editorMenuSection = EditorMenuSection.None;
        _statusMessage = _editorPlacementEnabled
            ? $"Panels tool: attr {_editorPanelsSelectedAttr}. Place and edit it only in tracks 17–20."
            : "Panel placement tool off. Drag on empty space to multi-select; existing panel notes can still be moved or resized.";
    }

    private bool HandleEditorPanelsMouseSelection(Vector2 point, Point pixel, double currentTick, GearState currentState,
        bool leftDown, bool leftPressed, bool rightPressed, bool touchActive, bool touchPressed, bool touchMoved,
        bool mouseMoved, bool touchInputThisFrame, bool pointerOverToolbar, int virtualWidth, int virtualHeight)
    {
        if (!_editorPanelsViewEnabled || _chart is null || _tempo is null)
            return false;

        _editorPanelsHoverValid = false;
        _editorPanelsConnectorPreviewValid = false;
        var area = GetEditorPanelsTrackAreaBounds(virtualWidth, virtualHeight);

        // SELECT is a filter submenu, not a note-selection tool. It has its own
        // cyan line gesture for choosing a horizontal track span and reference tick;
        // the orange marquee and all panel-note hit handling stay disabled.
        if (_editorMenuSection == EditorMenuSection.Select)
        {
            _editorPanelsMarqueeArmed = false;
            _editorPanelsMarqueeSelecting = false;

            if (_editorSelectLineDragging)
            {
                ContinueEditorSelectLineDrag(point, currentTick, currentState,
                    virtualWidth, virtualHeight, leftDown || touchActive, panelsView: true);
                return true;
            }

            if (pointerOverToolbar || GetEditorTimelineScrubberBounds(virtualWidth, virtualHeight).Contains(pixel))
                return false;

            if ((leftPressed || touchPressed) && area.Contains(pixel) &&
                BeginEditorSelectLineDrag(point, currentTick, currentState,
                    virtualWidth, virtualHeight, panelsView: true))
                return true;

            return true;
        }

        if (_editorMouseHoverActive && !touchInputThisFrame && !pointerOverToolbar &&
            !_editorPanelUsingSharedDrag && !_editorPanelsMarqueeSelecting && _editorPlacementEnabled &&
            !_editorConnectorMode && _editorPanelsSelectedAttr is >= 101 and <= 108 && area.Contains(pixel) &&
            TryMapEditorPanelsPointToCell(point, currentTick, currentState, virtualWidth, virtualHeight,
                out var hoverTick, out var hoverTrack))
        {
            _editorPanelsHoverValid = true;
            _editorPanelsHoverTick = hoverTick;
            _editorPanelsHoverTrack = hoverTrack;
        }

        // Connector previews follow the pointer's tick, not the track column. The
        // endpoint can now be placed on any tick, including blank space between notes.
        if (_editorMouseHoverActive && !touchInputThisFrame && !pointerOverToolbar &&
            _editorConnectorMode && _editorPanelsConnectorAwaitTarget && !_editorPanelsMarqueeSelecting)
        {
            _editorPanelsConnectorPreviewTick = GetEditorPanelsSnappedTickAtY(
                Math.Clamp(point.Y, area.Top, area.Bottom - 1), currentTick, currentState);
            _editorPanelsConnectorPreviewValid = true;
        }

        // Bank indicators remain usable in Panels view. Let the normal toolbar / bank
        // button hit testing handle them rather than swallowing them as an empty track.
        if (!_editorPanelUsingSharedDrag && !_editorPanelsMarqueeArmed && !_editorPanelsMarqueeSelecting &&
            IsEditorBankIndicatorArea(point, virtualWidth, virtualHeight))
            return false;

        if (_editorPanelUsingSharedDrag && _editorDraggedEvent is not null)
        {
            var held = _editorDragStartedByTouch ? touchActive : leftDown;
            if (held)
            {
                if (mouseMoved || touchMoved || touchPressed)
                    UpdateEditorPanelsDrag(point, currentTick, currentState, virtualWidth, virtualHeight);
            }
            else
            {
                FinishEditorDrag();
                _editorPanelUsingSharedDrag = false;
            }
            return true;
        }

        if (_editorPanelsMarqueeArmed || _editorPanelsMarqueeSelecting)
        {
            var held = leftDown || touchActive;
            var areaForMarquee = GetEditorPanelsTrackAreaBounds(virtualWidth, virtualHeight);
            _editorPanelsMarqueeCurrent = new Vector2(
                Math.Clamp(point.X, areaForMarquee.Left, Math.Max(areaForMarquee.Left, areaForMarquee.Right - 1)),
                Math.Clamp(point.Y, areaForMarquee.Top, Math.Max(areaForMarquee.Top, areaForMarquee.Bottom - 1)));

            if (_editorPanelsMarqueeArmed &&
                Vector2.DistanceSquared(_editorPanelsMarqueeStart, _editorPanelsMarqueeCurrent) >= 36f)
            {
                if (_editorPanelsPendingSelectedMoveNote is { } pendingMoveNote)
                {
                    // A drag that began on an already-selected note moves the note
                    // (or its multi-selection) even with an animation/connector tool
                    // armed. The no-drag release still follows the normal tool click.
                    var moveDurationGrip = _editorPanelsPendingSelectedMoveDurationGrip;
                    var moveStartedByTouch = _editorPanelsPendingSelectedMoveTouch;
                    var moveStartTick = _editorPanelsPendingSelectedMoveTick;
                    var moveStartTrack = _editorPanelsPendingSelectedMoveTrack;
                    var moveStartPoint = _editorPanelsMarqueeStart;
                    _editorPanelsPendingSelectedMoveNote = null;
                    _editorPanelsPendingSelectedMoveDurationGrip = false;
                    _editorPanelsPendingSelectedMoveTouch = false;
                    _editorPanelsPendingSelectedMoveTrack = -1;
                    _editorPanelsMarqueeArmed = false;
                    _editorPanelsMarqueeSelecting = false;
                    _editorPanelsPlacementPending = false;
                    _editorPanelsPendingPlacementTrack = -1;
                    _editorPanelsConnectorClickPending = false;
                    _editorPanelsPendingConnectorNote = null;
                    _editorPanelsPendingSelectNote = null;

                    SelectEditorPanelsNote(pendingMoveNote, moveDurationGrip, false,
                        true, moveStartedByTouch, moveStartPoint, currentTick, currentState,
                        moveStartTick, moveStartTrack);
                    _editorPanelUsingSharedDrag = _editorDraggedEvent is not null;
                    if (_editorPanelUsingSharedDrag)
                        UpdateEditorPanelsDrag(point, currentTick, currentState, virtualWidth, virtualHeight);
                    return true;
                }

                _editorPanelsMarqueeArmed = false;
                _editorPanelsMarqueeSelecting = true;
                _editorPanelsPlacementPending = false;
                _editorPanelsPendingPlacementTrack = -1;
                _editorPanelsConnectorClickPending = false;
                _editorPanelsPendingConnectorNote = null;
                _editorPanelsPendingSelectNote = null;
                // Gameplay selection replaces the old selection when an actual drag
                // begins. Shift is reserved for note-level multi-select, not ranges.
                ClearEditorMultiSelection();
                _editorSelectedGridCells.Clear();
                _editorPanelsSelectedEmptyCell = null;
                _editorSelectReferenceLineTick = null;
                _selectedEventKey = null;
                _selectedBeatTick = null;
                _selectedBeatTrack = null;
                _editorSelectedLinkRoot = null;
                _editorSelectedHoldEnd = false;
                _statusMessage = "Selecting animation tracks by X range and tick range…";
            }

            if (_editorPanelsMarqueeSelecting)
            {
                _editorPanelsMarqueeCurrentTick = GetEditorPanelsContinuousTickAtY(
                    _editorPanelsMarqueeCurrent.Y, currentTick, currentState);
                _editorPanelsMarqueeCurrentTrackCoord = GetEditorPanelsTrackCoordinateAtX(
                    _editorPanelsMarqueeCurrent.X, virtualWidth, virtualHeight);
            }

            if (held)
                return true;

            if (_editorPanelsMarqueeSelecting)
            {
                FinishEditorPanelsMarquee(currentTick, currentState, virtualWidth, virtualHeight);
            }
            else if (_editorPanelsConnectorClickPending)
            {
                var connectorTick = _editorPanelsPendingConnectorTick;
                var connectorNote = _editorPanelsPendingConnectorNote;
                var connectorAdditive = _editorPanelsPendingConnectorAdditive;
                _editorPanelsConnectorClickPending = false;
                _editorPanelsPendingConnectorNote = null;
                if (_editorPanelsConnectorAwaitTarget)
                {
                    HandleEditorPanelsConnectorTargetTick(connectorTick,
                        connectorNote is not null && connectorNote.Tick == connectorTick ? connectorNote : null);
                }
                else if (connectorNote is null)
                {
                    _statusMessage = "Panel connector: click a source animation note first, then click any later tick to set its duration end.";
                }
                else
                {
                    HandleEditorPanelsConnectorSourceClick(connectorNote, connectorAdditive);
                }
            }
            else if (_editorPanelsPendingSelectNote is { } pendingSelectNote)
            {
                var additive = _editorPanelsPendingSelectAdditive;
                _editorPanelsPendingSelectNote = null;
                SelectEditorPanelsNote(pendingSelectNote, false, additive,
                    false, false, point, currentTick, currentState,
                    pendingSelectNote.Tick, pendingSelectNote.Track);
            }
            else if (_editorPanelsPlacementPending && area.Contains(pixel) && !pointerOverToolbar)
            {
                var placementTick = _editorPanelsPendingPlacementTick;
                var placementTrack = _editorPanelsPendingPlacementTrack;
                _editorPanelsPlacementPending = false;
                _editorPanelsPendingPlacementTrack = -1;
                _editorPanelsMarqueeArmed = false;
                _editorSelectedGridCells.Clear();
                _editorPanelsSelectedEmptyCell = null;
                _editorSelectReferenceLineTick = null;
                _editorSelectReferenceTickOverride = null;
                _editorSelectedLinkRoot = null;
                _editorSelectedHoldEnd = false;
                AddEditorPanelNote(placementTick, placementTrack);
            }
            else if (_editorPanelsMarqueeArmed && area.Contains(pixel) &&
                     TryMapEditorPanelsPointToCell(point, currentTick, currentState, virtualWidth, virtualHeight,
                         out var emptyTick, out var emptyTrack) &&
                     FindEditorPanelsNoteAtGridCell(emptyTick, emptyTrack) is null)
            {
                // A simple click on an unoccupied animation cell is a real selection,
                // not a failed zero-width marquee. This also gives SELECT a tick/track
                // anchor when the menu is open.
                _editorSelectedGridCells.Clear();
                _editorSelectedGridCells.Add((emptyTick, emptyTrack));
                _editorPanelsSelectedEmptyCell = (emptyTick, emptyTrack);
                ClearEditorMultiSelection();
                _selectedEventKey = null;
                _selectedBeatTick = null;
                _selectedBeatTrack = null;
                _editorSelectedLinkRoot = null;
                _editorSelectedHoldEnd = false;
                _editorSelectReferenceTickOverride = null;
                _editorSelectReferenceLineTick = _editorMenuSection == EditorMenuSection.Select ? emptyTick : null;
                _statusMessage = $"Selected empty panel cell: tick {emptyTick}, track {emptyTrack}.";
            }
            _editorPanelsMarqueeArmed = false;
            _editorPanelsMarqueeSelecting = false;
            _editorPanelsPlacementPending = false;
            _editorPanelsPendingPlacementTrack = -1;
            _editorPanelsPendingSelectedMoveNote = null;
            _editorPanelsPendingSelectedMoveDurationGrip = false;
            _editorPanelsPendingSelectedMoveTouch = false;
            _editorPanelsPendingSelectedMoveTrack = -1;
            return true;
        }

        // Preserve the common timeline scrubber and actual toolbar controls.
        // The toolbar panel includes blank padding; that padding is valid canvas
        // for starting a marquee, but real controls keep their normal click action.
        if (GetEditorTimelineScrubberBounds(virtualWidth, virtualHeight).Contains(pixel))
            return false;
        if (pointerOverToolbar && (leftPressed || touchPressed))
        {
            var luaUiActive = _chartEditorInterfaceRuntime.IsLoaded &&
                              _chartEditorInterfaceRuntime.LastError is null;
            if (!luaUiActive && TryHandleChartEditorToolbarClick(point, virtualWidth, virtualHeight))
                return true;
            if (TryHandleEditorBankIndicatorClick(point, virtualWidth, virtualHeight))
                return true;
        }
        else if (pointerOverToolbar)
        {
            return false;
        }

        var shift = _editorConnectorMode
            ? KeybindSettings.IsModifierBindingDown("editor_connect_modifier")
            : KeybindSettings.IsDown("editor_connect_modifier");
        if (!area.Contains(pixel))
        {
            if (leftPressed || touchPressed)
            {
                BeginEditorPanelsMarquee(point, currentTick, currentState, virtualWidth, virtualHeight);
                if (_editorConnectorMode && _editorPanelsConnectorAwaitTarget)
                {
                    _editorPanelsConnectorClickPending = true;
                    _editorPanelsPendingConnectorTick = GetEditorPanelsSnappedTickAtY(
                        Math.Clamp(point.Y, area.Top, area.Bottom - 1), currentTick, currentState);
                    _editorPanelsPendingConnectorNote = null;
                    _editorPanelsPendingConnectorAdditive = shift;
                }
                return true;
            }
            return true; // Panels mode must never fall through to gameplay-note placement.
        }

        if (rightPressed)
        {
            _editorPanelsConnectorAwaitTarget = false;
            _editorPanelsConnectorPreviewValid = false;
            _editorPanelsPlacementPending = false;
            _editorPanelsPendingPlacementTrack = -1;
            _editorDurationInputValuePending = false;
            ClearEditorMultiSelection();
            _editorSelectedGridCells.Clear();
            _editorPanelsSelectedEmptyCell = null;
            _editorSelectReferenceLineTick = null;
            _selectedEventKey = null;
            _selectedBeatTick = null;
            _selectedBeatTrack = null;
            _editorSelectedHoldEnd = false;
            _statusMessage = "Panel-note selection cleared.";
            return true;
        }
        if (!(leftPressed || touchPressed))
            return true;

        if (!TryMapEditorPanelsPointToCell(point, currentTick, currentState, virtualWidth, virtualHeight,
                out var snappedTick, out var trackIndex))
            return true;

        var selectedNote = FindEditorPanelsNoteAtPoint(point, currentTick, currentState,
            virtualWidth, virtualHeight, out var durationGrip, out var noteHead);

        // A note that is already selected is an explicit drag target, even while
        // another animation attribute or the connector tool is armed. Do not route
        // this gesture into the tools' deferred placement/connector click paths:
        // selected notes (and the selected set) must remain directly movable.
        // Keep the multi-select modifier's click-to-toggle behavior intact.
        var selectedNoteIsAlreadySelected = selectedNote is not null &&
            (_editorMultiSelectedEvents.Contains(selectedNote) ||
             (_selectedEventKey.HasValue && KeyOf(selectedNote) == _selectedEventKey.Value));
        if (selectedNoteIsAlreadySelected && !shift && (_editorPlacementEnabled || _editorConnectorMode))
        {
            BeginEditorPanelsMarquee(point, currentTick, currentState, virtualWidth, virtualHeight);
            _editorPanelsPendingSelectedMoveNote = selectedNote;
            _editorPanelsPendingSelectedMoveDurationGrip = durationGrip;
            _editorPanelsPendingSelectedMoveTouch = touchPressed;
            _editorPanelsPendingSelectedMoveTick = snappedTick;
            _editorPanelsPendingSelectedMoveTrack = trackIndex;

            if (_editorConnectorMode)
            {
                _editorSelectedGridCells.Clear();
                _editorPanelsSelectedEmptyCell = null;
                _editorSelectReferenceLineTick = null;
                _editorSelectReferenceTickOverride = null;
                _editorDurationInputValuePending = false;
                _editorPanelsConnectorClickPending = true;
                _editorPanelsPendingConnectorTick = snappedTick;
                _editorPanelsPendingConnectorNote = selectedNote;
                _editorPanelsPendingConnectorAdditive = false;
                _statusMessage = "Click to use the panel connector, or drag to move the selected animation notes.";
            }
            else if (noteHead)
            {
                _editorDurationInputValuePending = false;
                _editorPanelsPendingSelectNote = selectedNote;
                _editorPanelsPendingSelectAdditive = false;
                _statusMessage = "Click the selected note head to keep it selected, or drag to move the selection.";
            }
            else
            {
                _editorDurationInputValuePending = false;
                _editorPanelsPlacementPending = true;
                _editorPanelsPendingPlacementTick = snappedTick;
                _editorPanelsPendingPlacementTrack = trackIndex;
                _statusMessage = "Click to place the armed animation note, or drag to move the selected note.";
            }
            return true;
        }

        if (_editorConnectorMode && shift && selectedNote is not null)
        {
            // The connector modifier doubles as the panel multi-select modifier:
            // when it is held over an existing animation cue, selection wins over
            // choosing that cue as a duration endpoint/source.
            BeginEditorPanelsMarquee(point, currentTick, currentState, virtualWidth, virtualHeight);
            _editorPanelsPendingSelectNote = selectedNote;
            _editorPanelsPendingSelectAdditive = true;
            _statusMessage = "Shift-click selects animation notes while the connector is active; release Shift to set a duration endpoint.";
            return true;
        }

        if (selectedNoteIsAlreadySelected && !shift)
        {
            SelectEditorPanelsNote(selectedNote!, durationGrip, false,
                true, touchPressed, point, currentTick, currentState, snappedTick, trackIndex);
            return true;
        }

        if (_editorConnectorMode)
        {
            // Connector clicks are deferred until release. A short click keeps the
            // normal source/endpoint behavior, while a drag becomes a marquee range
            // even when the connector tool is active.
            _editorSelectedGridCells.Clear();
            _editorPanelsSelectedEmptyCell = null;
            _editorSelectReferenceLineTick = null;
            _editorSelectReferenceTickOverride = null;
            _editorDurationInputValuePending = false;
            BeginEditorPanelsMarquee(point, currentTick, currentState, virtualWidth, virtualHeight);
            _editorPanelsConnectorClickPending = true;
            _editorPanelsPendingConnectorTick = snappedTick;
            _editorPanelsPendingConnectorNote = selectedNote;
            _editorPanelsPendingConnectorAdditive = shift;
            _statusMessage = "Click to use the panel connector, or drag to select animation notes.";
            return true;
        }

        // With an animation tool armed, a note-head click still selects the note,
        // but the gesture is deferred so dragging from the head can become a
        // marquee selection instead of being captured as a note move.
        if (_editorPlacementEnabled && _editorPanelsSelectedAttr is >= 101 and <= 108 &&
            selectedNote is not null && noteHead)
        {
            _editorDurationInputValuePending = false;
            BeginEditorPanelsMarquee(point, currentTick, currentState, virtualWidth, virtualHeight);
            _editorPanelsPendingSelectNote = selectedNote;
            _editorPanelsPendingSelectAdditive = shift;
            _statusMessage = "Click the note head to select it, or drag to select animation notes.";
            return true;
        }

        // An armed animation tool reserves an existing note's body and duration
        // endpoint for placement. Dragging from either surface still becomes a
        // marquee selection; only a short click commits placement.
        if (_editorPlacementEnabled && _editorPanelsSelectedAttr is >= 101 and <= 108 &&
            selectedNote is not null && !noteHead)
        {
            // A body/end click places the armed animation note, but defer that
            // action until release so the same pointer-down can become a marquee
            // drag. Note heads intentionally bypass this path and remain selectable.
            _editorDurationInputValuePending = false;
            BeginEditorPanelsMarquee(point, currentTick, currentState, virtualWidth, virtualHeight);
            _editorPanelsPlacementPending = true;
            _editorPanelsPendingPlacementTick = snappedTick;
            _editorPanelsPendingPlacementTrack = trackIndex;
            _statusMessage = "Click to place the armed animation note, or drag to select animation notes.";
            return true;
        }

        if (selectedNote is not null)
        {
            SelectEditorPanelsNote(selectedNote, durationGrip, shift,
                true, touchPressed, point, currentTick, currentState, snappedTick, trackIndex);
            return true;
        }

        _editorDurationInputValuePending = false;
        BeginEditorPanelsMarquee(point, currentTick, currentState, virtualWidth, virtualHeight);
        if (_editorPlacementEnabled && _editorPanelsSelectedAttr is >= 101 and <= 108)
        {
            // Defer the click placement until release. If the pointer moves far
            // enough first, the same gesture becomes a marquee selection instead.
            _editorPanelsPlacementPending = true;
            _editorPanelsPendingPlacementTick = snappedTick;
            _editorPanelsPendingPlacementTrack = trackIndex;
            _statusMessage = "Click to place the armed animation note, or drag to select animation notes.";
        }
        return true;
    }

    private void SelectEditorPanelsNote(ChartEvent selectedNote, bool durationGrip, bool shift,
        bool beginDrag, bool touchPressed, Vector2 point, double currentTick, GearState currentState,
        int snappedTick, int trackIndex)
    {
        _editorSelectedGridCells.Clear();
        _editorPanelsSelectedEmptyCell = null;
        _editorSelectReferenceLineTick = _editorMenuSection == EditorMenuSection.Select ? selectedNote.Tick : null;
        _editorSelectReferenceTickOverride = null;
        _editorDurationInputValuePending = false;
        var selectedKey = KeyOf(selectedNote);
        if (durationGrip)
        {
            // A duration endpoint is an independent edit target. Do not retain a
            // multi-selection behind it; only this note's duration is being edited.
            ClearEditorMultiSelection();
        }
        else if (shift)
        {
            // Match gameplay multi-select behavior: when the modifier is pressed
            // for the first time, promote the note that was already selected on its
            // own into the multi-selection before toggling the newly clicked note.
            // Only carry it forward when it is an animation note in this view; a
            // stale gameplay selection must never leak into the panel selection.
            if (_editorMultiSelectedEvents.Count == 0 && _selectedEventKey.HasValue && _chart is not null)
            {
                var previouslySelectedPanelNote = _chart.Events.FirstOrDefault(ev =>
                    IsEditorPanelAnimationEvent(ev) && KeyOf(ev) == _selectedEventKey.Value);
                if (previouslySelectedPanelNote is not null)
                    AddEditorMultiSelectedEvent(previouslySelectedPanelNote);
            }

            if (_editorMultiSelectedEvents.Contains(selectedNote))
            {
                RemoveEditorMultiSelectedEvent(selectedNote);
                _selectedEventKey = _editorMultiSelectedEvents.Count > 0
                    ? KeyOf(_editorMultiSelectedEvents.First())
                    : null;
                RefreshEditorPanelsConnectorAwaitTargetFromSelection();
                _statusMessage = _editorConnectorMode && _editorPanelsConnectorAwaitTarget
                    ? "Panel note removed from selection; connector remains ready for the selected notes."
                    : "Panel note removed from multi-selection.";
                return;
            }
            AddEditorMultiSelectedEvent(selectedNote);
        }
        else if (!(_editorMultiSelectedEvents.Count > 1 && _editorMultiSelectedEvents.Contains(selectedNote)))
        {
            ClearEditorMultiSelection();
        }

        _selectedEventKey = selectedKey;
        _selectedBeatTick = null;
        _selectedBeatTrack = selectedNote.Track;
        _editorTrack = selectedNote.Track;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = durationGrip;
        RefreshEditorPanelsConnectorAwaitTargetFromSelection();
        _statusMessage = durationGrip
            ? $"Selected panel note attr {selectedNote.Attr}; drag its duration handle to resize."
            : beginDrag
                ? $"Selected panel note attr {selectedNote.Attr}: tick {selectedNote.Tick}, track {selectedNote.Track}. Drag to move."
                : $"Selected panel note attr {selectedNote.Attr}: tick {selectedNote.Tick}, track {selectedNote.Track}.";
        if (beginDrag && IsEditorDraggableNote(selectedNote))
        {
            BeginEditorDrag(selectedNote, durationGrip, touchPressed, point, currentTick, currentState);
            _editorPanelUsingSharedDrag = true;
            _editorPanelDragStartPointerTrack = trackIndex;
            _editorPanelDragTickOffset = selectedNote.Tick - snappedTick;
            _editorPanelDragEndTickOffset = selectedNote.EndTick - snappedTick;
            if (_editorDragIsMultiSelection)
            {
                _editorMultiDragAnchorTick = snappedTick;
                _editorMultiDragAnchorTrack = trackIndex;
                // Force the first update through even if the pointer remains
                // in its initial snap cell, so any existing off-grid notes are
                // corrected to the actual grid when dragging starts.
                _editorMultiDragLastTickDelta = int.MinValue;
                _editorMultiDragLastTrackDelta = int.MinValue;
            }
        }
    }

    private void BeginEditorPanelsMarquee(Vector2 point, double currentTick, GearState currentState,
        int virtualWidth, int virtualHeight)
    {
        _editorPanelsPendingSelectedMoveNote = null;
        _editorPanelsPendingSelectedMoveDurationGrip = false;
        _editorPanelsPendingSelectedMoveTouch = false;
        _editorPanelsPendingSelectedMoveTrack = -1;
        _editorPanelsPlacementPending = false;
        _editorPanelsPendingPlacementTrack = -1;
        _editorPanelsConnectorClickPending = false;
        _editorPanelsPendingConnectorNote = null;
        _editorPanelsPendingSelectNote = null;
        _editorPanelsMarqueeArmed = true;
        _editorPanelsMarqueeSelecting = false;
        var area = GetEditorPanelsTrackAreaBounds(virtualWidth, virtualHeight);
        var clampedPoint = new Vector2(
            Math.Clamp(point.X, area.Left, Math.Max(area.Left, area.Right - 1)),
            Math.Clamp(point.Y, area.Top, Math.Max(area.Top, area.Bottom - 1)));
        _editorPanelsMarqueeStart = clampedPoint;
        _editorPanelsMarqueeCurrent = clampedPoint;
        _editorPanelsMarqueeStartTick = GetEditorPanelsContinuousTickAtY(clampedPoint.Y, currentTick, currentState);
        _editorPanelsMarqueeCurrentTick = _editorPanelsMarqueeStartTick;
        _editorPanelsMarqueeStartTrackCoord = GetEditorPanelsTrackCoordinateAtX(clampedPoint.X, virtualWidth, virtualHeight);
        _editorPanelsMarqueeCurrentTrackCoord = _editorPanelsMarqueeStartTrackCoord;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _statusMessage = "Drag across animation tracks to preview the X/tick selection range.";
    }

    private ChartEvent? FindEditorPanelsNoteAtGridCell(int tick, int track)
    {
        if (_chart is null || track is < 17 or > 20)
            return null;
        var source = _chart.FindTrack(track)?.Events;
        if (source is null)
            return null;

        ChartEvent? exact = null;
        ChartEvent? covering = null;
        foreach (var ev in source)
        {
            if (ev.Tick > tick)
                break;
            if (!IsEditorPanelAnimationEvent(ev))
                continue;
            if (tick > ev.EndTick)
                continue;
            if (ev.Tick == tick)
            {
                if (exact is null || ev.EventIndex < exact.EventIndex)
                    exact = ev;
            }
            else if (covering is null || ev.Tick < covering.Tick ||
                     (ev.Tick == covering.Tick && ev.EventIndex < covering.EventIndex))
            {
                covering = ev;
            }
        }
        return exact ?? covering;
    }

    // Placement only conflicts with another animation cue that starts at the
    // exact same cell. A cue's duration body is still a valid location for a new
    // animation event; selection hit-testing continues to use the full duration.
    private ChartEvent? FindEditorPanelsNoteStartingAtGridCell(int tick, int track)
    {
        if (_chart is null || track is < 17 or > 20)
            return null;
        return _editorPanelEventsByCell.TryGetValue((tick, track), out var ev) ? ev : null;
    }

    private void HandleEditorPanelsConnectorSourceClick(ChartEvent clicked, bool additive)
    {
        if (_chart is null || clicked.Kind != "Note" || clicked.RawType != 1 ||
            clicked.Track is < 17 or > 20 || clicked.Attr is < 101 or > 108)
        {
            _statusMessage = "Panel connector only works with animation notes on tracks 17–20.";
            return;
        }

        if (!additive)
            ClearEditorMultiSelection();
        if (!_editorMultiSelectedEvents.Contains(clicked))
            AddEditorMultiSelectedEvent(clicked);
        _selectedEventKey = KeyOf(clicked);
        _selectedBeatTick = null;
        _selectedBeatTrack = clicked.Track;
        _editorTrack = clicked.Track;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = false;
        _editorPanelsConnectorAwaitTarget = true;
        _editorPanelsConnectorPreviewValid = false;
        _statusMessage = $"Panel connector source: tick {clicked.Tick}, track {clicked.Track}. Move to any later tick and click to set the duration end.";
    }

    private void HandleEditorPanelsConnectorTargetTick(int targetTick, ChartEvent? clickedTargetNote)
    {
        if (_chart is null)
            return;

        var selectedSources = GetSelectedEditorDurationSelection()
            .Where(ev => ev.Kind == "Note" && ev.RawType == 1 &&
                        ev.Track is >= 17 and <= 20 && ev.Attr is >= 101 and <= 108)
            .Distinct()
            .OrderBy(ev => ev.Tick)
            .ThenBy(ev => ev.Track)
            .ThenBy(ev => ev.EventIndex)
            .ToList();

        if (selectedSources.Count == 0)
        {
            _editorPanelsConnectorAwaitTarget = false;
            _editorPanelsConnectorPreviewValid = false;
            _statusMessage = "Panel connector has no selected animation-note source. Click a source note first.";
            return;
        }

        // The requested endpoint is a chart tick, not a destination note. Apply the
        // same endpoint tick to every selected source that starts before it.
        var changes = new List<(ChartEvent Event, int Duration, NoteType Type)>();
        var tooLong = false;
        foreach (var ev in selectedSources.Where(ev => ev.Tick < targetTick))
        {
            var durationLong = (long)targetTick - ev.Tick;
            if (durationLong is < 1 or > 65535)
            {
                tooLong = true;
                continue;
            }
            var duration = (int)durationLong;
            var noteType = duration > 6 ? NoteType.SingleLong : NoteType.Single;
            if (ev.Duration != duration || ev.NoteType != noteType)
                changes.Add((ev, duration, noteType));
        }

        if (!selectedSources.Any(ev => ev.Tick < targetTick))
        {
            _statusMessage = "Choose a tick later than the selected source note(s). Their current durations were kept.";
            return;
        }

        if (changes.Count > 0)
        {
            var undoSnapshot = CaptureEditorChartSnapshot();
            foreach (var change in changes)
            {
                change.Event.Duration = change.Duration;
                change.Event.NoteType = change.Type;
                change.Event.LinePair = -1;
            }
            CommitEditorUndoSnapshot(undoSnapshot);
            RefreshAfterEditorMutation();
            _editorHoverCacheValid = false;
        }

        // If the chosen endpoint is also the start of another animation note,
        // make that note the next source (the familiar click-note-to-note workflow).
        // A free tick has no next note, so keep the current selection ready for another
        // endpoint adjustment instead of turning off the connector tool.
        if (clickedTargetNote is not null && clickedTargetNote.Tick == targetTick &&
            clickedTargetNote.Kind == "Note" && clickedTargetNote.RawType == 1 &&
            clickedTargetNote.Track is >= 17 and <= 20 && clickedTargetNote.Attr is >= 101 and <= 108)
        {
            ClearEditorMultiSelection();
            AddEditorMultiSelectedEvent(clickedTargetNote);
            _selectedEventKey = KeyOf(clickedTargetNote);
            _selectedBeatTick = null;
            _selectedBeatTrack = clickedTargetNote.Track;
            _editorTrack = clickedTargetNote.Track;
        }

        _editorSelectedHoldEnd = false;
        _editorSelectedLinkRoot = null;
        _editorPanelsConnectorAwaitTarget = true;
        _editorPanelsConnectorPreviewValid = false;
        _statusMessage = changes.Count > 0
            ? $"Set the duration endpoint to tick {targetTick} for {changes.Count} animation note(s)." +
              (tooLong ? " Some notes exceeded the 65535-tick limit and were skipped." : "") +
              " Click another tick to adjust it, or a note start to continue chaining."
            : $"The selected animation note(s) already end at tick {targetTick}, or none could be changed." +
              (tooLong ? " Some notes exceeded the 65535-tick limit and were skipped." : "");
    }

    private void ReplaceSelectedEditorPanelNotes()
    {
        if (!_chartEditorMode || _chart is null)
        {
            _statusMessage = "Open a chart in the Chart Editor before replacing animation notes.";
            return;
        }
        if (_editorConnectorMode)
        {
            _statusMessage = "Choose an animation attribute before replacing. The connector tool cannot replace notes.";
            return;
        }
        if (!_editorPlacementEnabled || _editorPanelsSelectedAttr is < 101 or > 108)
        {
            _statusMessage = "Arm an animation attribute (101–108), select one or more animation notes, then press REPLACE SELECTION.";
            return;
        }

        var selected = GetSelectedEditorDurationSelection()
            .Where(IsEditorPanelAnimationEvent)
            .Distinct()
            .OrderBy(ev => ev.Tick)
            .ThenBy(ev => ev.Track)
            .ThenBy(ev => ev.EventIndex)
            .ToList();
        if (selected.Count == 0)
        {
            _statusMessage = "Select one or more animation notes, arm an attribute, then press REPLACE SELECTION.";
            return;
        }

        var selectedSet = selected.ToHashSet();
        var duplicateTarget = selected
            .GroupBy(ev => (ev.Tick, ev.Track))
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateTarget is not null)
        {
            _statusMessage = $"Cannot replace animation notes: multiple selected notes occupy tick {duplicateTarget.Key.Tick}, track {duplicateTarget.Key.Track}.";
            return;
        }

        foreach (var original in selected)
        {
            var conflict = _chart.Events.FirstOrDefault(ev => !selectedSet.Contains(ev) &&
                ev.Kind == "Note" && ev.RawType == 1 && ev.Tick == original.Tick && ev.Track == original.Track);
            if (conflict is not null)
            {
                _statusMessage = $"Cannot replace animation note: tick {original.Tick}, track {original.Track} is already occupied by another note.";
                return;
            }
        }

        var selectedAnchor = _selectedEventKey.HasValue
            ? selected.FirstOrDefault(ev => KeyOf(ev) == _selectedEventKey.Value)
            : null;
        var undoSnapshot = CaptureEditorChartSnapshot();
        _ = DeleteEditorEvents(selectedSet);

        var replacements = new Dictionary<ChartEvent, ChartEvent>();
        foreach (var original in selected)
        {
            var track = _chart.FindTrack(original.Track);
            if (track is null)
            {
                track = new ChartTrack { TrackIndex = original.Track };
                _chart.Tracks.Add(track);
            }

            var duration = original.Duration;
            var replacement = new ChartEvent
            {
                Tick = original.Tick,
                Track = original.Track,
                Attr = _editorPanelsSelectedAttr,
                RawType = 1,
                TypeIndex = -1,
                Duration = duration,
                NoteType = duration > 6 ? NoteType.SingleLong : NoteType.Single,
                EventIndex = track.Events.Select(ev => ev.EventIndex).DefaultIfEmpty(-1).Max() + 1,
                LinePair = -1,
                TwinPairId = original.TwinPairId,
                LoopReconstructed = original.LoopReconstructed,
                LoopPhase = original.LoopPhase,
                Kind = "Note",
                Value = original.Value,
                Instrument = original.Instrument,
                Velocity = original.Velocity,
                Pan = original.Pan,
                NoteGroupId = original.NoteGroupId,
                NoteGroupInstanceId = original.NoteGroupInstanceId,
                NoteGroupMemberId = original.NoteGroupMemberId
            };
            track.Events.Add(replacement);
            replacements[original] = replacement;
        }

        CommitEditorUndoSnapshot(undoSnapshot);
        RefreshAfterEditorMutation();
        ClearEditorMultiSelection();
        foreach (var replacement in replacements.Values)
            AddEditorMultiSelectedEvent(replacement);
        var anchor = selectedAnchor is not null && replacements.TryGetValue(selectedAnchor, out var anchoredReplacement)
            ? anchoredReplacement
            : replacements.Values.First();
        _selectedEventKey = KeyOf(anchor);
        _selectedBeatTick = null;
        _selectedBeatTrack = anchor.Track;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = false;
        _editorSelectedGridCells.Clear();
        _editorPanelsSelectedEmptyCell = null;
        _editorTrack = anchor.Track;
        _statusMessage = $"Replaced {replacements.Count} selected animation note(s) with attr {_editorPanelsSelectedAttr}; original durations preserved.";
    }

    private void AddEditorPanelNote(int tick, int trackIndex)
    {
        if (!_chartEditorMode || !_editorPanelsViewEnabled || _chart is null || trackIndex is < 17 or > 20 ||
            _editorPanelsSelectedAttr is < 101 or > 108)
            return;

        var occupied = FindEditorPanelsNoteStartingAtGridCell(tick, trackIndex) is not null;
        if (occupied)
        {
            _statusMessage = "A panel note already exists at that track and tick.";
            return;
        }

        var track = _chart.FindTrack(trackIndex);
        var trackAlreadyExisted = track is not null;
        if (track is null)
        {
            track = new ChartTrack { TrackIndex = trackIndex };
            var insertAt = _chart.Tracks.FindIndex(candidate => candidate.TrackIndex > trackIndex);
            if (insertAt < 0) _chart.Tracks.Add(track);
            else _chart.Tracks.Insert(insertAt, track);
        }
        var duration = Math.Max(6, _editorDuration);
        if (!_editorPanelsNextEventIndexByTrack.TryGetValue(trackIndex, out var nextEventIndex))
        {
            nextEventIndex = track.Events.Select(item => item.EventIndex).DefaultIfEmpty(-1).Max() + 1;
        }
        var ev = new ChartEvent
        {
            Tick = tick,
            Track = trackIndex,
            Attr = _editorPanelsSelectedAttr,
            RawType = 1,
            TypeIndex = -1,
            Duration = duration,
            NoteType = duration > 6 ? NoteType.SingleLong : NoteType.Single,
            EventIndex = nextEventIndex,
            LinePair = -1,
            Kind = "Note",
            Instrument = 0,
            Velocity = 127,
            Pan = 64
        };
        var undoSnapshot = CaptureEditorPanelEventSnapshot(
            trackIndex, track, ev, trackAlreadyExisted, eventPresent: false);
        InsertEditorPanelEventIntoTrack(track, ev);
        // The writer serializes from sorted Track.Events, not from this flattened
        // lookup list. Appending avoids shifting every gameplay event in a large
        // chart for each panel-note placement; FinalizeEvents rebuilds the sorted
        // flattened list on save/load and on full editor refreshes.
        _chart.Events.Add(ev);
        _editorPanelsNextEventIndexByTrack[trackIndex] = nextEventIndex + 1;
        _editorPanelEventsByKey[KeyOf(ev)] = ev;
        _editorPanelEventsByCell[(tick, trackIndex)] = ev;
        CommitEditorPanelEventUndoSnapshot(undoSnapshot);
        RefreshAfterEditorPanelAnimationNoteAdded(ev);
        _selectedEventKey = KeyOf(ev);
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorTrack = trackIndex;
        ClearEditorMultiSelection();
        _editorSelectedHoldEnd = false;
        _statusMessage = $"Added panel animation attr {ev.Attr} at tick {tick}, track {trackIndex}.";
    }

    private static void InsertEditorPanelEventIntoTrack(ChartTrack track, ChartEvent ev)
    {
        var low = 0;
        var high = track.Events.Count;
        while (low < high)
        {
            var mid = low + ((high - low) >> 1);
            var candidate = track.Events[mid];
            var compare = candidate.Tick.CompareTo(ev.Tick);
            if (compare == 0)
                compare = candidate.EventIndex.CompareTo(ev.EventIndex);
            if (compare <= 0) low = mid + 1;
            else high = mid;
        }
        track.Events.Insert(low, ev);
    }

    private void RefreshAfterEditorPanelAnimationNoteAdded(ChartEvent ev)
    {
        if (_tempo is null)
            return;

        // Animation notes are auxiliary panel data and are intentionally absent
        // from the gameplay render/link/score caches. Updating those chart-wide
        // structures for every panel click caused a visible pause on large charts.
        // Keep the dedicated lookup and Lua panel-track tables current instead.
        _editorDiagnosticsDirty = true;
        // Panel notes carry no gameplay group/link membership, so do not dirty the
        // gameplay selection/group caches as a side effect of every placement.
        _skinRuntime.AddPanelTrackEvent(ev, _tempo);
        _pauseSkinRuntime.AddPanelTrackEvent(ev, _tempo);
        _resultSkinRuntime.AddPanelTrackEvent(ev, _tempo);
    }

    private void UpdateEditorPanelsDrag(Vector2 point, double currentTick, GearState currentState,
        int virtualWidth, int virtualHeight)
    {
        if (_chart is null || _editorDraggedEvent is null)
            return;
        if (!TryMapEditorPanelsPointToCell(point, currentTick, currentState, virtualWidth, virtualHeight,
                out var snappedTick, out var snappedTrack))
        {
            // Keep the drag constrained to tracks 17-20 while the pointer leaves the
            // small track overlay, rather than allowing the note to escape its track family.
            var area = GetEditorPanelsTrackAreaBounds(virtualWidth, virtualHeight);
            snappedTrack = GetEditorPanelsTrackAtX(Math.Clamp(point.X, area.Left, area.Right - 1), virtualWidth, virtualHeight);
            snappedTick = GetEditorPanelsSnappedTickAtY(Math.Clamp(point.Y, area.Top, area.Bottom - 1), currentTick, currentState);
        }

        var ev = _editorDraggedEvent;
        if (_editorDragIsMultiSelection)
        {
            if (_editorMultiDragItems.Count == 0)
                return;
            var minTick = _editorMultiDragItems.Min(item => item.Tick);
            var minTrack = _editorMultiDragItems.Min(item => item.Track);
            var maxTrack = _editorMultiDragItems.Max(item => item.Track);
            var tickDelta = Math.Max(-minTick, snappedTick - _editorMultiDragAnchorTick);
            var trackDelta = Math.Clamp(snappedTrack - _editorMultiDragAnchorTrack, 17 - minTrack, 20 - maxTrack);
            if (tickDelta == _editorMultiDragLastTickDelta && trackDelta == _editorMultiDragLastTrackDelta)
                return;

            var moving = _editorMultiDragItems.Select(item => item.Event).ToHashSet();
            foreach (var item in _editorMultiDragItems)
            {
                // Apply the movement relative to each original note, then snap
                // each final start tick. Moving an already-offset note must not
                // carry its off-grid remainder along with it.
                item.Event.Tick = SnapPanelTick(item.Tick + tickDelta);
                item.Event.Track = item.Track + trackDelta;
                item.Event.Duration = item.Duration;
                item.Event.EventIndex = item.EventIndex;
            }
            if (trackDelta != 0)
            {
                foreach (var group in _editorMultiDragItems.GroupBy(item => item.Track + trackDelta))
                {
                    var destination = _chart.FindTrack(group.Key);
                    var nextIndex = (destination?.Events.Where(candidate => !moving.Contains(candidate))
                        .Select(candidate => candidate.EventIndex).DefaultIfEmpty(-1).Max() ?? -1) + 1;
                    foreach (var item in group.OrderBy(item => item.Tick).ThenBy(item => item.EventIndex))
                        item.Event.EventIndex = nextIndex++;
                }
            }
            _editorMultiDragLastTickDelta = tickDelta;
            _editorMultiDragLastTrackDelta = trackDelta;
            _editorDragChanged = _editorMultiDragItems.Any(item =>
                item.Event.Tick != item.Tick || item.Event.Track != item.Track);
            _statusMessage = _editorDragChanged
                ? $"Moving {_editorMultiDragItems.Count} panel notes: tick offset {tickDelta:+#;-#;0}, track offset {trackDelta:+#;-#;0}."
                : $"Selected {_editorMultiDragItems.Count} panel notes.";
            _selectedEventKey = KeyOf(ev);
        }
        else if (_editorDragIsHoldEnd)
        {
            // The end is an absolute grid target, not a relative offset from its
            // previous (possibly off-grid) tick. Keep a six-tick minimum while
            // ensuring the chosen endpoint still lands on a snap line.
            var targetEnd = SnapPanelTick(snappedTick + _editorPanelDragEndTickOffset);
            targetEnd = Math.Max(targetEnd, SnapPanelTickAtOrAfter(ev.Tick + 5));
            ev.Duration = Math.Max(7, targetEnd - ev.Tick);
            ev.NoteType = ev.Duration > 6 ? NoteType.SingleLong : NoteType.Single;
            ev.LinePair = -1;
            _editorDragChanged = ev.Duration != _editorDragOriginalDuration;
            _statusMessage = $"Resizing panel attr {ev.Attr}: tick {ev.Tick} to {ev.EndTick}.";
        }
        else
        {
            // Snap the resulting note start itself, rather than preserving any
            // off-grid remainder from the note's original placement.
            var newTick = SnapPanelTick(snappedTick + _editorPanelDragTickOffset);
            var newTrack = Math.Clamp(snappedTrack + (_editorDragOriginalTrack - _editorPanelDragStartPointerTrack), 17, 20);
            var nextIndex = ev.EventIndex;
            if (newTrack == _editorDragOriginalTrack)
            {
                nextIndex = _editorDragOriginalEventIndex;
            }
            else if (newTrack != ev.Track)
            {
                var destination = _chart.FindTrack(newTrack);
                nextIndex = (destination?.Events.Where(candidate => !ReferenceEquals(candidate, ev))
                    .Select(candidate => candidate.EventIndex).DefaultIfEmpty(-1).Max() ?? -1) + 1;
            }
            ev.Tick = newTick;
            ev.Track = newTrack;
            ev.EventIndex = nextIndex;
            _editorDragChanged = ev.Tick != _editorDragOriginalTick || ev.Track != _editorDragOriginalTrack;
            _statusMessage = $"Moving panel attr {ev.Attr}: tick {ev.Tick}, track {ev.Track}.";
            _selectedEventKey = KeyOf(ev);
        }

        _editorTrack = ev.Track;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorHoverCacheValid = false;
        RebuildRenderEventCache();
    }

    private int[] GetEditorPanelsDragSelectTracks(bool xSelected, int virtualWidth, int virtualHeight)
    {
        if (!xSelected)
            return Enumerable.Range(17, 4).ToArray();

        var low = Math.Min(_editorPanelsMarqueeStartTrackCoord, _editorPanelsMarqueeCurrentTrackCoord) - 0.0001f;
        var high = Math.Max(_editorPanelsMarqueeStartTrackCoord, _editorPanelsMarqueeCurrentTrackCoord) + 0.0001f;
        var tracks = Enumerable.Range(17, 4)
            .Where(track => track + 0.5f >= low && track + 0.5f <= high)
            .ToList();
        if (tracks.Count == 0)
        {
            var startTrack = GetEditorPanelsTrackAtX(
                _editorPanelsMarqueeStart.X, virtualWidth, virtualHeight);
            if (startTrack is >= 17 and <= 20)
                tracks.Add(startTrack);
        }
        return tracks.ToArray();
    }

    private bool FinishEditorPanelsDragSelectShortcut(GearState currentState,
        int virtualWidth, int virtualHeight)
    {
        var shortcutState = GetEditorDragSelectShortcutState();
        if (!shortcutState.XSelected && !shortcutState.DirectionalY)
            return false;

        var referenceTick = (int)Math.Clamp(
            Math.Round(_editorPanelsMarqueeStartTick, MidpointRounding.AwayFromZero), 0.0, int.MaxValue);
        var verticalDelta = _editorPanelsMarqueeCurrent.Y - _editorPanelsMarqueeStart.Y;
        var yMode = !shortcutState.DirectionalY || Math.Abs(verticalDelta) < 0.5f
            ? EditorSelectYMode.All
            : verticalDelta > 0f
                ? EditorSelectYMode.Below
                : EditorSelectYMode.Above;

        _editorPanelsMarqueeArmed = false;
        _editorPanelsMarqueeSelecting = false;
        _editorPanelsPendingSelectedMoveNote = null;
        _editorPanelsPendingSelectedMoveDurationGrip = false;
        _editorPanelsPendingSelectedMoveTouch = false;
        _editorPanelsPendingSelectedMoveTrack = -1;
        _editorPanelsPendingSelectNote = null;
        _editorPanelsPendingSelectAdditive = false;
        _editorPanelsPendingConnectorNote = null;
        _editorPanelsPendingConnectorAdditive = false;
        _editorPanelsConnectorClickPending = false;
        _editorPanelsPlacementPending = false;
        _editorPanelsPendingPlacementTrack = -1;
        _editorPanelsSelectedEmptyCell = null;
        _editorSelectReferenceTickOverride = referenceTick;
        _editorSelectReferenceLineTick = _editorMenuSection == EditorMenuSection.Select ? referenceTick : null;
        _editorSelectedTempoEvent = null;
        _editorSelectXSelected = shortcutState.XSelected;
        _editorSelectYMode = yMode;
        _selectedEventKey = null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = false;
        ClearEditorMultiSelection();
        _editorSelectedGridCells.Clear();

        if (shortcutState.XSelected)
        {
            foreach (var track in GetEditorPanelsDragSelectTracks(true, virtualWidth, virtualHeight))
                _editorSelectedGridCells.Add((referenceTick, track));
        }

        // The shared mouse-selection wrapper commits one undo snapshot for this
        // pointer gesture, matching the gameplay-lane shortcut path.
        ApplyEditorSelectFilters(commitUndo: false);
        return true;
    }

    private void FinishEditorPanelsMarquee(double currentTick, GearState currentState,
        int virtualWidth, int virtualHeight, bool allowDragSelectShortcut = true)
    {
        if (_chart is null || _tempo is null)
            return;

        if (allowDragSelectShortcut && FinishEditorPanelsDragSelectShortcut(currentState, virtualWidth, virtualHeight))
            return;

        var lowTick = Math.Max(0.0, Math.Min(_editorPanelsMarqueeStartTick, _editorPanelsMarqueeCurrentTick));
        var highTick = Math.Max(lowTick, Math.Max(_editorPanelsMarqueeStartTick, _editorPanelsMarqueeCurrentTick));
        var lowTrackCoord = Math.Min(_editorPanelsMarqueeStartTrackCoord, _editorPanelsMarqueeCurrentTrackCoord) - 0.0001f;
        var highTrackCoord = Math.Max(_editorPanelsMarqueeStartTrackCoord, _editorPanelsMarqueeCurrentTrackCoord) + 0.0001f;
        var selectedTracks = Enumerable.Range(17, 4)
            .Where(track => track + 0.5f >= lowTrackCoord && track + 0.5f <= highTrackCoord)
            .ToList();

        ClearEditorMultiSelection();
        _editorSelectedGridCells.Clear();
        foreach (var ev in _chart.Events.Where(ev => ev.Kind == "Note" && ev.RawType == 1 &&
                     ev.Track is >= 17 and <= 20 && ev.Attr is >= 101 and <= 108))
        {
            if (selectedTracks.Contains(ev.Track) && ev.Tick >= lowTick && ev.Tick <= highTick)
                AddEditorMultiSelectedEvent(ev);
        }

        // The rectangle selects animation notes only. Empty cells crossed by the
        // marquee do not become selections or broaden X=SELECTED.
        foreach (var ev in _editorMultiSelectedEvents)
            _editorSelectedGridCells.Add((ev.Tick, ev.Track));

        _selectedEventKey = null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = false;
        _editorPanelsSelectedEmptyCell = null;
        _editorSelectReferenceTickOverride = null;
        _editorSelectReferenceLineTick = _editorMenuSection == EditorMenuSection.Select && _editorSelectedGridCells.Count > 0
            ? _editorSelectedGridCells.Min(cell => cell.Tick)
            : null;
        _editorHoverCacheValid = false;

        // A connector may already be active before the user marquee-selects its
        // source cues. Make that completed selection immediately usable as the
        // connector source instead of requiring a tool off/on cycle.
        _editorPanelsConnectorAwaitTarget = _editorConnectorMode &&
            _editorMultiSelectedEvents.Any(IsEditorPanelAnimationEvent);
        _editorPanelsConnectorPreviewValid = false;

        if (_editorMultiSelectedEvents.Count > 0)
        {
            ChartEvent? first = null;
            foreach (var selected in _editorMultiSelectedEvents)
            {
                if (first is null || selected.Tick < first.Tick ||
                    (selected.Tick == first.Tick && selected.Track < first.Track))
                    first = selected;
            }
            // Keep the note group multi-selected, but do not set _selectedEventKey:
            // SELECT's reference comes from the selected grid range's first tick,
            // not from whichever note happens to be inside it.
            if (first is not null)
                _editorTrack = first.Track;
        }
        _statusMessage = _editorPanelsConnectorAwaitTarget
            ? $"Rectangle selected {_editorMultiSelectedEvents.Count} animation note(s). Connector ready; click a later tick to set their duration ends."
            : $"Rectangle selected {_editorMultiSelectedEvents.Count} animation note(s) across {selectedTracks.Count} track(s); empty cells ignored.";
    }

    private void DrawEditorPanelsView(double currentTick, GearState currentState)
    {
        if (_chart is null || !_editorPanelsViewEnabled || _tempo is null)
            return;
        var width = _graphics.Viewport.Width;
        var height = _graphics.Viewport.Height;
        var unit = _projection.ScalePixels(1f);
        var area = GetEditorPanelsTrackAreaBounds(width, height);
        var selectLockPanelsPreview = _chartEditorMode && !_editorPreviewMode &&
            _editorSelectLockAnchorPlanted && _editorSelectLockAnchorPanelsView &&
            ReferenceEquals(_editorSelectLockAnchorChart, _chart);
        var hoverIndicatorStackIndex = 0;
        _spriteBatch.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.AlphaBlend);
        _spriteBatch.Draw(_pixel, area, new Color(10, 10, 11, 54));

        for (var track = 17; track <= 20; track++)
        {
            var column = GetEditorPanelsTrackColumnBounds(track, width, height);
            // The panel tracks are a neutral black veil at 20% opacity; note and
            // animation colors remain responsible for the visual hierarchy.
            _spriteBatch.Draw(_pixel, column, new Color(0, 0, 0, 51));
            var border = new Color(154, 164, 184, 82);
            DrawEditorPanelLine(new Vector2(column.Left, column.Top), new Vector2(column.Left, column.Bottom), border, Math.Max(1f, unit));
            DrawEditorPanelLine(new Vector2(column.Right - 1, column.Top), new Vector2(column.Right - 1, column.Bottom), border, Math.Max(1f, unit));
        }

        // Reuse the exact gameplay snap-grid color and width rules, but draw the
        // resulting lines horizontally on this flat 2D overlay.
        if (_beatLines)
        {
            var beat = Math.Max(1.0, _tempo.TicksPerBeat);
            var divisor = _chartEditorMode ? Math.Clamp(_editorSnapDivisor, 2, 32) : 8;
            var subdivisionStep = Math.Max(1.0, beat / divisor);
            var pixelsPerTick = Math.Max(0.0001f,
                MathF.Abs(_projection.ScrollPixelsAtTicks(currentTick + 1.0, currentTick)) *
                GetEditorPanelsPixelsPerTravelUnit());
            var firstVisibleTick = Math.Max(0.0, currentTick - (area.Bottom - _projection.JudgeY) / pixelsPerTick);
            var lastVisibleTick = Math.Max(firstVisibleTick,
                currentTick + (_projection.JudgeY - area.Top) / pixelsPerTick);
            var gridTick = Math.Floor(firstVisibleTick / subdivisionStep) * subdivisionStep;
            var guard = 0;
            for (var tick = gridTick; tick <= lastVisibleTick + subdivisionStep && guard++ < 4096; tick += subdivisionStep)
            {
                if (tick < 0)
                    continue;
                var y = GetEditorPanelsTickY(tick, currentTick, currentState);
                if (!float.IsFinite(y) || y < area.Top || y >= area.Bottom)
                    continue;
                GetEditorBeatLineStyle(tick, subdivisionStep, divisor, out var color, out var lineWidth);
                DrawEditorPanelLine(new Vector2(area.Left, y), new Vector2(area.Right, y), color, lineWidth);
            }
        }

        // While the preview-range picker is armed, show the snapped chart tick
        // under the pointer across all four panel tracks. This is deliberately
        // separate from the panel-note hover preview so the active note tool cannot
        // affect the appearance or behavior of preview-time selection.
        if (_editorPreviewPendingChartTickTarget >= 0 && _hoverBeatTick.HasValue)
        {
            var pickY = GetEditorPanelsTickY(_hoverBeatTick.Value, currentTick, currentState);
            if (float.IsFinite(pickY) && pickY >= area.Top && pickY < area.Bottom)
            {
                var pickColor = _editorPreviewPendingChartTickTarget == 0
                    ? new Color(251, 146, 60, 235)
                    : new Color(239, 68, 68, 235);
                DrawEditorPanelLine(new Vector2(area.Left, pickY), new Vector2(area.Right, pickY),
                    pickColor, Math.Max(2f, unit * 1.5f));
                var pickLabel = $"PREVIEW {(_editorPreviewPendingChartTickTarget == 0 ? "START" : "END")} • TICK {_hoverBeatTick.Value} • {GetEditorPreviewAudioTimeLabelAtTick(_hoverBeatTick.Value)}";
                DrawEditorHoverIndicator(pickLabel, _editorPointerPosition, Math.Max(3f, unit * 2f),
                    pickColor, Color.White, hoverIndicatorStackIndex++);
            }
        }

        // Do not start chart diagnostics from the panel-note render pass.
        // The Problems panel owns refresh scheduling; stale markers are hidden
        // until the background result for the current chart revision is ready.
        var visibleRect = new Rectangle(area.X, area.Y, area.Width, area.Height);
        foreach (var ev in _chart.Events.Where(ev => ev.Kind == "Note" && ev.RawType == 1 &&
                     ev.Track is >= 17 and <= 20 && ev.Attr is >= 101 and <= 108)
                 .OrderBy(ev => ev.Tick).ThenBy(ev => ev.Track).ThenBy(ev => ev.EventIndex))
        {
            var noteBounds = GetEditorPanelsNoteBounds(ev, currentTick, currentState, width, height);
            if (noteBounds.IsEmpty || !visibleRect.Intersects(noteBounds))
                continue;
            var selected = (_selectedEventKey.HasValue && KeyOf(ev) == _selectedEventKey.Value) || _editorMultiSelectedEvents.Contains(ev);
            DrawEditorPanelNoteVisual(ev, currentTick, currentState, width, height, selected, preview: false);
            if (_editorProblemEventKeys.Contains(KeyOf(ev)))
            {
                var problemHead = GetEditorPanelsNoteHeadBounds(ev, currentTick, currentState, width, height);
                // Warnings use a hollow frame that sits outside the animation head,
                // so the note itself stays visible and the warning is easy to spot.
                var markerPad = Math.Max(5, (int)MathF.Round(6.5f * unit));
                var markerRect = new Rectangle(problemHead.X - markerPad, problemHead.Y - markerPad,
                    problemHead.Width + markerPad * 2, problemHead.Height + markerPad * 2);
                var problemClip = Rectangle.Intersect(markerRect, visibleRect);
                if (problemClip.Width > 0 && problemClip.Height > 0)
                {
                    var warningYellow = new Color(255, 204, 48, 255);
                    DrawEditorPanelRectOutline(problemClip, warningYellow, Math.Max(2f, unit * 2.25f));
                }
            }
        }

        // Hollow note/body outlines preview the duration endpoint under the cursor.
        // Every selected animation note gets its own ghost endpoint at the same tick.
        if (_editorConnectorMode && _editorPanelsConnectorAwaitTarget && _editorPanelsConnectorPreviewValid)
        {
            foreach (var source in GetSelectedEditorDurationSelection()
                         .Where(ev => ev.Kind == "Note" && ev.RawType == 1 &&
                                      ev.Track is >= 17 and <= 20 && ev.Attr is >= 101 and <= 108 &&
                                      ev.Tick < _editorPanelsConnectorPreviewTick)
                         .OrderBy(ev => ev.Tick).ThenBy(ev => ev.Track))
            {
                var durationLong = (long)_editorPanelsConnectorPreviewTick - source.Tick;
                if (durationLong is < 1 or > 65535)
                    continue;
                var duration = (int)durationLong;
                var preview = new ChartEvent
                {
                    Tick = source.Tick,
                    Track = source.Track,
                    Attr = source.Attr,
                    RawType = 1,
                    TypeIndex = source.TypeIndex,
                    Duration = duration,
                    NoteType = duration > 6 ? NoteType.SingleLong : NoteType.Single,
                    EventIndex = -1,
                    LinePair = -1,
                    Kind = "Note",
                    Instrument = source.Instrument,
                    Velocity = source.Velocity,
                    Pan = source.Pan
                };
                DrawEditorPanelNoteVisual(preview, currentTick, currentState, width, height,
                    selected: false, preview: true);
            }

            var endpointY = GetEditorPanelsTickY(_editorPanelsConnectorPreviewTick, currentTick, currentState);
            if (float.IsFinite(endpointY) && endpointY >= area.Top && endpointY < area.Bottom)
                DrawEditorPanelLine(new Vector2(area.Left, endpointY), new Vector2(area.Right, endpointY),
                    new Color(115, 195, 255, 190), Math.Max(1f, unit));
        }

        // Match the gameplay connector's pointer-following status badge. Panel
        // connectors set animation duration endpoints rather than creating link
        // chains, so the prompt names the selected source and hovered tick/note.
        if (_editorConnectorMode && _editorMouseHoverActive &&
            !_editorPanelUsingSharedDrag && !_editorPanelsMarqueeSelecting &&
            area.Contains((int)_editorPointerPosition.X, (int)_editorPointerPosition.Y))
        {
            var selectedSources = GetSelectedEditorDurationSelection()
                .Where(IsEditorPanelAnimationEvent)
                .OrderBy(ev => ev.Tick).ThenBy(ev => ev.Track).ToArray();
            var source = selectedSources.FirstOrDefault();
            var hoveredNote = FindEditorPanelsNoteAtPoint(_editorPointerPosition, currentTick, currentState,
                width, height, out _, out _);
            var hoverTick = GetEditorPanelsSnappedTickAtY(
                Math.Clamp(_editorPointerPosition.Y, area.Top, area.Bottom - 1), currentTick, currentState);
            string connectorText;
            if (!_editorPanelsConnectorAwaitTarget || source is null)
            {
                connectorText = hoveredNote is not null
                    ? $"SOURCE {hoveredNote.Tick}/{hoveredNote.Track} · CLICK TO SET DURATION END"
                    : "CONNECTOR TOOL ACTIVE · CLICK A SOURCE ANIMATION NOTE";
            }
            else if (hoveredNote is not null && hoveredNote.Tick == hoverTick)
            {
                connectorText = hoveredNote.Tick <= source.Tick
                    ? "CHOOSE A LATER TICK"
                    : $"TARGET {hoveredNote.Tick}/{hoveredNote.Track} · CLICK TO SET DURATION END";
            }
            else
            {
                connectorText = hoverTick <= source.Tick
                    ? $"SOURCE {source.Tick}/{source.Track} · MOVE TO A LATER TICK"
                    : $"TARGET TICK {hoverTick} · CLICK TO SET DURATION END";
            }
            if (selectedSources.Length > 1 && _editorPanelsConnectorAwaitTarget && source is not null)
                connectorText += $" · {selectedSources.Length} SOURCES";
            DrawEditorHoverIndicator(connectorText, _editorPointerPosition, 4f,
                new Color(52, 211, 153), Color.White, hoverIndicatorStackIndex++);
        }

        // Hollow outline follows the mouse at the exact snapped placement cell;
        // it previews the shape without showing a specific animation attribute.
        if (_editorPanelsHoverValid && _editorPlacementEnabled &&
            _editorPanelsSelectedAttr is >= 101 and <= 108 &&
            FindEditorPanelsNoteStartingAtGridCell(_editorPanelsHoverTick, _editorPanelsHoverTrack) is null)
        {
            var duration = Math.Max(6, _editorDuration);
            var preview = new ChartEvent
            {
                Tick = _editorPanelsHoverTick,
                Track = _editorPanelsHoverTrack,
                Attr = _editorPanelsSelectedAttr,
                RawType = 1,
                TypeIndex = -1,
                Duration = duration,
                NoteType = duration > 6 ? NoteType.SingleLong : NoteType.Single,
                EventIndex = -1,
                LinePair = -1,
                Kind = "Note",
                Instrument = 0
            };
            DrawEditorPanelNoteVisual(preview, currentTick, currentState, width, height, selected: false, preview: true);
        }

        // This stays a simple fixed 2D red line even when the gameplay lanes are
        // rendered with perspective. It also makes the panel tracks' shared time
        // origin easy to read while notes approach the judge row.
        var judgeY = _projection.JudgeY;
        if (judgeY >= area.Top && judgeY < area.Bottom)
        {
            DrawEditorPanelLine(new Vector2(area.Left, judgeY), new Vector2(area.Right, judgeY), Color.White, Math.Max(7f, unit * 5f));
            DrawEditorPanelLine(new Vector2(area.Left, judgeY), new Vector2(area.Right, judgeY), new Color(255, 55, 65, 245), Math.Max(3f, unit * 2.4f));
        }

        // The committed SELECT reference is a tick line (not a filled blue box).
        // Panels use the same tick-to-Y projection as their beat/tempo guides.
        if (_editorMenuSection == EditorMenuSection.Select &&
            _editorSelectReferenceLineTick is int selectLineTick)
        {
            var lineTracks = GetEditorSelectLineTracks(panelsView: true);
            if (lineTracks.Length > 0)
            {
                var selectedColumns = lineTracks
                    .Select(track => GetEditorPanelsTrackColumnBounds(track, width, height))
                    .Where(column => !column.IsEmpty)
                    .ToArray();
                if (selectedColumns.Length > 0)
                {
                    var lineLeft = Math.Clamp(selectedColumns.Min(column => column.Left), area.Left, area.Right);
                    var lineRight = Math.Clamp(selectedColumns.Max(column => column.Right), area.Left, area.Right);
                    var lineY = GetEditorPanelsTickY(selectLineTick, currentTick, currentState);
                    if (lineRight > lineLeft && float.IsFinite(lineY) && lineY >= area.Top && lineY < area.Bottom)
                    {
                        DrawEditorPanelLine(new Vector2(lineLeft, lineY), new Vector2(lineRight, lineY),
                            new Color(0, 83, 101, 235), Math.Max(7f, unit * 7f));
                        DrawEditorPanelLine(new Vector2(lineLeft, lineY), new Vector2(lineRight, lineY),
                            new Color(0, 242, 255, 255), Math.Max(4.5f, unit * 4.5f));
                        DrawEditorPanelLine(new Vector2(lineLeft, lineY), new Vector2(lineRight, lineY),
                            new Color(235, 255, 255, 255), Math.Max(1.25f, unit * 1.25f));
                    }
                }
            }
        }

        // A click on a genuinely empty animation cell gets its own hollow cell
        // outline. It remains distinguishable from the SELECT reference line and
        // does not paint over the panel or any neighboring notes.
        if (_editorPanelsSelectedEmptyCell is { } emptyCell &&
            emptyCell.Track is >= 17 and <= 20 &&
            FindEditorPanelsNoteAtGridCell(emptyCell.Tick, emptyCell.Track) is null)
        {
            var column = GetEditorPanelsTrackColumnBounds(emptyCell.Track, width, height);
            var noteY = GetEditorPanelsTickY(emptyCell.Tick, currentTick, currentState);
            if (!column.IsEmpty && float.IsFinite(noteY))
            {
                // Match the exact footprint used for an animation-note head:
                // same column inset and fixed note-head height, independent of
                // the selected beat subdivision. The empty-cell highlight is white.
                var headHeight = Math.Max(28, (int)MathF.Round(32f * unit));
                var xInset = Math.Max(2, (int)MathF.Round(3f * unit));
                var cellRect = Rectangle.Intersect(
                    new Rectangle(column.X + xInset,
                        (int)MathF.Round(noteY - headHeight * 0.5f),
                        Math.Max(1, column.Width - xInset * 2), headHeight),
                    new Rectangle(area.X, area.Y, area.Width, area.Height));
                if (cellRect.Width > 0 && cellRect.Height > 0)
                {
                    DrawEditorPanelRectOutline(cellRect, Color.White, Math.Max(3f, unit * 3f));
                }
            }
        }

        // Select-Lock draws a separate purple 3D quad from its own persistent
        // anchor/endpoint state. It does not borrow the orange drag-marquee state
        // or show the cyan SELECT-modifier reference line.
        var selectionVertexCount = 0;
        int AppendPanelsMarqueeQuad(int offset, Vector2 startPoint, Vector2 endPoint,
            double startTick, double endTick, Color fill, Color outline)
        {
            var startX = Math.Clamp(startPoint.X, area.Left, area.Right);
            var endX = Math.Clamp(endPoint.X, area.Left, area.Right);
            var startY = Math.Clamp(GetEditorPanelsTickY(startTick, currentTick, currentState), area.Top, area.Bottom);
            var endY = Math.Clamp(GetEditorPanelsTickY(endTick, currentTick, currentState), area.Top, area.Bottom);
            if (MathF.Abs(endX - startX) < 2f)
            {
                var centerX = (startX + endX) * 0.5f;
                startX = Math.Clamp(centerX - 1f, area.Left, area.Right);
                endX = Math.Clamp(centerX + 1f, area.Left, area.Right);
            }
            if (MathF.Abs(endY - startY) < 2f)
            {
                var centerY = (startY + endY) * 0.5f;
                startY = Math.Clamp(centerY - 1f, area.Top, area.Bottom);
                endY = Math.Clamp(centerY + 1f, area.Top, area.Bottom);
            }
            if (float.IsFinite(startY) && float.IsFinite(endY))
            {
                var p0 = GetEditorPanelsSelectionPoint3D(startX, startY, width, height);
                var p1 = GetEditorPanelsSelectionPoint3D(endX, startY, width, height);
                var p2 = GetEditorPanelsSelectionPoint3D(endX, endY, width, height);
                var p3 = GetEditorPanelsSelectionPoint3D(startX, endY, width, height);
                offset = AppendEditorSelectionQuad3D(offset, p0, p1, p2, p3, fill, outline);
            }
            return offset;
        }

        if (_editorPanelsMarqueeSelecting && _editorMenuSection != EditorMenuSection.Select)
        {
            selectionVertexCount = AppendPanelsMarqueeQuad(
                selectionVertexCount, _editorPanelsMarqueeStart, _editorPanelsMarqueeCurrent,
                _editorPanelsMarqueeStartTick, _editorPanelsMarqueeCurrentTick,
                new Color(255, 165, 0, 64), new Color(255, 165, 0));
        }

        if (selectLockPanelsPreview && _editorMenuSection != EditorMenuSection.Select)
        {
            selectionVertexCount = AppendPanelsMarqueeQuad(
                selectionVertexCount, _editorSelectLockStartPoint, _editorSelectLockPreviewCurrentPoint,
                _editorSelectLockStartTick, _editorSelectLockPreviewCurrentTick,
                new Color(128, 0, 255, 78), new Color(190, 120, 255, 255));
        }

        _spriteBatch.End();
        DrawEditorSelectionGeometry3D(selectionVertexCount);

        // Shortcut SELECT gestures reuse the panel marquee but keep the cyan
        // reference line fixed at the original click's tick. Draw it after the
        // orange 3D rectangle so it remains visible above the marquee.
        var dragSelectShortcutState = _editorPanelsMarqueeSelecting
            ? GetEditorDragSelectShortcutState()
            : (XSelected: false, DirectionalY: false);
        if (_editorPanelsMarqueeSelecting &&
            (dragSelectShortcutState.XSelected || dragSelectShortcutState.DirectionalY))
        {
            var lineTracks = GetEditorPanelsDragSelectTracks(
                dragSelectShortcutState.XSelected, width, height);
            var columns = lineTracks.Select(track => GetEditorPanelsTrackColumnBounds(track, width, height))
                .Where(column => !column.IsEmpty)
                .ToArray();
            var lineY = GetEditorPanelsTickY(_editorPanelsMarqueeStartTick, currentTick, currentState);
            if (columns.Length > 0 && float.IsFinite(lineY) && lineY >= area.Top && lineY < area.Bottom)
            {
                var lineLeft = Math.Clamp(columns.Min(column => column.Left), area.Left, area.Right);
                var lineRight = Math.Clamp(columns.Max(column => column.Right), area.Left, area.Right);
                if (lineRight > lineLeft)
                {
                    _spriteBatch.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.AlphaBlend);
                    DrawEditorPanelLine(new Vector2(lineLeft, lineY), new Vector2(lineRight, lineY),
                        new Color(0, 83, 101, 235), Math.Max(7f, unit * 7f));
                    DrawEditorPanelLine(new Vector2(lineLeft, lineY), new Vector2(lineRight, lineY),
                        new Color(0, 242, 255, 255), Math.Max(4.5f, unit * 4.5f));
                    DrawEditorPanelLine(new Vector2(lineLeft, lineY), new Vector2(lineRight, lineY),
                        new Color(235, 255, 255, 255), Math.Max(1.25f, unit * 1.25f));
                    _spriteBatch.End();
                }
            }
        }

        if (selectLockPanelsPreview && _editorMouseHoverActive &&
            area.Contains((int)_editorPointerPosition.X, (int)_editorPointerPosition.Y))
        {
            _spriteBatch.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.AlphaBlend);
            DrawEditorHoverIndicator(
                GetEditorSelectLockHoverText(),
                _editorPointerPosition, 4f, new Color(190, 120, 255, 255), Color.White,
                hoverIndicatorStackIndex++);
            _spriteBatch.End();
        }
    }

    private Vector3 GetEditorPanelsSelectionPoint3D(float screenX, float screenY, int width, int height)
    {
        const float depth = 1000f;
        var focalLength = Math.Max(1f, _projection.FocalLength);
        var cameraX = (screenX - width * 0.5f) * depth / focalLength;
        var cameraY = (height * 0.5f - screenY) * depth / focalLength;
        return new Vector3(cameraX, cameraY, -depth);
    }

    private void DrawEditorPanelNoteVisual(ChartEvent ev, double currentTick, GearState currentState,
        int virtualWidth, int virtualHeight, bool selected, bool preview)
    {
        var area = GetEditorPanelsTrackAreaBounds(virtualWidth, virtualHeight);
        var column = GetEditorPanelsTrackColumnBounds(ev.Track, virtualWidth, virtualHeight);
        var head = GetEditorPanelsNoteHeadBounds(ev, currentTick, currentState, virtualWidth, virtualHeight);
        if (column.IsEmpty || head.IsEmpty)
            return;
        var visibleRect = new Rectangle(area.X, area.Y, area.Width, area.Height);
        var headClip = Rectangle.Intersect(Rectangle.Intersect(head, column), visibleRect);
        var headVisible = headClip.Width > 0 && headClip.Height > 0;

        var unit = _projection.ScalePixels(1f);
        var hue = GetEditorPanelsAttributeColor(ev.Attr);
        var bodyX = column.Center.X;
        var bodyWidth = Math.Max(4, Math.Min((int)MathF.Round(column.Width * 0.28f), (int)MathF.Round(10f * unit)));
        if (ev.Duration > 6 || preview)
        {
            var endY = GetEditorPanelsTickY(ev.EndTick, currentTick, currentState);
            var minStub = Math.Max(3f, _projection.ScalePixels(3f));
            // Extend tiny-duration long events past the head by a short visible
            // stub; for longer events, the body endpoint stays at its true tick.
            var bodyEndY = Math.Min(endY, head.Top - minStub);
            var bodyTop = (int)MathF.Floor(bodyEndY);
            var bodyBottom = head.Top;
            if (bodyBottom > bodyTop)
            {
                var bodyRect = new Rectangle(bodyX - bodyWidth / 2, bodyTop, bodyWidth, bodyBottom - bodyTop);
                var clip = Rectangle.Intersect(Rectangle.Intersect(bodyRect, column), visibleRect);
                if (clip.Width > 0 && clip.Height > 0)
                {
                    var bodyEdge = preview
                        ? new Color(225, 231, 239, 220)
                        : selected
                            ? new Color(255, 245, 175, 205)
                            : new Color(hue.R, hue.G, hue.B, (byte)150);
                    if (!preview)
                        _spriteBatch.Draw(_pixel, clip, new Color(hue.R, hue.G, hue.B, selected ? (byte)165 : (byte)52));
                    var bodyEdgeWidth = selected ? Math.Max(2.25f, unit * 2.25f) : Math.Max(1f, unit);
                    DrawEditorPanelLine(new Vector2(clip.Left, clip.Top), new Vector2(clip.Left, clip.Bottom), bodyEdge, bodyEdgeWidth);
                    DrawEditorPanelLine(new Vector2(clip.Right - 1, clip.Top), new Vector2(clip.Right - 1, clip.Bottom), bodyEdge, bodyEdgeWidth);
                    if (preview)
                    {
                        DrawEditorPanelLine(new Vector2(clip.Left, clip.Top), new Vector2(clip.Right, clip.Top), bodyEdge, Math.Max(1f, unit));
                        DrawEditorPanelLine(new Vector2(clip.Left, clip.Bottom - 1), new Vector2(clip.Right, clip.Bottom - 1), bodyEdge, Math.Max(1f, unit));
                    }
                }
            }
        }

        if (headVisible)
        {
            if (selected)
            {
                var haloPad = Math.Max(3, (int)MathF.Round(3.5f * unit));
                var halo = Rectangle.Intersect(
                    new Rectangle(headClip.X - haloPad, headClip.Y - haloPad,
                        headClip.Width + haloPad * 2, headClip.Height + haloPad * 2),
                    Rectangle.Intersect(column, visibleRect));
                if (halo.Width > 0 && halo.Height > 0)
                {
                    _spriteBatch.Draw(_pixel, halo, new Color(255, 214, 10, 120));
                    DrawEditorPanelRectOutline(halo, new Color(255, 214, 10, 255), Math.Max(3f, unit * 3f));
                }
            }

            var outline = selected
                ? Color.White
                : preview
                    ? new Color(225, 231, 239, 230)
                    : new Color(hue.R, hue.G, hue.B, (byte)175);
            var thickness = selected ? Math.Max(2.5f, unit * 2.5f)
                : preview ? Math.Max(1.5f, unit * 1.5f) : Math.Max(1f, unit);
            if (!preview)
                _spriteBatch.Draw(_pixel, headClip, new Color(hue.R, hue.G, hue.B, selected ? (byte)190 : (byte)76));
            DrawEditorPanelRectOutline(headClip, outline, thickness);

            if (!preview && _editorShowAttributes)
            {
                var label = ev.Attr.ToString(CultureInfo.InvariantCulture);
                var measured = UnicodeTextRenderer.MeasureString(_font, label);
                var scale = Math.Min(1f, (headClip.Width - 4f * unit) / Math.Max(1f, measured.X));
                var textY = (int)MathF.Round(head.Center.Y - measured.Y * scale * 0.5f);
                textY = Math.Clamp(textY, headClip.Top, Math.Max(headClip.Top, headClip.Bottom - (int)MathF.Ceiling(measured.Y * scale)));
                var textX = (int)MathF.Round(headClip.Center.X - measured.X * scale * 0.5f);
                UnicodeTextRenderer.DrawString(_spriteBatch, _font, label, new Vector2(textX, textY),
                    new Color((byte)0, (byte)255, (byte)96, selected ? (byte)255 : (byte)225),
                    0f, Vector2.Zero, scale, SpriteEffects.None, 0f);
            }
        }

        var gripY = ev.Duration > 6 && !preview
            ? GetEditorPanelsDurationGripY(ev, currentTick, currentState, virtualWidth, virtualHeight)
            : float.NaN;
        if (selected && ev.Duration > 6 && float.IsFinite(gripY) && gripY >= area.Top && gripY < area.Bottom)
        {
            // The duration endpoint is half the note-head width and hollow. Orange
            // means the endpoint itself is selected; cyan means only the note head
            // is selected, matching the gameplay-lane endpoint colors.
            var endMarker = GetEditorPanelsDurationEndMarkerBounds(ev, gripY,
                currentTick, currentState, virtualWidth, virtualHeight);
            var endClip = Rectangle.Intersect(Rectangle.Intersect(endMarker, column), visibleRect);
            if (endClip.Width > 0 && endClip.Height > 0)
            {
                var endpointDirectlySelected =
                    ((_editorSelectedHoldEnd || _editorDragIsHoldEnd) &&
                     ((_selectedEventKey.HasValue && KeyOf(ev) == _selectedEventKey.Value) ||
                      ReferenceEquals(ev, _editorDraggedEvent)));
                var endpointColor = endpointDirectlySelected ? EditorSelectedColor : EditorEndingColor;
                DrawEditorPanelRectOutline(endClip, endpointColor, Math.Max(2.5f, unit * 2.5f));
            }
        }
        else if (float.IsFinite(gripY) && gripY >= area.Top && gripY < area.Bottom)
        {
            var gripWidth = Math.Max(14, (int)MathF.Round(20f * unit));
            var gripHeight = Math.Max(4, (int)MathF.Round(4f * unit));
            var grip = new Rectangle(column.Center.X - gripWidth / 2,
                (int)MathF.Round(gripY) - gripHeight / 2, gripWidth, gripHeight);
            var gripClip = Rectangle.Intersect(Rectangle.Intersect(grip, column), visibleRect);
            if (gripClip.Width > 0 && gripClip.Height > 0)
                _spriteBatch.Draw(_pixel, gripClip, new Color(255, 255, 255, 200));
        }
    }

    private void DrawEditorPanelRectOutline(Rectangle rect, Color color, float thickness)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return;
        var left = rect.Left;
        var right = rect.Right - 1;
        var top = rect.Top;
        var bottom = rect.Bottom - 1;
        DrawEditorPanelLine(new Vector2(left, top), new Vector2(right, top), color, thickness);
        DrawEditorPanelLine(new Vector2(left, bottom), new Vector2(right, bottom), color, thickness);
        DrawEditorPanelLine(new Vector2(left, top), new Vector2(left, bottom), color, thickness);
        DrawEditorPanelLine(new Vector2(right, top), new Vector2(right, bottom), color, thickness);
    }

    private void DrawEditorPanelLine(Vector2 start, Vector2 end, Color color, float thickness)
    {
        var delta = end - start;
        var length = delta.Length();
        if (length <= 0.01f)
            return;
        _spriteBatch.Draw(_pixel, start, null, color, MathF.Atan2(delta.Y, delta.X), Vector2.Zero,
            new Vector2(length, thickness), SpriteEffects.None, 0f);
    }
}
