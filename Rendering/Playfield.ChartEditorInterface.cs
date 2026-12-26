using Microsoft.Xna.Framework;
using Rectangle = Microsoft.Xna.Framework.Rectangle;
using System.Globalization;
using TSC.Ares;

namespace TSC.Rendering;

public sealed partial class Playfield
{
    private AresChart? _editorTimelineTraceUiCacheChart;
    private GearTimeline? _editorTimelineTraceUiCacheGear;
    private TempoMap? _editorTimelineTraceUiCacheTempo;
    private long _editorTimelineTraceUiCacheRevision = -1;
    private long _editorTimelineTraceUiCacheTimeKey = long.MinValue;
    private int _editorTimelineTraceUiCacheHistoryCount = -1;
    private int _editorTimelineTraceUiCacheHitCount = -1;
    private int _editorTimelineTraceUiCacheMissCount = -1;
    private int _editorTimelineTraceUiCacheResolvedCount = -1;
    private int _editorTimelineTraceUiCacheScoredCount = -1;
    private bool _editorTimelineTraceUiCacheLeftLocked;
    private bool _editorTimelineTraceUiCacheRightLocked;
    private GearState? _editorTimelineTraceUiCacheActiveState;
    private (object Actual, object Intended, object Forecast)? _editorTimelineTraceUiCacheRoutes;
    private readonly record struct EditorMetaUiRowsCacheKey(
        AresChart Chart,
        long Revision,
        string Category,
        IReadOnlyList<(string Label, string Value)> SourceRows,
        string DifficultyCode,
        bool DifficultyEnabled,
        bool JudgementEnabled,
        bool ElementDropdownOpen,
        string Element);

    private EditorMetaUiRowsCacheKey? _editorMetaUiRowsCacheKey;
    private IReadOnlyList<object?>? _editorMetaUiRowsCache;

    private static bool EditorTimelineTraceStatesEqual(GearState? left, GearState? right)
        => left is not null && right is not null &&
           left.Left == right.Left && left.Right == right.Right &&
           left.CenterLeft == right.CenterLeft && left.CenterRight == right.CenterRight;

    private static Dictionary<string, object?> EditorUiItem(string id, string label, string action,
        object? value = null, bool selected = false, bool enabled = true, string kind = "button", bool toggle = false)
        => new()
        {
            ["id"] = id,
            ["label"] = label,
            ["action"] = action,
            ["value"] = value,
            ["selected"] = selected,
            ["enabled"] = enabled,
            ["kind"] = kind,
            ["toggle"] = toggle
        };

    private static int GetEditorTimelineTraceIndex(GearState state, string side)
    {
        var bank = GearTimeline.ActiveBankForSide(state, side);
        if (string.Equals(side, "left", StringComparison.OrdinalIgnoreCase))
            return bank switch { "Forward" => 0, "Center" => 1, "Backward" => 2, _ => 1 };
        return bank switch { "Backward" => 3, "Center" => 4, "Forward" => 5, _ => 4 };
    }

    private static object ToEditorTimelineTraceData(IEnumerable<(double Seconds, GearState State)> route)
        => route.Select(point => (object?)new Dictionary<string, object?>
        {
            ["seconds"] = point.Seconds,
            ["left"] = GetEditorTimelineTraceIndex(point.State, "left"),
            ["right"] = GetEditorTimelineTraceIndex(point.State, "right")
        }).ToList();

    // Invalidate the chart's SuperFlick source list and its derived UI routes
    // together. The Info overlay uses the same live timeline preview as the rest
    // of the editor, so edits and route-state changes must be visible immediately
    // (subject only to the normal playback refresh throttle).
    private void InvalidateEditorTimelineTraceEventCache()
    {
        _editorTimelineTraceChart = null;
        _editorTimelineTraceUiCacheRoutes = null;
    }

    private (object Actual, object Intended, object Forecast) BuildEditorTimelineTraceRoutes(double playSeconds)
    {
        var duration = Math.Max(0, ChartDuration());
        playSeconds = Math.Clamp(double.IsFinite(playSeconds) ? playSeconds : 0, 0, duration);
        var activeState = _editorPreviewGearState?.Copy() ?? _gear?.AtTick(0) ?? new GearState();
        EnsureEditorTimelineTraceCache();
        var historyLow = 0;
        var historyHigh = _editorTimelineRouteHistory.Count;
        while (historyLow < historyHigh)
        {
            var middle = historyLow + ((historyHigh - historyLow) >> 1);
            if (_editorTimelineRouteHistory[middle].Seconds <= playSeconds + 0.0001)
                historyLow = middle + 1;
            else
                historyHigh = middle;
        }
        var historyCount = historyLow;
        // Timeline route overlays are visual guidance, not gameplay state. Refresh
        // them at 30 Hz during playback instead of rebuilding/copying every route
        // for every render frame. While paused, the exact playhead position remains
        // part of the key so scrubbing is reflected immediately.
        var timeKey = _playing
            ? (long)Math.Floor(playSeconds * 30.0)
            : BitConverter.DoubleToInt64Bits(playSeconds);
        if (_editorTimelineTraceUiCacheRoutes is { } cachedRoutes &&
            ReferenceEquals(_editorTimelineTraceUiCacheChart, _chart) &&
            ReferenceEquals(_editorTimelineTraceUiCacheGear, _gear) &&
            ReferenceEquals(_editorTimelineTraceUiCacheTempo, _tempo) &&
            _editorTimelineTraceUiCacheRevision == _editorRecoveryRevision &&
            _editorTimelineTraceUiCacheTimeKey == timeKey &&
            _editorTimelineTraceUiCacheHistoryCount == historyCount &&
            _editorTimelineTraceUiCacheHitCount == _hitEvents.Count &&
            _editorTimelineTraceUiCacheMissCount == _missedEvents.Count &&
            _editorTimelineTraceUiCacheResolvedCount == _resolvedSuperFlicks.Count &&
            _editorTimelineTraceUiCacheScoredCount == _scoredEntryIds.Count &&
            _editorTimelineTraceUiCacheLeftLocked == _editorPreviewLeftBankLocked &&
            _editorTimelineTraceUiCacheRightLocked == _editorPreviewRightBankLocked &&
            EditorTimelineTraceStatesEqual(_editorTimelineTraceUiCacheActiveState, activeState))
            return cachedRoutes;

        var actualRoute = _editorTimelineRouteHistory.Take(historyCount)
            .Select(point => (Seconds: point.Seconds, State: point.State.Copy())).ToList();
        if (actualRoute.Count == 0)
            actualRoute.Add((0.0, _gear?.Initial.Copy() ?? activeState.Copy()));
        if (actualRoute[^1].Seconds < playSeconds - 0.0001)
            actualRoute.Add((playSeconds, activeState.Copy()));
        else
            actualRoute[^1] = (playSeconds, activeState.Copy());

        var intendedRoute = new List<(double Seconds, GearState State)>();
        var intendedState = _gear?.Initial.Copy() ?? activeState.Copy();
        intendedRoute.Add((0.0, intendedState.Copy()));
        if (_gear is not null && _tempo is not null)
        {
            foreach (var group in _editorTimelineTraceSuperFlicks.GroupBy(ev => ev.Tick))
            {
                var transitionSeconds = _tempo.TickToSeconds(group.Key);
                if (transitionSeconds > duration) break;
                transitionSeconds = Math.Max(0, transitionSeconds);
                var applied = GearTimeline.ApplySuperFlickChangesForTick(intendedState, group, group);
                if (applied.Count > 0)
                    intendedRoute.Add((transitionSeconds, intendedState.Copy()));
            }
        }

        var forecastRoute = new List<(double Seconds, GearState State)> { (playSeconds, activeState.Copy()) };
        if (_gear is not null && _tempo is not null)
        {
            var forecastState = activeState.Copy();
            // SuperFlicks are sorted by tick. Skip the already-passed prefix with
            // a binary search rather than walking the whole chart on every frame.
            var eventLow = 0;
            var eventHigh = _editorTimelineTraceSuperFlicks.Count;
            while (eventLow < eventHigh)
            {
                var middle = eventLow + ((eventHigh - eventLow) >> 1);
                var transitionSeconds = _tempo.TickToSeconds(_editorTimelineTraceSuperFlicks[middle].Tick);
                if (transitionSeconds <= playSeconds + 0.0001)
                    eventLow = middle + 1;
                else
                    eventHigh = middle;
            }
            var eventIndex = eventLow;
            while (eventIndex < _editorTimelineTraceSuperFlicks.Count)
            {
                var tick = _editorTimelineTraceSuperFlicks[eventIndex].Tick;
                var groupStart = eventIndex;
                var nextEventIndex = eventIndex + 1;
                while (nextEventIndex < _editorTimelineTraceSuperFlicks.Count &&
                       _editorTimelineTraceSuperFlicks[nextEventIndex].Tick == tick)
                    nextEventIndex++;
                eventIndex = nextEventIndex;
                var transitionSeconds = _tempo.TickToSeconds(tick);
                if (transitionSeconds <= playSeconds + 0.0001) continue;
                if (transitionSeconds > duration) break;

                var tickEvents = _editorTimelineTraceSuperFlicks
                    .GetRange(groupStart, nextEventIndex - groupStart)
                    .Where(ev => !IsEditorPreviewSuperFlickLocked(ev))
                    .ToList();
                if (tickEvents.Count == 0)
                    continue;
                var candidates = tickEvents.Where(ev =>
                {
                    var key = SuperFlickKeyOf(ev);
                    var wasManuallyHit = _hitEvents.Contains(KeyOf(ev));
                    var wasMissed = _missedEvents.Contains(KeyOf(ev));
                    var wasResolved = _resolvedSuperFlicks.Contains(key);
                    var alreadyScored = _scoreSuperFlickEntries.TryGetValue(key, out var scoreEntry) &&
                                        _scoredEntryIds.Contains(scoreEntry.Id);
                    // A successful first half of a same-tick 60/70 pair remains
                    // a satisfied candidate while its other side is still pending.
                    return wasManuallyHit || alreadyScored || (!wasMissed && !wasResolved);
                }).ToList();
                var applied = GearTimeline.ApplySuperFlickChangesForTick(forecastState, tickEvents, candidates);
                if (applied.Count > 0)
                    forecastRoute.Add((transitionSeconds, forecastState.Copy()));
            }
        }

        var routes = (Actual: ToEditorTimelineTraceData(actualRoute),
            Intended: ToEditorTimelineTraceData(intendedRoute),
            Forecast: ToEditorTimelineTraceData(forecastRoute));
        _editorTimelineTraceUiCacheRoutes = routes;
        _editorTimelineTraceUiCacheChart = _chart;
        _editorTimelineTraceUiCacheGear = _gear;
        _editorTimelineTraceUiCacheTempo = _tempo;
        _editorTimelineTraceUiCacheRevision = _editorRecoveryRevision;
        _editorTimelineTraceUiCacheTimeKey = timeKey;
        _editorTimelineTraceUiCacheHistoryCount = historyCount;
        _editorTimelineTraceUiCacheHitCount = _hitEvents.Count;
        _editorTimelineTraceUiCacheMissCount = _missedEvents.Count;
        _editorTimelineTraceUiCacheResolvedCount = _resolvedSuperFlicks.Count;
        _editorTimelineTraceUiCacheScoredCount = _scoredEntryIds.Count;
        _editorTimelineTraceUiCacheLeftLocked = _editorPreviewLeftBankLocked;
        _editorTimelineTraceUiCacheRightLocked = _editorPreviewRightBankLocked;
        _editorTimelineTraceUiCacheActiveState = activeState.Copy();
        return routes;
    }

    private (double CaretOffset, double SelectionOffset, double SelectionWidth, double TextWidth) GetEditorTextFieldMetrics(
        string text, int caret, int anchor, string fontPath = "Roboto-Regular.ttf")
    {
        // Compatibility metrics for skins that consume host-provided offsets.
        // The Default skin also receives UTF-8 caret/anchor indices and measures
        // them in Lua with the exact font and text size used for its draw call.
        // Default chart-editor editable text is rendered at UI.sizes.small (16 px).
        // Keep compatibility offsets at that same display size; the old 24 px
        // measurement made carets and selections about 50% wider than the text.
        var textSize = 16f * _projection.ScalePixels(1f);
        if (_chartEditorInterfaceRuntime.IsLoaded && _chartEditorInterfaceRuntime.LastError is null)
        {
            caret = Math.Clamp(caret, 0, text.Length);
            anchor = Math.Clamp(anchor, 0, text.Length);
            var (skinSelectionStart, skinSelectionEnd) = GetEditorTextSelection(text, caret, anchor);
            double Measure(string value) => _chartEditorInterfaceRuntime.MeasureTextWidthForUi(value, fontPath, textSize);
            var skinCaretOffset = Measure(text[..caret]);
            var skinSelectionOffset = Measure(text[..skinSelectionStart]);
            var skinSelectionEndOffset = Measure(text[..skinSelectionEnd]);
            var skinTextWidth = Measure(text);
            return (skinCaretOffset, skinSelectionOffset,
                Math.Max(0, skinSelectionEndOffset - skinSelectionOffset), skinTextWidth);
        }

        var font = _font;
        var safeText = FontSafeText(font, text);
        var textScale = GetEditorTextFieldFontScale(_editorTextActiveBounds.Height, _projection.ScalePixels(1f));
        caret = Math.Clamp(caret, 0, safeText.Length);
        anchor = Math.Clamp(anchor, 0, safeText.Length);
        var (selectionStart, selectionEnd) = GetEditorTextSelection(safeText, caret, anchor);
        var caretOffset = UnicodeTextRenderer.MeasureString(font, safeText[..caret]).X * textScale;
        var selectionOffset = UnicodeTextRenderer.MeasureString(font, safeText[..selectionStart]).X * textScale;
        var selectionEndOffset = UnicodeTextRenderer.MeasureString(font, safeText[..selectionEnd]).X * textScale;
        var textWidth = UnicodeTextRenderer.MeasureString(font, safeText).X * textScale;
        return (caretOffset, selectionOffset, Math.Max(0, selectionEndOffset - selectionOffset), textWidth);
    }

    private string GetEditorLuaChildLabel(int index)
    {
        if (index < 0 || index >= GetEditorMenuChildCount()) return string.Empty;
        return _editorMenuSection switch
        {
            EditorMenuSection.Notes => EditorToolLabels[index],
            EditorMenuSection.Tools => GetEditorEditToolLabel(index),
            EditorMenuSection.SuperFlick => _editorSuperFlickSourceBank is string source &&
                                            string.Equals(source, new[] { "Forward", "Center", "Backward" }[index], StringComparison.OrdinalIgnoreCase)
                ? $"SOURCE {BankModeLabel(source)}"
                : EditorSuperFlickToolLabels[index],
            EditorMenuSection.Snap => $"1/{EditorSnapDivisors[index]}",
            EditorMenuSection.Select => index switch
            {
                0 => GetEditorSelectionYLabel(),
                1 => _editorSelectXSelected ? "SELECTED" : "ALL",
                _ => "APPLY SELECT"
            },
            EditorMenuSection.Duration => index == 0 ? GetEditorDurationFieldDisplayText() :
                $"APPLY ({GetSelectedEditorDurationTargets().Count.ToString(CultureInfo.InvariantCulture)})",
            EditorMenuSection.Bpm => index switch
            {
                0 => string.IsNullOrEmpty(_editorBpmInputText) ? "ENTER VALUE" : _editorBpmInputText,
                1 => _editorAutoAdjustBpm ? "ON" : "OFF",
                2 => "FLATTEN BPM",
                _ => "TEMPO GENERATOR"
            },
            EditorMenuSection.Stutter => GetEditorStutterChildLabel(index),
            _ => string.Empty
        };
    }

    private bool IsEditorNoteToolSelected(int index) => index switch
    {
        0 => _editorPlacementEnabled && !_editorConnectorMode && _editorNoteType == NoteType.Single && _editorAttr == 0,
        1 => _editorPlacementEnabled && _editorConnectorMode,
        2 => _editorPlacementEnabled && !_editorConnectorMode && _editorNoteType == NoteType.Single && _editorAttr == 10,
        3 => _editorPlacementEnabled && !_editorConnectorMode && _editorNoteType == NoteType.Single && _editorAttr == 50,
        4 => _editorPlacementEnabled && !_editorConnectorMode && _editorNoteType == NoteType.Vibrato && _editorAttr == 9,
        5 => _editorPlacementEnabled && !_editorConnectorMode && _editorSuperFlickTool != EditorSuperFlickTool.None,
        _ => false
    };

    private string GetEditorStutterChildLabel(int index)
    {
        if (index == 0) return _editorStutterStartPlacementPending ? "TAP TEMPO / LANE" :
            _editorStutterStartTick >= 0 ? _editorStutterStartTick.ToString(CultureInfo.InvariantCulture) : "PICK START";
        if (index == 1) return _editorStutterEndPlacementPending ? "TAP LANE" :
            _editorStutterStartTick >= 0 && _editorStutterEndTick > _editorStutterStartTick
                ? _editorStutterEndTick.ToString(CultureInfo.InvariantCulture) : "PICK END";
        if (index == 2) return GetEditorStutterGeneratorTypeLabel();
        if (_editorStutterPattern)
        {
            if (index == 3) return FormatEditorStutterInput(EditorStutterInputField.PatternGapBeats, _editorPatternGapBeats);
            if (index == 4) return FormatEditorStutterInput(EditorStutterInputField.PatternHighBpm, _editorPatternHighBpm);
            if (index == 5) return FormatEditorStutterInput(EditorStutterInputField.PatternHighTimeBeats, _editorPatternHighTimeBeats);
            if (index == 6) return _editorPatternEqualSpacing ? "EQUAL" : "ADAPTIVE";
            if (index == 7) return _editorPatternIncludeHoldEnds ? "ON" : "OFF";
            if (index == 8) return _editorAutoAdjustBpm ? "AUTO ADJUST: ON" : "AUTO ADJUST: OFF";
            if (index == 9) return _editorPatternStartHigh ? "ON" : "OFF";
        }
        if (index == 3) return FormatEditorStutterInput(_editorStutterRamp ? EditorStutterInputField.RampStartBpm : EditorStutterInputField.SlowBpm,
            _editorStutterRamp ? _editorRampStartBpm : _editorStutterSlowBpm);
        if (index == 4) return _editorStutterRamp
            ? FormatEditorStutterInput(EditorStutterInputField.RampTargetBpm, _editorRampTargetBpm)
            : _editorStutterAlternate
                ? FormatEditorStutterInput(EditorStutterInputField.SlowTimeBeats, _editorStutterSlowTimeBeats)
                : FormatEditorStutterInput(EditorStutterInputField.PulseIntervalBeats, _editorStutterPulseIntervalBeats);
        if (index == 5) return _editorStutterRamp
            ? EditorRampResolutionLabels[Math.Clamp(_editorRampResolutionIndex, 0, EditorRampResolutionLabels.Length - 1)]
            : FormatEditorStutterInput(EditorStutterInputField.FastBpm, _editorStutterFastBpm);
        if (index == 6) return _editorStutterRamp
            ? (_editorAutoAdjustBpm ? "AUTO ADJUST: ON" : "AUTO ADJUST: OFF")
            : FormatEditorStutterInput(EditorStutterInputField.FastTimeBeats, _editorStutterFastTimeBeats);
        if (index == 7) return _editorStutterRamp ? "MOVE UP" : _editorStutterBalanced ? "BALANCED" : "FREE";
        if (index == 8) return _editorStutterRamp ? "MOVE DOWN" : (_editorAutoAdjustBpm ? "AUTO ADJUST: ON" : "AUTO ADJUST: OFF");
        return index switch { 10 => "GENERATE", 11 => "DELETE", 12 => "UNGROUP", _ => string.Empty };
    }

    private Dictionary<string, object?> BuildChartEditorInterfaceState(int width, int height)
    {
        var rightActions = new List<object?>();
        foreach (var id in GetVisibleEditorActionIds())
        {
            if (!IsEditorActionVisible(id)) continue;
            var label = id == EditorActionPlay
                ? _audio.IsLoading ? "WAIT" : _audioLoadFailed && _loadedMusicBytes is { Length: > 0 }
                    ? "ERROR" : _playing ? "PAUSE" : EditorActionLabels[id]
                : EditorActionLabels[id];
            var action = EditorUiItem($"right_{id}", label, "editor.action", id,
                selected: id == EditorActionSelect && _editorMenuSection == EditorMenuSection.Select,
                enabled: !(id is EditorActionUndo && _editorUndoStack.Count == 0) &&
                         !(id is EditorActionRedo && _editorRedoStack.Count == 0) &&
                         !(id == EditorActionPlay && IsEditorChartPlaybackBlocked && !_playing),
                toggle: id == EditorActionSelect);
            if (id == EditorActionDelete) action["variant"] = "danger";
            rightActions.Add(action);
        }

        var leftActions = new List<object?>();
        foreach (var id in EditorBottomLeftActionIds)
        {
            var label = id switch
            {
                EditorActionPlay => _audio.IsLoading ? "WAIT" : _audioLoadFailed && _loadedMusicBytes is { Length: > 0 }
                    ? "ERROR" : _playing ? "PAUSE" : "PLAY",
                EditorActionViewMode => _topDownViewEnabled ? "VIEW 2D" : "VIEW 3D",
                EditorActionEditorPreview => "PREVIEW",
                EditorActionGameplayMode => "AUTOPLAY",
                EditorActionExpand => _compact ? "COLLAPSED" : "EXPANDED",
                EditorActionBeatLines => "GRIDS",
                EditorActionAttributes => "ATTR",
                EditorActionTempoLines => "TEMPO LINES",
                EditorActionConstantScroll => "CONSTANT",
                EditorActionSnap => "SNAPS",
                EditorActionMetronome => "METRONOME",
                EditorActionPanels => "PANELS",
                EditorActionMeta => "INFO",
                EditorActionQuickSave => "SAVE",
                EditorActionSettings => "SETTINGS",
                _ => EditorActionLabels[id]
            };
            var selected = id switch
            {
                EditorActionPlay => _playing,
                EditorActionViewMode => _topDownViewEnabled,
                EditorActionEditorPreview => _editorPreviewMode,
                EditorActionGameplayMode => !_gameplayMode,
                EditorActionExpand => _compact,
                EditorActionBeatLines => _beatLines,
                EditorActionAttributes => _editorShowAttributes,
                EditorActionTempoLines => _tempoLines,
                EditorActionConstantScroll => _constantScroll,
                EditorActionSnap => _editorMenuSection == EditorMenuSection.Snap,
                EditorActionMetronome => _editorMenuSection == EditorMenuSection.Metronome,
                EditorActionPanels => _editorPanelsViewEnabled,
                EditorActionMeta => _editorMetaPanelOpen,
                _ => false
            };
            var toggle = id is EditorActionPlay or EditorActionViewMode or EditorActionExpand or EditorActionBeatLines or
                EditorActionAttributes or EditorActionPanels or EditorActionSnap or EditorActionTempoLines or EditorActionConstantScroll or
                EditorActionMetronome or EditorActionMeta or EditorActionEditorPreview or EditorActionGameplayMode;
            var leftAction = EditorUiItem($"left_{id}", label, "editor.action", id, selected,
                enabled: !(id == EditorActionExpand && !_topDownViewEnabled && _editorPanelsViewEnabled) &&
                         !(id == EditorActionPlay && IsEditorChartPlaybackBlocked && !_playing), toggle: toggle);
            if (id == EditorActionQuickSave && HasUnsavedEditorChanges)
                leftAction["variant"] = "warning";
            leftActions.Add(leftAction);
        }

        var tabs = new List<object?>();
        var activeRoot = GetEditorMenuRootSection();
        var tabLabels = new[] { "NOTES", "TOOLS", "BPM", "NOTE GROUPS", "SELECT" };
        for (var index = 0; index < tabLabels.Length; index++)
        {
            var target = index switch
            {
                0 => EditorMenuSection.Notes,
                1 => EditorMenuSection.Tools,
                2 => EditorMenuSection.Bpm,
                3 => EditorMenuSection.NoteGroups,
                _ => EditorMenuSection.Select
            };
            tabs.Add(EditorUiItem($"tab_{index}", tabLabels[index], "editor.tab", index,
                activeRoot == target));
        }

        var sectionName = _editorMenuSection.ToString().ToLowerInvariant();
        var children = new List<object?>();
        var childLabels = new List<object?>();
        var stutterPatterns = new List<object?>();
        if (_editorMenuSection == EditorMenuSection.Stutter &&
            !_editorStutterStartPlacementPending && !_editorStutterEndPlacementPending)
        {
            stutterPatterns.Add(EditorUiItem("stutter_pattern_pulse", "PULSE", "editor.stutter.pattern", "pulse",
                !_editorStutterAlternate && !_editorStutterRamp && !_editorStutterPattern, toggle: true));
            stutterPatterns.Add(EditorUiItem("stutter_pattern_alternate", "ALTERNATE", "editor.stutter.pattern", "alternate",
                _editorStutterAlternate && !_editorStutterRamp, toggle: true));
            stutterPatterns.Add(EditorUiItem("stutter_pattern_ramp", "RAMP", "editor.stutter.pattern", "ramp",
                _editorStutterRamp, toggle: true));
            stutterPatterns.Add(EditorUiItem("stutter_pattern_note_driven", "NOTE-DRIVEN", "editor.stutter.pattern", "note-driven",
                _editorStutterPattern, toggle: true));
        }
        for (var i = 0; i < GetEditorMenuChildCount(); i++)
        {
            if (_editorMenuSection == EditorMenuSection.Stutter && i == 2)
                continue;
            var enabled = !(_editorMenuSection == EditorMenuSection.Duration && i == 1 && GetSelectedEditorDurationTargets().Count == 0);
            var selected = (_editorMenuSection == EditorMenuSection.Snap && EditorSnapDivisors[i] == _editorSnapDivisor) ||
                           (_editorMenuSection == EditorMenuSection.SuperFlick && _editorSuperFlickTool != EditorSuperFlickTool.None) ||
                           (_editorMenuSection == EditorMenuSection.Notes && IsEditorNoteToolSelected(i)) ||
                           (_editorMenuSection == EditorMenuSection.Bpm && i == 1 && _editorAutoAdjustBpm) ||
                           (_editorMenuSection == EditorMenuSection.Tools && i == 8 && _editorAutoMergeLinks) ||
                           (_editorMenuSection == EditorMenuSection.Select && i == 1 && _editorSelectXSelected) ||
                           (_editorMenuSection == EditorMenuSection.Stutter &&
                            ((i == 6 && (_editorStutterPattern ? _editorPatternEqualSpacing : _editorStutterRamp && _editorAutoAdjustBpm)) ||
                             (i == 7 && (_editorStutterPattern ? _editorPatternIncludeHoldEnds : !_editorStutterRamp && _editorStutterBalanced)) ||
                             (i == 8 && !_editorStutterRamp && _editorAutoAdjustBpm) ||
                             (i == 9 && _editorStutterPattern && _editorPatternStartHigh)));
            var toggle = (_editorMenuSection == EditorMenuSection.Notes && i < 6) ||
                         (_editorMenuSection == EditorMenuSection.Bpm && i == 1) ||
                         (_editorMenuSection == EditorMenuSection.Tools && i == 8) ||
                         (_editorMenuSection == EditorMenuSection.Select && i == 1) ||
                         (_editorMenuSection == EditorMenuSection.Stutter &&
                          ((i == 6 && (_editorStutterRamp || _editorStutterPattern)) ||
                           (i == 7 && (_editorStutterPattern || !_editorStutterRamp)) ||
                           (i == 8 && !_editorStutterRamp) ||
                           (i == 9 && _editorStutterPattern)));
            var child = EditorUiItem($"child_{i}", GetEditorLuaChildLabel(i), "editor.child", i,
                selected: selected,
                enabled: enabled,
                kind: string.IsNullOrWhiteSpace(GetEditorMenuControlLabel(i)) ? "button" : GetEditorMenuControlLabel(i),
                toggle: toggle);
            if ((_editorMenuSection == EditorMenuSection.Bpm && i == 2) ||
                (_editorMenuSection == EditorMenuSection.Tools &&
                 string.Equals(GetEditorEditToolLabel(i), "REPLACE SELECTION", StringComparison.Ordinal)))
                child["variant"] = "warning";
            else if (_editorMenuSection == EditorMenuSection.Select && i == 2)
                child["variant"] = "success";
            children.Add(child);
            childLabels.Add(GetEditorMenuControlLabel(i));
        }

        var panelAttributes = new List<object?>();
        string AttributeColor(int attr) => attr switch
        {
            101 => "#FF3B30", 102 => "#FF9500", 103 => "#FFD60A", 104 => "#34C759",
            105 => "#30D1E8", 106 => "#007AFF", 107 => "#AF52DE", 108 => "#FF2D92",
            _ => "#FFFFFF"
        };
        for (var i = 0; i < 8; i++)
        {
            var attr = 101 + i;
            var item = EditorUiItem($"panel_attr_{attr}", attr.ToString(CultureInfo.InvariantCulture),
                "editor.panel_attr", attr, _editorPanelsSelectedAttr == attr && _editorPlacementEnabled);
            item["attribute_color"] = AttributeColor(attr);
            panelAttributes.Add(item);
        }

        var panelCopyDifficultyOptions = _editorPanelAnimationBankCopyAvailableSources
            .Select(code =>
            {
                var count = _editorDifficultyStates.TryGetValue(code, out var difficultyState)
                    ? difficultyState.Chart.Events.Count(IsEditorPanelAnimationTrackEvent)
                    : 0;
                var item = EditorUiItem($"panel_copy_difficulty_{code}",
                    $"{GetEditorDifficultyName(code).ToUpperInvariant()}  ·  {count} NOTES",
                    "editor.panel_copy_bank.source", code,
                    string.Equals(code, _editorPanelAnimationBankCopySourceCode, StringComparison.OrdinalIgnoreCase));
                item["note_count"] = count;
                return (object?)item;
            }).ToList();

        var snapOptions = EditorSnapDivisors.Select((divisor, index) =>
            (object?)EditorUiItem($"snap_{index}", $"1/{divisor}", "editor.snap", divisor, divisor == _editorSnapDivisor)).ToList();
        var metronomeOptions = EditorMetronomeDivisors.Select((divisor, index) =>
            (object?)EditorUiItem($"metro_{index}", GetEditorMetronomeLabel(divisor), "editor.metronome", divisor, divisor == _editorMetronomeDivisor)).ToList();

        var problems = new List<object?>();
        var diagnosticsReady = !_editorDiagnosticsDirty && ReferenceEquals(_editorDiagnosticsChart, _chart);
        var errorCount = diagnosticsReady ? _editorProblemErrorCount : 0;
        var warningCount = diagnosticsReady ? _editorProblemWarningCount : 0;
        var problemCount = diagnosticsReady ? _editorProblems.Count : 0;
        var problemWindowRows = GetEditorProblemsScrollWindowRows(width, height);
        var problemStart = diagnosticsReady && _editorProblemsExpanded
            ? Math.Clamp(GetEditorProblemsScrollFirstRow(width, height), 0,
                Math.Max(0, problemCount - problemWindowRows))
            : 0;
        var problemEnd = diagnosticsReady && _editorProblemsExpanded
            ? Math.Min(problemCount, problemStart + problemWindowRows + 1)
            : 0;
        for (var i = problemStart; i < problemEnd; i++)
        {
            var issue = _editorProblems[i];
            problems.Add(new Dictionary<string, object?>
            {
                ["label"] = (issue.Track >= 0 ? $"Tick {issue.Tick} · Track {issue.Track}: " : $"Tick {issue.Tick}: ") + issue.Message,
                ["warning"] = issue.IsWarning,
                ["index"] = i
            });
        }

        var currentTick = _tempo?.SecondsToTick(_playSeconds) ?? 0.0;
        // The Info panel is a relatively expensive part of the editor state: media
        // rows probe the filesystem and metadata rows allocate nested dictionaries.
        // Do not build any of it while the panel is closed.
        var metaPanelOpen = _editorMetaPanelOpen;
        var activeDifficultyCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName);
        var metaDifficultyHasChart = metaPanelOpen && HasEditorDifficultyChartKnown(activeDifficultyCode);
        // STATS performs a chart-wide, route-aware analysis. Reuse its last
        // completed snapshot during playback, including after edits. If this
        // chart has never had Stats opened, the first request builds one snapshot
        // so the tab is never replaced by an empty/paused-only placeholder; later
        // frames reuse the cached result rather than repeating route lookups.
        var metaStats = metaPanelOpen &&
                        string.Equals(_editorMetaCategory, "STATS", StringComparison.OrdinalIgnoreCase) && _chart is not null
            ? GetEditorMetaStatsDataForUi()
            : null;
        IReadOnlyList<(string Label, string Value)> rows = metaPanelOpen
            ? GetEditorMetaRows(currentTick, metaStats, metaDifficultyHasChart)
            : Array.Empty<(string Label, string Value)>();
        var bpmInputMetrics = GetEditorTextFieldMetrics(_editorBpmInputText, _editorBpmInputCaretIndex, _editorBpmSelectionAnchor);
        var durationInputText = GetEditorDurationFieldDisplayText();
        var durationInputMetrics = GetEditorTextFieldMetrics(durationInputText, _editorDurationInputCaretIndex, _editorDurationSelectionAnchor);
        var stutterInputMetrics = GetEditorTextFieldMetrics(_editorStutterInputText,
            _editorStutterInputCaretIndex, _editorStutterSelectionAnchor);
        // The Default skin measures single-line editor fields in Lua using the
        // exact font and size it draws. Supply UTF-8 byte offsets for the active
        // caret/selection so the skin can do the same for BPM, duration and
        // stutter fields instead of reusing host metrics measured at another size.
        var bpmInputCaretByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorBpmInputText[..Math.Clamp(_editorBpmInputCaretIndex, 0, _editorBpmInputText.Length)]);
        var bpmInputAnchorByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorBpmInputText[..Math.Clamp(_editorBpmSelectionAnchor, 0, _editorBpmInputText.Length)]);
        var durationInputCaretByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            durationInputText[..Math.Clamp(_editorDurationInputCaretIndex, 0, durationInputText.Length)]);
        var durationInputAnchorByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            durationInputText[..Math.Clamp(_editorDurationSelectionAnchor, 0, durationInputText.Length)]);
        var stutterInputCaretByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorStutterInputText[..Math.Clamp(_editorStutterInputCaretIndex, 0, _editorStutterInputText.Length)]);
        var stutterInputAnchorByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorStutterInputText[..Math.Clamp(_editorStutterSelectionAnchor, 0, _editorStutterInputText.Length)]);
        var previewStartCaretByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorPreviewStartText[..Math.Clamp(_editorPreviewStartCaret, 0, _editorPreviewStartText.Length)]);
        var previewStartAnchorByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorPreviewStartText[..Math.Clamp(_editorPreviewStartSelectionAnchor, 0, _editorPreviewStartText.Length)]);
        var previewEndCaretByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorPreviewEndText[..Math.Clamp(_editorPreviewEndCaret, 0, _editorPreviewEndText.Length)]);
        var previewEndAnchorByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorPreviewEndText[..Math.Clamp(_editorPreviewEndSelectionAnchor, 0, _editorPreviewEndText.Length)]);
        var visualizerCaretByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorVisualizerEditingText[..Math.Clamp(_editorVisualizerEditingCaret, 0, _editorVisualizerEditingText.Length)]);
        var visualizerSelectionStartByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorVisualizerEditingText[..Math.Clamp(Math.Min(_editorVisualizerEditingCaret,
                _editorVisualizerEditingSelectionAnchor), 0, _editorVisualizerEditingText.Length)]);
        var visualizerSelectionEndByteIndex = System.Text.Encoding.UTF8.GetByteCount(
            _editorVisualizerEditingText[..Math.Clamp(Math.Max(_editorVisualizerEditingCaret,
                _editorVisualizerEditingSelectionAnchor), 0, _editorVisualizerEditingText.Length)]);
        var stutterInputChild = _editorStutterInputField switch
        {
            EditorStutterInputField.RampStartBpm or EditorStutterInputField.SlowBpm or
                EditorStutterInputField.PatternGapBeats => 3,
            EditorStutterInputField.RampTargetBpm or EditorStutterInputField.SlowTimeBeats or
                EditorStutterInputField.PulseIntervalBeats or EditorStutterInputField.PatternHighBpm => 4,
            EditorStutterInputField.FastBpm or EditorStutterInputField.PatternHighTimeBeats => 5,
            EditorStutterInputField.FastTimeBeats => 6,
            _ => -1
        };
        // The Lua renderer owns variable-height text layout for normal metadata
        // categories and already caches those layouts per row. Recomputing the same
        // wraps/measured line counts in C# on the first INFO frame duplicated the
        // most expensive part of opening the panel. Keep C# layout only for the
        // fixed MEDIA/TEST pages and the native fallback renderer.
        var luaOwnsMetaLayout = _chartEditorInterfaceRuntime.IsLoaded &&
            _chartEditorInterfaceRuntime.LastError is null &&
            !string.Equals(_editorMetaCategory, "MEDIA", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(_editorMetaCategory, "TEST", StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<EditorMetaRowLayout> metaRowLayouts = metaPanelOpen && !luaOwnsMetaLayout
            ? GetEditorMetaRowLayouts(rows, width, height)
            : Array.Empty<EditorMetaRowLayout>();
        var metaVisibleRows = metaPanelOpen && metaRowLayouts.Count > 0
            ? GetEditorMetaVisibleRowCount(metaRowLayouts, width, height)
            : 0;
        var metaScrollMaximum = metaPanelOpen && !luaOwnsMetaLayout
            ? GetEditorMetaMaxScrollOffset(metaRowLayouts, width, height)
            : 0.0;
        // The MEDIA tab's PREVIEW row contains a live playback timecode. Rebuild
        // its small row objects while playback is active instead of returning the
        // cached UI dictionaries, which would freeze the displayed value.
        var liveMediaPreviewPlaying =
            string.Equals(_editorMetaCategory, "MEDIA", StringComparison.OrdinalIgnoreCase) &&
            _editorPreviewPlayer?.IsPlaying == true;
        var canCacheMetaUiRows = metaPanelOpen &&
            _editorMetaEditingField is null && !_editorMetaBbCodeStripOpen && _chart is not null &&
            !liveMediaPreviewPlaying;
        var metaUiRowsCacheKey = canCacheMetaUiRows
            ? new EditorMetaUiRowsCacheKey(
                _chart!, _editorRecoveryRevision, _editorMetaCategory, rows,
                activeDifficultyCode, IsEditorDifficultyEnabled(activeDifficultyCode),
                _editorCustomJudgementWindowsEnabled, _editorElementDropdownOpen,
                _chart!.Element ?? string.Empty)
            : (EditorMetaUiRowsCacheKey?)null;
        IReadOnlyList<object?> metaRows;
        if (canCacheMetaUiRows && _editorMetaUiRowsCacheKey == metaUiRowsCacheKey &&
            _editorMetaUiRowsCache is not null)
        {
            metaRows = _editorMetaUiRowsCache;
        }
        else
        {
            metaRows = rows.Select((row, index) =>
            {
                var fieldKey = GetEditorMetaFieldKey(row.Label);
                var editing = fieldKey is not null &&
                    string.Equals(fieldKey, _editorMetaEditingField, StringComparison.OrdinalIgnoreCase);
                var value = editing ? _editorMetaInputText : row.Value;
                var kind = fieldKey is not null ? "text" : row.Label switch
                {
                    "ELEMENT" or "CUSTOM JUDGEMENT WINDOWS" => "toggle",
                    "DELETE DIFFICULTY" => "danger",
                    "MUSIC" or "VIDEO" => "picker",
                    _ => "readonly"
                };
                var selected = row.Label switch
                {
                    "ELEMENT" => _editorElementDropdownOpen,
                    "DIFFICULTY" => IsEditorDifficultyEnabled(_editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName)),
                    "CUSTOM JUDGEMENT WINDOWS" => _editorCustomJudgementWindowsEnabled,
                    _ => false
                };
                var item = new Dictionary<string, object?>
                {
                    ["label"] = row.Label,
                    ["value"] = value,
                    ["index"] = index,
                    ["kind"] = kind,
                    ["editable"] = fieldKey is not null,
                    ["editing"] = editing,
                    ["selected"] = selected,
                    ["user_text"] = BbCodeTextRenderer.IsSupportedMetadataField(fieldKey),
                    ["bbcode_strip_open"] = editing &&
                        _editorMetaBbCodeStripOpen &&
                        BbCodeTextRenderer.IsSupportedMetadataField(fieldKey) &&
                        string.Equals(_editorMetaBbCodeStripField, fieldKey, StringComparison.OrdinalIgnoreCase)
                };
                if (metaStats is not null && IsEditorMetaStatsBankHeaderRow(row.Label))
                {
                    item["stats_kind"] = "bank_header";
                    item["stats_columns"] = new object?[]
                    {
                        new Dictionary<string, object?> { ["label"] = "1K" },
                        new Dictionary<string, object?> { ["label"] = "2K" },
                        new Dictionary<string, object?> { ["label"] = "3K" }
                    };
                }
                else if (metaStats is not null && IsEditorMetaStatsBankRow(row.Label))
                {
                    string[] statsValues = row.Label switch
                    {
                        "NOTES" => new[] { metaStats.Notes.OneK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.Notes.TwoK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.Notes.ThreeK.ToString("N0", CultureInfo.InvariantCulture) },
                        "TAP" => new[] { metaStats.Taps.OneK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.Taps.TwoK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.Taps.ThreeK.ToString("N0", CultureInfo.InvariantCulture) },
                        "HOLD" => new[] { metaStats.Holds.OneK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.Holds.TwoK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.Holds.ThreeK.ToString("N0", CultureInfo.InvariantCulture) },
                        "VIBRATO" => new[] { metaStats.Vibratos.OneK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.Vibratos.TwoK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.Vibratos.ThreeK.ToString("N0", CultureInfo.InvariantCulture) },
                        "LINK SEGMENTS / POINTS" => new[]
                        {
                            $"{metaStats.LinkSegments.OneK:N0} / {metaStats.LinkPoints.OneK:N0}",
                            $"{metaStats.LinkSegments.TwoK:N0} / {metaStats.LinkPoints.TwoK:N0}",
                            $"{metaStats.LinkSegments.ThreeK:N0} / {metaStats.LinkPoints.ThreeK:N0}"
                        },
                        "FLICK" => new[] { metaStats.Flicks.OneK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.Flicks.TwoK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.Flicks.ThreeK.ToString("N0", CultureInfo.InvariantCulture) },
                        "SUPERFLICK" => new[] { metaStats.SuperFlicks.OneK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.SuperFlicks.TwoK.ToString("N0", CultureInfo.InvariantCulture),
                            metaStats.SuperFlicks.ThreeK.ToString("N0", CultureInfo.InvariantCulture) },
                        _ => new[] { "0", "0", "0" }
                    };
                    item["stats_kind"] = "bank";
                    item["stats_columns"] = new object?[]
                    {
                        new Dictionary<string, object?> { ["value"] = statsValues[0] },
                        new Dictionary<string, object?> { ["value"] = statsValues[1] },
                        new Dictionary<string, object?> { ["value"] = statsValues[2] }
                    };
                }
                else if (metaStats is not null && IsEditorMetaStatsComboRow(row.Label))
                {
                    item["stats_kind"] = "combo";
                    item["combo_total"] = metaStats.ComboTotal;
                    item["combo_items"] = new object?[]
                    {
                        new Dictionary<string, object?> { ["label"] = "TAP", ["count"] = metaStats.ComboTaps },
                        new Dictionary<string, object?> { ["label"] = "HOLD", ["count"] = metaStats.ComboHolds },
                        new Dictionary<string, object?> { ["label"] = "VIBRATO", ["count"] = metaStats.ComboVibratos },
                        new Dictionary<string, object?> { ["label"] = "LINK", ["count"] = metaStats.ComboLinks },
                        new Dictionary<string, object?> { ["label"] = "FLICK", ["count"] = metaStats.ComboFlicks },
                        new Dictionary<string, object?> { ["label"] = "SUPERFLICK", ["count"] = metaStats.ComboSuperFlicks }
                    };
                }
                if (row.Label == "ELEMENT")
                {
                    // The element picker is a neutral control; show the current element
                    // color only as its side accent, including while the list is open.
                    var element = (_chart?.Element ?? string.Empty).Trim().ToUpperInvariant();
                    item["variant"] = "secondary";
                    item["element_color"] = element switch
                    {
                        "DANCER" => "#F87171",
                        "VOCAL" => "#60A5FA",
                        "SESSION" => "#34D399",
                        _ => "#6B7280"
                    };
                    item["element_hover_color"] = element switch
                    {
                        "DANCER" => "#FDA4AF",
                        "VOCAL" => "#93C5FD",
                        "SESSION" => "#6EE7B7",
                        _ => "#9CA3AF"
                    };
                }
                if (editing)
                {
                    var caretIndex = Math.Clamp(_editorMetaInputCaretIndex, 0, value.Length);
                    var anchorIndex = Math.Clamp(_editorMetaSelectionAnchor, 0, value.Length);
                    var metrics = GetEditorTextFieldMetrics(value, caretIndex, anchorIndex);
                    item["caret_offset"] = metrics.CaretOffset;
                    item["selection_offset"] = metrics.SelectionOffset;
                    item["selection_width"] = metrics.SelectionWidth;
                    item["text_width"] = metrics.TextWidth;
                    // Lua works with UTF-8 byte offsets. Providing byte indices lets a
                    // wrapped active field place its caret and selection on the correct
                    // line rather than treating the whole value as one horizontal line.
                    item["caret_byte_index"] = System.Text.Encoding.UTF8.GetByteCount(value[..caretIndex]);
                    item["anchor_byte_index"] = System.Text.Encoding.UTF8.GetByteCount(value[..anchorIndex]);
                }
                return (object?)item;
            }).ToList();
            if (canCacheMetaUiRows)
            {
                _editorMetaUiRowsCacheKey = metaUiRowsCacheKey;
                _editorMetaUiRowsCache = metaRows;
            }
            else
            {
                _editorMetaUiRowsCacheKey = null;
                _editorMetaUiRowsCache = null;
            }
        }
        IReadOnlyList<object?> metaCategories = metaPanelOpen
            ? EditorMetaCategories.Select((category, index) =>
                (object?)EditorUiItem($"meta_category_{index}", category, "editor.meta.category", index,
                    string.Equals(category, _editorMetaCategory, StringComparison.OrdinalIgnoreCase))).ToList()
            : Array.Empty<object?>();
        Dictionary<string, object?> ElementOption(string id, string label, int index, string variant)
        {
            var option = EditorUiItem(id, label, "editor.meta.element_option", index,
                string.Equals(_chart?.Element, label, StringComparison.OrdinalIgnoreCase));
            option["variant"] = "secondary";
            option["element_color"] = index switch
            {
                0 => "#F87171",
                1 => "#60A5FA",
                _ => "#34D399"
            };
            option["element_hover_color"] = index switch
            {
                0 => "#FDA4AF",
                1 => "#93C5FD",
                _ => "#6EE7B7"
            };
            return option;
        }
        IReadOnlyList<object?> difficulties = metaPanelOpen
            ? EditorDifficultyCodes.Select((code, index) =>
            {
                var item = EditorUiItem($"difficulty_{index}", GetEditorDifficultyName(code).ToUpperInvariant(), "editor.difficulty", index,
                    string.Equals(code, _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName), StringComparison.OrdinalIgnoreCase));
                item["enabled"] = true;
                item["variant"] = "secondary";
                return (object?)item;
            }).ToList()
            : Array.Empty<object?>();
        IReadOnlyList<object?> exportOptions = metaPanelOpen
            ? Enumerable.Range(0, GetEditorMetaExportOptionCount()).Select(index =>
            {
                var option = GetEditorMetaExportOption(index);
                var item = EditorUiItem($"meta_export_{index}", option.Label, "editor.meta.export_option", index);
                item["description"] = option.Description;
                item["variant"] = "secondary";
                return (object?)item;
            }).ToList()
            : Array.Empty<object?>();

        var previewState = EnsureEditorPreviewGearState();
        SyncEditorPreviewBankIndicators(previewState);
        var intended = _gear?.AtTick((int)Math.Floor(currentTick), includeTickChanges: true) ?? new GearState();
        var banks = new List<object?>();
        foreach (var side in Sides)
        foreach (var bank in EditorBankNames)
        {
            var active = GearTimeline.ActiveBankForSide(previewState, side);
            var authored = GearTimeline.ActiveBankForSide(intended, side);
            var bounds = GetEditorBankIndicatorBounds(side, bank, width, height);
            var item = EditorUiItem($"bank_{side}_{bank}", bank switch { "Forward" => "1K", "Center" => "2K", _ => "3K" },
                "editor.bank", $"{side}|{bank}",
                string.Equals(active, bank, StringComparison.OrdinalIgnoreCase));
            var intendedBank = string.Equals(authored, bank, StringComparison.OrdinalIgnoreCase);
            var isAlternateSelected = string.Equals(active, bank, StringComparison.OrdinalIgnoreCase) &&
                                      !string.Equals(active, authored, StringComparison.OrdinalIgnoreCase);
            item["intended"] = intendedBank;
            item["locked"] = string.Equals(active, bank, StringComparison.OrdinalIgnoreCase) &&
                              IsEditorPreviewBankLocked(side);
            item["variant"] = isAlternateSelected ? "danger" : intendedBank
                ? (item["selected"] is true ? "success" : "warning")
                : "secondary";
            item["x"] = bounds.X;
            item["y"] = bounds.Y;
            item["width"] = bounds.Width;
            item["height"] = bounds.Height;
            item["intended"] = string.Equals(authored, bank, StringComparison.OrdinalIgnoreCase);
            banks.Add(item);
        }
        var timelineRoutes = BuildEditorTimelineTraceRoutes(_playSeconds);

        var diagnosticsPending = IsEditorDiagnosticsPendingForCurrentChart();
        var diagnosticsPreparing = IsEditorDiagnosticsPreparingForCurrentChart();
        var summary = !diagnosticsReady
            ? _playing && _editorDiagnosticsTask is null ? "Chart checks will run when playback pauses…" :
                diagnosticsPreparing ? "Preparing chart checks…" : diagnosticsPending ? "Checking chart…" : "Open to refresh chart checks."
            : (errorCount, warningCount) switch
            {
                (0, 0) => "No problems found in this chart.",
                (0, 1) => "1 warning.",
                (0, _) => $"{warningCount} warnings.",
                (1, 0) => "1 gameplay error needs to be fixed.",
                (_, 0) => $"{errorCount} gameplay errors need to be fixed.",
                (1, _) => $"1 gameplay error · {warningCount} warning(s)",
                _ => $"{errorCount} gameplay errors · {warningCount} warning(s)"
            };
        var hudTick = _tempo?.SecondsToTick(_playSeconds) ?? 0.0;
        var hudGear = _gear?.AtTick((int)Math.Floor(hudTick), includeTickChanges: true) ?? new GearState();
        var hudBpm = _tempo?.BpmAt(hudTick) ?? 0.0;
        var hudSelection = _selectedEventKey.HasValue
            ? GetSelectedEventHudText()
            : _selectedBeatTick.HasValue
                ? $"SELECTED 1/4 BEAT   tick {_selectedBeatTick.Value}  track {_selectedBeatTrack?.ToString(CultureInfo.InvariantCulture) ?? "?"}"
                : "Click a note or lane to inspect its tick and track";
        var scoreDebugLines = _scoreDebugEnabled && _scoreEntries.Count > 0
            ? GetScoreDebugText(hudGear, hudTick).Split('\n').Cast<object?>().ToList()
            : new List<object?>();
        var superFlickDebugLines = new List<object?>();
        if (_superFlickDebugEnabled)
        {
            superFlickDebugLines.Add($"SUPER FLICK DEBUG (F9 off)  log: {_superFlickDebugPath}");
            superFlickDebugLines.AddRange(_superFlickDebugRecent.Take(8)
                .Select(line => line.Length > 150 ? line[^150..] : line)
                .Cast<object?>());
        }
        var auxDebugLines = new List<object?>();
        var auxDebugTitle = string.Empty;
        var auxDebugCursor = string.Empty;
        if (_showAuxTrackDebug && _chart is not null)
        {
            const int maxAuxEvents = 12;
            var currentAuxTick = Math.Max(0.0, currentTick);
            var auxEvents = _chart.Events
                .Where(ev => ev.Track >= 12 && ev.Tick >= currentAuxTick - 1e-6)
                .OrderBy(ev => ev.Tick)
                .ThenBy(ev => ev.Track)
                .ThenBy(ev => ev.EventIndex)
                .Take(maxAuxEvents)
                .ToArray();
            auxDebugTitle = $"AUX TRACKS 12+ · NEXT {auxEvents.Length}/{maxAuxEvents}";
            auxDebugCursor = $"current tick {currentAuxTick:0.###}   total {_chart.Events.Count(ev => ev.Track >= 12)}";
            foreach (var ev in auxEvents)
            {
                var line = ev.RawType == 1
                    ? $"tick {ev.Tick,7}  tr{ev.Track:D2}  ref{ev.TypeIndex:D2}  type1  attr{ev.Attr}" +
                      (ev.Duration != 6 ? $"  dur{ev.Duration}" : string.Empty)
                    : $"tick {ev.Tick,7}  tr{ev.Track:D2}  ref{ev.TypeIndex:D2}  type{ev.RawType}  value{ev.Value:0.###}";
                auxDebugLines.Add(new Dictionary<string, object?>
                {
                    ["label"] = line,
                    ["active"] = ev.RawType == 1
                });
            }
        }
        var previewStartMetrics = _editorPreviewFocusedField == 0
            ? GetEditorTextFieldMetrics(_editorPreviewStartText, _editorPreviewStartCaret, _editorPreviewStartSelectionAnchor)
            : (CaretOffset: 0d, SelectionOffset: 0d, SelectionWidth: 0d, TextWidth: 0d);
        var previewEndMetrics = _editorPreviewFocusedField == 1
            ? GetEditorTextFieldMetrics(_editorPreviewEndText, _editorPreviewEndCaret, _editorPreviewEndSelectionAnchor)
            : (CaretOffset: 0d, SelectionOffset: 0d, SelectionWidth: 0d, TextWidth: 0d);
        var visualizerInputMetrics = _editorVisualizerEditingField is not null
            ? GetEditorTextFieldMetrics(_editorVisualizerEditingText, _editorVisualizerEditingCaret,
                _editorVisualizerEditingSelectionAnchor, "Roboto-Medium.ttf")
            : (CaretOffset: 0d, SelectionOffset: 0d, SelectionWidth: 0d, TextWidth: 0d);
#if TSC_PUBLISH
        const string editorControls = "EDITOR: Ctrl+S TSC  Ctrl+Shift+S ARES. Select a tool and tap a lane to place notes.";
#else
        const string editorControls = "EDITOR: Ctrl+S TSC  Ctrl+Shift+S ARES  Ctrl+Alt+S FPK. Select a tool and tap a lane to place notes.";
#endif

        var state = new Dictionary<string, object?>
        {
            ["actions_right"] = rightActions,
            ["actions_left"] = leftActions,
            ["tabs"] = tabs,
            ["section"] = sectionName,
            ["root_section"] = activeRoot.ToString().ToLowerInvariant(),
            ["menu_title"] = GetEditorLuaMenuTitle(),
            ["children"] = children,
            ["control_labels"] = childLabels,
            ["stutter_patterns"] = stutterPatterns,
            ["stutter_pattern_current"] = GetEditorStutterGeneratorTypeLabel(),
            ["stutter_pattern_dropdown_open"] = _editorStutterPatternDropdownOpen,
            ["stutter_pattern_toggle"] = EditorUiItem("stutter_pattern_dropdown",
                GetEditorStutterGeneratorTypeLabel(), "editor.stutter.pattern", "toggle",
                _editorStutterPatternDropdownOpen, toggle: true),
            ["note_groups"] = BuildEditorNoteGroupMenuItems(),
            ["note_group_actions"] = BuildEditorNoteGroupActions(),
            ["note_groups_scroll"] = _editorNoteGroupsScroll.Position,
            ["note_groups_scroll_max"] = GetEditorNoteGroupScrollMaximum(),
            ["note_group_edit_mode"] = _editorNoteGroupEditMode,
            ["menu_width"] = _editorMenuSection switch
            {
                EditorMenuSection.Stutter when _editorStutterStartPlacementPending || _editorStutterEndPlacementPending => 300f,
                EditorMenuSection.Stutter => 620f,
                EditorMenuSection.Tools => 440f,
                EditorMenuSection.NoteGroups => 520f,
                _ => (float)_chartEditorInterfaceLayout.ToolbarWidth
            },
            ["panels_view"] = _editorPanelsViewEnabled,
            ["connector_active"] = _editorConnectorMode,
            ["panel_connector"] = EditorUiItem("panel_connector", "CONNECTOR", "editor.panel_connector", null, _editorConnectorMode),
            ["panel_select"] = EditorUiItem("panel_select", "SELECT", "editor.panel_select", null, _editorMenuSection == EditorMenuSection.Select),
            ["panel_duration"] = EditorUiItem("panel_duration", "DURATION", "editor.panel_duration", null, _editorMenuSection == EditorMenuSection.Duration),
            ["panel_replace"] = EditorUiItem("panel_replace", "REPLACE SELECTION", "editor.panel_replace"),
            ["panel_attributes"] = panelAttributes,
            ["panel_copy_bank_button"] = EditorUiItem("panel_copy_bank_button", "COPY FROM DIFFICULTY",
                "editor.panel_copy_bank.open"),
            ["panel_copy_bank_modal_open"] = _editorPanelAnimationBankCopyModalOpen,
            ["panel_copy_bank_sources"] = panelCopyDifficultyOptions,
            ["panel_copy_bank_selected_source"] = _editorPanelAnimationBankCopySourceCode ?? string.Empty,
            ["panel_copy_bank_selected_source_name"] = string.IsNullOrWhiteSpace(_editorPanelAnimationBankCopySourceCode)
                ? string.Empty : GetEditorDifficultyName(_editorPanelAnimationBankCopySourceCode),
            ["panel_copy_bank_preserve_timing"] = _editorPanelAnimationBankCopyPreserveTiming,
            ["snap_options"] = snapOptions,
            ["metronome_options"] = metronomeOptions,
            ["scroll_speed"] = $"{_projection.ScrollSpeedScale:0.00}x",
            ["playing"] = _playing,
            ["play_seconds"] = _playSeconds,
            ["duration_seconds"] = ChartDuration(),
            ["play_label"] = FormatEditorTimestamp(_playSeconds),
            ["duration_label"] = FormatEditorTimestamp(ChartDuration()),
            ["timeline_marks"] = Enumerable.Range(0, 5)
                .Select(index => (object?)FormatEditorTimestamp(ChartDuration() * index / 4.0)).ToList(),
            ["timeline_actual_route"] = timelineRoutes.Actual,
            ["timeline_intended_route"] = timelineRoutes.Intended,
            ["timeline_forecast_route"] = timelineRoutes.Forecast,
            ["bpm_input_focused"] = _editorMenuSection == EditorMenuSection.Bpm && _editorBpmInputFocused,
            ["duration_input_focused"] = _editorMenuSection == EditorMenuSection.Duration && _editorDurationInputFocused,
            ["bpm_input_caret_offset"] = bpmInputMetrics.CaretOffset,
            ["bpm_input_selection_offset"] = bpmInputMetrics.SelectionOffset,
            ["bpm_input_selection_width"] = bpmInputMetrics.SelectionWidth,
            ["bpm_input_text_width"] = bpmInputMetrics.TextWidth,
            ["bpm_input_caret_byte_index"] = bpmInputCaretByteIndex,
            ["bpm_input_anchor_byte_index"] = bpmInputAnchorByteIndex,
            ["duration_input_caret_offset"] = durationInputMetrics.CaretOffset,
            ["duration_input_selection_offset"] = durationInputMetrics.SelectionOffset,
            ["duration_input_selection_width"] = durationInputMetrics.SelectionWidth,
            ["duration_input_text_width"] = durationInputMetrics.TextWidth,
            ["duration_input_caret_byte_index"] = durationInputCaretByteIndex,
            ["duration_input_anchor_byte_index"] = durationInputAnchorByteIndex,
            ["stutter_ramp"] = _editorStutterRamp,
            ["stutter_pattern"] = _editorStutterPattern,
            ["stutter_input_focused"] = _editorStutterInputField != EditorStutterInputField.None,
            ["stutter_input_child"] = stutterInputChild,
            ["stutter_input_caret_offset"] = stutterInputMetrics.CaretOffset,
            ["stutter_input_selection_offset"] = stutterInputMetrics.SelectionOffset,
            ["stutter_input_selection_width"] = stutterInputMetrics.SelectionWidth,
            ["stutter_input_text_width"] = stutterInputMetrics.TextWidth,
            ["stutter_input_caret_byte_index"] = stutterInputCaretByteIndex,
            ["stutter_input_anchor_byte_index"] = stutterInputAnchorByteIndex,
            ["hud_visible"] = !_hideDebugHud,
            ["hud_line"] = $"{FormatEditorProgressTimestamp(_playSeconds)} / {FormatEditorProgressTimestamp(ChartDuration())}   tick {hudTick:0}   BPM {hudBpm:0.##}",
            ["selection_line"] = hudSelection,
            ["selection_active"] = _selectedEventKey.HasValue || _selectedBeatTick.HasValue,
            ["play_status"] = (_gameplayMode ? "GAMEPLAY " : "AUTO ") + (_playing ? "PLAYING" : "PAUSED"),
            ["editor_controls"] = editorControls,
            ["source_name"] = _sourceName ?? string.Empty,
            ["status_message"] = _statusMessage ?? string.Empty,
            ["score_debug_lines"] = scoreDebugLines,
            ["super_flick_debug_lines"] = superFlickDebugLines,
            ["aux_debug_visible"] = _showAuxTrackDebug && _chart is not null,
            ["aux_debug_title"] = auxDebugTitle,
            ["aux_debug_cursor"] = auxDebugCursor,
            ["aux_debug_empty"] = auxDebugLines.Count == 0,
            ["aux_debug_lines"] = auxDebugLines,
            ["meta_open"] = _editorMetaPanelOpen,
            ["meta_title"] = "SONG / CHART META",
            ["meta_panel_width"] = _chartEditorInterfaceLayout.MetadataPanelWidth,
            ["meta_panel_margin"] = _chartEditorInterfaceLayout.MetadataPanelMargin,
            ["meta_category"] = _editorMetaCategory,
            ["meta_categories"] = metaCategories,
            ["meta_difficulties"] = difficulties,
            ["meta_rows"] = metaRows,
            ["meta_music_audio_available"] = _editorOriginalMusicSourceBytes is { Length: > 0 },
            ["meta_music_volume"] = _editorMusicVolumePercent,
            ["meta_music_volume_pending"] = _editorMusicVolumePendingPercent,
            ["meta_video_available"] = HasEditorMediaResource("video"),
            ["background_video_import_settings_open"] = _editorBackgroundVideoImportSettingsOpen,
            ["background_video_import_file_name"] = _editorBackgroundVideoImportFileName,
            ["background_video_import_quality"] = _editorBackgroundVideoImportQuality,
            ["background_video_import_format"] = _editorBackgroundVideoImportFormat,
            ["background_video_import_source_fps"] = GetEditorBackgroundVideoImportSourceFrameRateLabel(),
            ["background_video_import_output_fps"] = FormatEditorVideoFrameRate(_editorBackgroundVideoImportFrameRate),
            ["background_video_import_max_fps"] = FormatEditorVideoFrameRate(GetEditorBackgroundVideoImportMaximumFrameRate()),
            ["background_video_import_source_resolution"] = GetEditorBackgroundVideoImportSourceResolutionLabel(),
            ["background_video_import_output_height"] = _editorBackgroundVideoImportHeight,
            ["background_video_import_max_height"] = GetEditorBackgroundVideoImportMaximumHeight(),
            ["meta_preview_video_export_enabled"] = CanExportEditorPreviewVideo(),
            ["meta_preview_visualizer_enabled"] = CanPreviewEditorVideoVisualizer(),
            ["visualizer_settings_open"] = _editorVisualizerSettingsOpen,
            ["visualizer_export_enabled"] = CanExportEditorPreviewVideo(),
            ["visualizer_editing_field"] = _editorVisualizerEditingField ?? string.Empty,
            ["visualizer_editing_text"] = _editorVisualizerEditingText,
            ["visualizer_editing_caret"] = _editorVisualizerEditingCaret,
            ["visualizer_editing_selection_start"] = Math.Min(_editorVisualizerEditingCaret, _editorVisualizerEditingSelectionAnchor),
            ["visualizer_editing_selection_end"] = Math.Max(_editorVisualizerEditingCaret, _editorVisualizerEditingSelectionAnchor),
            ["visualizer_editing_caret_byte_index"] = visualizerCaretByteIndex,
            ["visualizer_editing_selection_start_byte_index"] = visualizerSelectionStartByteIndex,
            ["visualizer_editing_selection_end_byte_index"] = visualizerSelectionEndByteIndex,
            ["visualizer_editing_caret_offset"] = visualizerInputMetrics.CaretOffset,
            ["visualizer_editing_selection_offset"] = visualizerInputMetrics.SelectionOffset,
            ["visualizer_editing_selection_width"] = visualizerInputMetrics.SelectionWidth,
            ["visualizer_editing_text_width"] = visualizerInputMetrics.TextWidth,
            ["visualizer_preview_ready"] = CanPreviewEditorVideoVisualizer(),
            ["visualizer_preview_playing"] = _editorVisualizerPreviewPlayer?.IsPlaying == true,
            ["visualizer_gain"] = GetEditorPreviewVideoVisualizerGain(),
            ["visualizer_bar_count"] = GetEditorPreviewVideoVisualizerBarCount(),
            ["visualizer_height"] = GetEditorPreviewVideoVisualizerHeight(),
            ["visualizer_opacity"] = GetEditorPreviewVideoVisualizerOpacity(),
            ["visualizer_gap"] = GetEditorPreviewVideoVisualizerGap(),
            ["visualizer_image_pulse"] = GetEditorPreviewVideoVisualizerImagePulse(),
            ["visualizer_blend_mode"] = GetEditorPreviewVideoVisualizerBlendMode(),
            ["visualizer_background_video_available"] = IsEditorPreviewVideoVisualizerBackgroundVideoAvailable(),
            ["visualizer_use_background_video"] = GetEditorPreviewVideoVisualizerUseBackgroundVideo(),
            ["visualizer_show_album_image_on_first_frame"] = GetEditorPreviewVideoVisualizerShowAlbumImageOnFirstFrame(),
            ["visualizer_album_image_fade_time_ms"] = GetEditorPreviewVideoVisualizerAlbumImageFadeTimeMs(),
            ["visualizer_fit_background_video"] = GetEditorPreviewVideoVisualizerFitBackgroundVideo(),
            ["visualizer_background_dimmer"] = GetEditorPreviewVideoVisualizerBackgroundDimmer(),
            ["visualizer_preview_video_clip_elapsed"] = GetEditorVisualizerPreviewVideoClipElapsedSeconds(),
            ["visualizer_preview_bands"] = GetEditorVisualizerSkinPreviewBands(),
            ["visualizer_preview_image_scale"] = _editorVisualizerPreviewImageScale,
            ["visualizer_fft_size"] = GetEditorPreviewVideoVisualizerFftSize(),
            ["visualizer_preview_color"] = GetEditorVisualizerSkinPreviewColor(),
            ["visualizer_color"] = GameConfig.NormalizePreviewVideoVisualizerColor(_skin.GameConfig.PreviewVideoVisualizerColor),
            ["visualizer_color_options"] = GetEditorPreviewVideoVisualizerColorOptions(),
            ["visualizer_preview_time"] = FormatEditorProgressTimestamp(GetEditorVisualizerPreviewSourceSeconds()),
            ["meta_visible_rows"] = metaVisibleRows,
            ["meta_scroll"] = _editorMetaScroll.Position,
            ["meta_scroll_max"] = metaScrollMaximum,
            ["meta_export_expanded"] = _editorMetaExportExpanded,
            ["meta_export_options"] = exportOptions,
            ["meta_difficulty_enabled"] = metaDifficultyHasChart && IsEditorDifficultyEnabled(activeDifficultyCode),
            ["meta_difficulty_has_chart"] = metaDifficultyHasChart,
            ["meta_difficulty_label"] = metaPanelOpen
                ? GetEditorDifficultyName(activeDifficultyCode).ToUpperInvariant() + " DIFFICULTY"
                : string.Empty,
            ["meta_delete_enabled"] = metaDifficultyHasChart,
            ["meta_delete_confirm_open"] = _editorMetaDeleteConfirmOpen,
            ["meta_create_confirm_open"] = _editorCreateDifficultyConfirmOpen,
            ["meta_create_difficulty_label"] = string.IsNullOrWhiteSpace(_editorPendingCreateDifficultyCode)
                ? "difficulty" : GetEditorDifficultyName(_editorPendingCreateDifficultyCode).ToLowerInvariant(),
            ["meta_template"] = _editorBundleTemplate.ToString().ToUpperInvariant(),
            ["meta_element_open"] = _editorElementDropdownOpen,
            ["meta_preview_playing"] = _editorPreviewPlayer?.IsPlaying == true,
            ["preview_editor_open"] = _editorPreviewEditorOpen,
            ["preview_tick_pick_active"] = _editorPreviewPendingChartTickTarget >= 0,
            ["preview_tick_pick_target"] = _editorPreviewPendingChartTickTarget == 0 ? "START" :
                _editorPreviewPendingChartTickTarget == 1 ? "END" : string.Empty,
            ["preview_source_loading"] = _audio.IsLoading,
            ["preview_source_ready"] = _audio.IsLoaded && EditorPreviewSourceDurationSeconds > 0,
            ["preview_source_failed"] = _audioLoadFailed && _loadedMusicBytes is { Length: > 0 },
            ["preview_duration"] = EditorPreviewSourceDurationSeconds,
            ["preview_view_start"] = GetEditorPreviewTimelineViewStartSeconds(),
            ["preview_view_duration"] = GetEditorPreviewTimelineViewDurationSeconds(),
            ["preview_start"] = _editorPreviewStartSeconds,
            ["preview_end"] = _editorPreviewEndSeconds,
            ["preview_start_text"] = _editorPreviewStartText,
            ["preview_end_text"] = _editorPreviewEndText,
            ["preview_selected_duration"] = Math.Max(0, _editorPreviewEndSeconds - _editorPreviewStartSeconds),
            ["preview_selected_duration_text"] = FormatEditorPreviewSeconds(
                Math.Max(0, _editorPreviewEndSeconds - _editorPreviewStartSeconds)),
            ["preview_start_label"] = FormatEditorPreviewTimestamp(_editorPreviewStartSeconds),
            ["preview_end_label"] = FormatEditorPreviewTimestamp(_editorPreviewEndSeconds),
            ["preview_duration_label"] = FormatEditorPreviewTimestamp(EditorPreviewSourceDurationSeconds),
            ["preview_playhead"] = GetEditorPreviewPlayheadSeconds(),
            ["preview_playhead_timecode"] = FormatEditorProgressTimestamp(GetEditorPreviewPlayheadSeconds()),
            // Keep the original full-song duration field for older/custom skins;
            // the Default skin uses preview_end_timecode for its selected-range readout.
            ["preview_duration_timecode"] = FormatEditorProgressTimestamp(EditorPreviewSourceDurationSeconds),
            ["preview_end_timecode"] = FormatEditorProgressTimestamp(_editorPreviewEndSeconds),
            ["preview_waveform_rms"] = _editorPreviewWaveformRms ?? Array.Empty<float>(),
            ["preview_waveform_rms_prefix"] = _editorPreviewWaveformRmsPrefix ?? Array.Empty<float>(),
            ["preview_waveform_ready"] = _editorPreviewWaveformRms is { Length: > 0 },
            ["preview_waveform_building"] = _editorPreviewWaveformTask is { IsCompleted: false },
            ["preview_start_focused"] = _editorPreviewFocusedField == 0,
            ["preview_end_focused"] = _editorPreviewFocusedField == 1,
            ["preview_start_caret_offset"] = previewStartMetrics.CaretOffset,
            ["preview_start_selection_offset"] = previewStartMetrics.SelectionOffset,
            ["preview_start_selection_width"] = previewStartMetrics.SelectionWidth,
            ["preview_start_text_width"] = previewStartMetrics.TextWidth,
            ["preview_start_caret_byte_index"] = previewStartCaretByteIndex,
            ["preview_start_anchor_byte_index"] = previewStartAnchorByteIndex,
            ["preview_end_caret_offset"] = previewEndMetrics.CaretOffset,
            ["preview_end_selection_offset"] = previewEndMetrics.SelectionOffset,
            ["preview_end_selection_width"] = previewEndMetrics.SelectionWidth,
            ["preview_end_text_width"] = previewEndMetrics.TextWidth,
            ["preview_end_caret_byte_index"] = previewEndCaretByteIndex,
            ["preview_end_anchor_byte_index"] = previewEndAnchorByteIndex,
            ["preview_message"] = _editorPreviewDialogMessage ?? (_audio.IsLoading
                ? "Music is still being prepared. Preview controls will be available shortly."
                : string.Empty),
            ["preview_playing"] = _editorPreviewSelectionPlaying,
            ["meta_element_options"] = metaPanelOpen
                ? new object?[]
                {
                    ElementOption("meta_element_0", "DANCER", 0, "danger"),
                    ElementOption("meta_element_1", "VOCAL", 1, "info"),
                    ElementOption("meta_element_2", "SESSION", 2, "success"),
                }
                : Array.Empty<object?>(),
            ["problems_summary"] = summary,
            ["problems_count"] = problemCount,
            ["problems_errors"] = errorCount,
            ["problems_warnings"] = warningCount,
            ["problems_dirty"] = !diagnosticsReady,
            ["problems_expanded"] = _editorProblemsExpanded,
            ["problems_scroll"] = _editorProblemsScroll.Position,
            ["problems_scroll_max"] = GetEditorProblemsScrollMaximum(width, height),
            ["problems"] = problems,
            ["banks"] = banks,
            ["status"] = _statusMessage ?? string.Empty,
            ["dirty"] = HasUnsavedEditorChanges,
            ["preview_mode"] = _editorPreviewMode
        };
        AddEditorLanTestUiState(state);
        return state;
    }

    private string GetEditorLuaMenuTitle() => _editorMenuSection switch
    {
        EditorMenuSection.None => string.Empty,
        EditorMenuSection.Notes => "NOTE TOOLS",
        EditorMenuSection.Tools => "CHART EDIT TOOLS",
        EditorMenuSection.SuperFlick => "SUPERFLICK TARGET",
        EditorMenuSection.Snap => "BEAT SNAP",
        EditorMenuSection.Metronome => "METRONOME",
        EditorMenuSection.Bpm => "TEMPO CONTROLS",
        EditorMenuSection.Stutter when _editorStutterStartPlacementPending => "PICK START",
        EditorMenuSection.Stutter when _editorStutterEndPlacementPending => "PICK END",
        EditorMenuSection.Stutter => $"TEMPO GENERATOR · {GetEditorStutterGeneratorTypeLabel()}",
        EditorMenuSection.Select => "SELECT OPTIONS",
        EditorMenuSection.NoteGroups => "NOTE GROUPS",
        EditorMenuSection.Duration => "DURATION",
        _ => string.Empty
    };

    private bool DispatchChartEditorInterfaceAction(SkinUiAction? action, int width, int height)
    {
        if (action is null) return false;
        var name = action.Name;
        var value = action.Value;
        if (_editorStutterPatternDropdownOpen && name != "editor.stutter.pattern")
            _editorStutterPatternDropdownOpen = false;
        if (_editorVisualizerEditingField is not null &&
            !((name == "editor.visualizer.edit_value" ||
               name == "editor.background_video_import.fps.edit" ||
               name == "editor.background_video_import.height.edit") &&
              string.Equals(value as string, _editorVisualizerEditingField, StringComparison.Ordinal)))
            CommitEditorVisualizerValueEdit();
        if (_editorMetaBbCodeStripOpen && name != "editor.meta.bbcode" &&
            name != "editor.meta.bbcode.panel")
        {
            _editorMetaBbCodeStripOpen = false;
            _editorMetaBbCodeStripField = null;
        }
        if (_editorMetaEditingField is not null && name != "editor.meta.row" &&
            name != "editor.meta.close" && name != "editor.meta.exit" &&
            name != "editor.meta.bbcode" && name != "editor.meta.bbcode.panel")
            CommitEditorMetaFieldOnBlur();
        int Number() => value switch
        {
            int integer => integer,
            long integer => (int)integer,
            double number when double.IsFinite(number) => (int)number,
            string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => -1
        };
        bool LegacyClick(Rectangle bounds)
        {
            if (bounds.IsEmpty) return false;
            var point = new Vector2(bounds.Center.X, bounds.Center.Y);
            return TryHandleChartEditorToolbarClick(point, width, height);
        }
        bool LegacyClickFromUi(Rectangle bounds, string buttonId)
        {
            if (bounds.IsEmpty || !_chartEditorInterfaceRuntime.TryGetUiButtonBounds(buttonId, out var uiBounds) || uiBounds.IsEmpty)
                return LegacyClick(bounds);
            var relativeX = Math.Clamp((_chartEditorInterfaceRuntime.UiPointerX - uiBounds.X) / Math.Max(1f, uiBounds.Width), 0f, 1f);
            var relativeY = Math.Clamp((_chartEditorInterfaceRuntime.UiPointerY - uiBounds.Y) / Math.Max(1f, uiBounds.Height), 0f, 1f);
            var point = new Vector2(bounds.X + relativeX * bounds.Width, bounds.Y + relativeY * bounds.Height);
            return TryHandleChartEditorToolbarClick(point, width, height);
        }

        switch (name)
        {
            case "editor.block":
                if (_editorMetaPanelOpen) CommitEditorMetaFieldOnBlur();
                return true;
            case "editor.meta.bbcode.panel":
                // The strip surface blocks clicks from reaching the text field below,
                // but clicking its padding must not commit or close the active editor.
                return true;
            case "editor.meta.bbcode":
                if (value is string tag && EditorMetaBbCodeTags.Any(item =>
                        string.Equals(item.Name, tag, StringComparison.OrdinalIgnoreCase)))
                {
                    ApplyEditorMetaBbCodeTag(tag);
                    _editorMetaBbCodeStripOpen = false;
                    _editorMetaBbCodeStripField = null;
                }
                return true;
            case "editor.action":
                HandleEditorActionClick(Number());
                return true;
            case "editor.tab":
                HandleEditorMenuCategoryClick(Number());
                return true;
            case "editor.child":
                var childIndex = Number();
                return LegacyClickFromUi(GetEditorMenuChildBounds(childIndex, width, height), $"child_{childIndex}");
            case "editor.stutter.pattern":
                if (string.Equals(value as string, "toggle", StringComparison.OrdinalIgnoreCase))
                {
                    if (_editorStutterInputField != EditorStutterInputField.None && !TryCommitEditorStutterInput())
                        return true;
                    _editorStutterInputField = EditorStutterInputField.None;
                    _editorStutterInputReplaceOnNextKey = false;
                    _editorStutterInputText = string.Empty;
                    _editorStutterPatternDropdownOpen = !_editorStutterPatternDropdownOpen;
                    return true;
                }
                if (_editorStutterInputField != EditorStutterInputField.None && !TryCommitEditorStutterInput())
                    return true;
                SetEditorStutterGeneratorType(value as string ?? string.Empty);
                return true;
            case "editor.panel_connector":
                ToggleEditorPanelsConnectorTool(); return true;
            case "editor.panel_attr":
                SelectEditorPanelAttribute(Number()); return true;
            case "editor.panel_select":
                HandleEditorMenuCategoryClick(4); return true;
            case "editor.panel_duration":
                if (_editorMenuSection == EditorMenuSection.Duration) CloseEditorInterfaceMenu();
                else OpenEditorDurationTool();
                return true;
            case "editor.panel_replace":
                ReplaceSelectedEditorNotes(); return true;
            case "editor.panel_copy_bank.open":
                OpenEditorPanelAnimationBankCopyModal(); return true;
            case "editor.panel_copy_bank.block":
                return true;
            case "editor.panel_copy_bank.close":
                CloseEditorPanelAnimationBankCopyModal(); return true;
            case "editor.panel_copy_bank.source":
                SelectEditorPanelAnimationBankCopySource(value as string); return true;
            case "editor.panel_copy_bank.preserve_timing":
                ToggleEditorPanelAnimationBankCopyPreserveTiming(); return true;
            case "editor.panel_copy_bank.merge":
                ApplyEditorPanelAnimationBankCopy(merge: true); return true;
            case "editor.panel_copy_bank.override":
                ApplyEditorPanelAnimationBankCopy(merge: false); return true;
            case "editor.menu.close":
                CloseEditorInterfaceMenu(); return true;
            case "editor.snap":
                _editorSnapDivisor = Number(); _editorMenuSection = EditorMenuSection.None;
                _editorHoverCacheValid = false; _statusMessage = $"Beat snap: 1/{_editorSnapDivisor}."; return true;
            case "editor.metronome":
                SetEditorMetronomeDivision(Number()); _editorMenuSection = EditorMenuSection.None; return true;
            case "editor.bank":
                if (value is string bankValue)
                {
                    var split = bankValue.Split('|', 2);
                    if (split.Length == 2) SelectEditorPreviewBank(split[0], split[1]);
                }
                return true;
            case "editor.note_groups.select":
                SelectEditorNoteGroup(Number()); return true;
            case "editor.note_groups.create":
                HandleEditorNoteGroupUiAction("create", 0); return true;
            case "editor.note_groups.ungroup":
                HandleEditorNoteGroupUiAction("ungroup", 0); return true;
            case "editor.note_groups.remove":
                HandleEditorNoteGroupUiAction("remove", 0); return true;
            case "editor.note_groups.delete_all":
                HandleEditorNoteGroupUiAction("delete_all", 0); return true;
            case "editor.note_groups.consolidate":
                HandleEditorNoteGroupUiAction("consolidate", 0); return true;
            case "editor.note_groups.edit":
                HandleEditorNoteGroupUiAction("edit", 0); return true;
            case "editor.note_groups.scroll_to":
                SetEditorNoteGroupScrollPosition(Number(), immediate: true);
                return true;
            case "editor.problems.toggle":
                _editorProblemsExpanded = !_editorProblemsExpanded;
                if (_editorProblemsExpanded)
                    _editorDiagnosticsSkipThisUpdate = true;
                // Keep the panel-opening frame free of chart scanning/capture.
                ClampEditorProblemsScroll(width, height);
                return true;
            case "editor.problems.quick_fix":
                QuickFixEditorLinks(); return true;
            case "editor.problems.row":
                var problemIndex = Number();
                RefreshEditorDiagnostics();
                if (_editorDiagnosticsDirty || !ReferenceEquals(_editorDiagnosticsChart, _chart))
                    return true;
                if (problemIndex >= 0 && problemIndex < _editorProblems.Count)
                {
                    var issue = _editorProblems[problemIndex];
                    if (issue.Track is >= 17 and <= 20 && !_editorPanelsViewEnabled) ToggleEditorPanelsView();
                    else if (issue.Track is >= 0 and <= 15 && _editorPanelsViewEnabled) ToggleEditorPanelsView();
                    _playing = false; _playbackStartPending = false; _audioResyncPending = true;
                    if (_tempo is not null) _playSeconds = Math.Clamp(_tempo.TickToSeconds(Math.Max(0, issue.Tick)), 0.0, ChartDuration());
                    _statusMessage = $"Jumped to tick {issue.Tick}: {issue.Message}";
                }
                return true;
            case "editor.speed":
                AdjustPauseScrollSpeed(Number() < 0 ? -0.10 : 0.10); return true;
            case "editor.seek":
                if (value is double seconds && double.IsFinite(seconds))
                {
                    if (!_editorTimelineScrubbing)
                    {
                        _editorTimelineScrubbing = true;
                        _editorTimelineResumeAfterScrub = _playing;
                    }
                    _playing = false;
                    _playbackStartPending = false;
                    _audioResyncPending = true;
                    _playSeconds = Math.Clamp(seconds, 0.0, ChartDuration());
                }
                return true;
            case "editor.problems.scroll":
                RefreshEditorDiagnostics();
                SetEditorProblemsScrollPosition(_editorProblemsScroll.Target + Number());
                return true;
            case "editor.problems.scroll_to":
                RefreshEditorDiagnostics();
                SetEditorProblemsScrollPosition(Number(), immediate: true);
                return true;
            case "editor.meta.scroll":
                var metaRowsForScroll = GetEditorMetaRows(_tempo?.SecondsToTick(_playSeconds) ?? 0.0);
                SetEditorMetaScrollPosition(_editorMetaScroll.Target + Number(), rows: metaRowsForScroll,
                    virtualWidth: width, virtualHeight: height);
                return true;
            case "editor.meta.scroll_to":
                var scrollMetaRows = GetEditorMetaRows(_tempo?.SecondsToTick(_playSeconds) ?? 0.0);
                SetEditorMetaScrollPosition(Number(), immediate: true, rows: scrollMetaRows, virtualWidth: width, virtualHeight: height);
                return true;
            case "editor.meta.close":
                CancelEditorMetaField();
                _editorMetaExportExpanded = false;
                CloseEditorMetaPanel();
                return true;
            case "editor.meta.exit":
                CancelEditorMetaField();
                _editorMetaExportExpanded = false;
                CloseEditorMetaPanel();
                EditorExitRequested?.Invoke();
                return true;
            case "editor.meta.category":
                var categoryIndex = Number();
                if (categoryIndex >= 0 && categoryIndex < EditorMetaCategories.Length)
                {
                    CancelEditorMetaField();
                    _editorElementDropdownOpen = false;
                    _editorMetaCategory = EditorMetaCategories[categoryIndex];
                    if (string.Equals(_editorMetaCategory, "MEDIA", StringComparison.OrdinalIgnoreCase))
                        InvalidateEditorMediaAssetCaches();
                    _editorMetaScroll.Reset();
                    _editorMetaScrollOffset = 0;
                }
                return true;
            case "editor.difficulty":
                var difficultyIndex = Number();
                if (difficultyIndex >= 0 && difficultyIndex < EditorDifficultyCodes.Length)
                {
                    _editorMetaScroll.Reset();
                    _editorMetaScrollOffset = 0;
                    _editorElementDropdownOpen = false;
                    SwitchEditorDifficulty(EditorDifficultyCodes[difficultyIndex]);
                }
                return true;
            case "editor.meta.row":
                var rowIndex = Number();
                if (rowIndex >= 0 && rowIndex < rowsCount())
                {
                    var rows = GetEditorMetaRows(_tempo?.SecondsToTick(_playSeconds) ?? 0.0);
                    var rowLabel = rows[rowIndex].Label;
                    var fieldKey = GetEditorMetaFieldKey(rowLabel);
                    if (fieldKey is not null)
                    {
                        var pixel = new Microsoft.Xna.Framework.Point(
                            (int)MathF.Round(_chartEditorInterfaceRuntime.UiPointerX),
                            (int)MathF.Round(_chartEditorInterfaceRuntime.UiPointerY));
                        HandleEditorMetaInterfaceFieldClick(rowIndex, fieldKey, rows[rowIndex].Value, pixel, width, height);
                        return true;
                    }
                    CommitEditorMetaFieldOnBlur();
                    if (rowLabel == "MUSIC") ImportEditorSongRequested?.Invoke();
                    else if (rowLabel == "VIDEO") EditorMediaPickRequested?.Invoke("video");
                    else if (rowLabel == "ELEMENT") _editorElementDropdownOpen = !_editorElementDropdownOpen;
                    else if (rowLabel == "DIFFICULTY")
                    {
                        var difficultyCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName);
                        if (!HasEditorDifficultyChart(difficultyCode)) return true;
                        ToggleEditorDifficultyEnabled(difficultyCode);
                        MarkEditorDirty(auxiliaryChange: true);
                        _editorElementDropdownOpen = false;
                        _statusMessage = IsEditorDifficultyEnabled(difficultyCode)
                            ? $"{GetEditorDifficultyName(difficultyCode)} difficulty enabled."
                            : $"{GetEditorDifficultyName(difficultyCode)} difficulty disabled; this chart will be omitted from exports.";
                    }
                    else if (rowLabel == "CUSTOM JUDGEMENT WINDOWS")
                    {
                        _editorCustomJudgementWindowsEnabled = !_editorCustomJudgementWindowsEnabled;
                        MarkEditorDirty(auxiliaryChange: true);
                        if (_editorCustomJudgementWindowsEnabled && _chart is not null)
                        {
                            var code = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
                            _bundleJudgementWindows[code] = (_chart.PerfectPlusWindowMs, _chart.PerfectWindowMs, _chart.GoodWindowMs);
                        }
                        SyncSharedEditorMetadataToDifficultyStates();
                        StoreActiveEditorDifficulty();
                        _statusMessage = _editorCustomJudgementWindowsEnabled
                            ? "Custom judgement windows enabled; they will be included in exports."
                            : "Custom judgement windows disabled; judgement_windows_ms will be omitted from exports.";
                    }
                    return true;
                }
                return true;
            case "editor.meta.element_option":
                var elementOptions = new[] { "DANCER", "VOCAL", "SESSION" };
                var selectedElementOption = Number();
                if (selectedElementOption >= 0 && selectedElementOption < elementOptions.Length && _chart is not null)
                {
                    _chart.Element = elementOptions[selectedElementOption];
                    _skinRuntime.SetChartElement(_chart.Element);
                    _pauseSkinRuntime.SetChartElement(_chart.Element);
                    _resultSkinRuntime.SetChartElement(_chart.Element);
                    SyncSharedEditorMetadataToDifficultyStates();
                    StoreActiveEditorDifficulty();
                    MarkEditorDirty();
                    _statusMessage = $"Element set to {elementOptions[selectedElementOption]}.";
                }
                _editorElementDropdownOpen = false;
                return true;
            case "editor.meta.difficulty_toggle":
                var toggleCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName);
                if (!HasEditorDifficultyChart(toggleCode)) return true;
                ToggleEditorDifficultyEnabled(toggleCode);
                MarkEditorDirty(auxiliaryChange: true);
                _statusMessage = IsEditorDifficultyEnabled(toggleCode)
                    ? $"{GetEditorDifficultyName(toggleCode)} difficulty enabled."
                    : $"{GetEditorDifficultyName(toggleCode)} difficulty disabled; this chart will be omitted from exports.";
                return true;
            case "editor.meta.delete_confirm":
                if (HasEditorDifficultyChart(_editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName)))
                    _editorMetaDeleteConfirmOpen = true;
                return true;
            case "editor.meta.delete_cancel":
                _editorMetaDeleteConfirmOpen = false;
                return true;
            case "editor.meta.delete_yes":
                if (_editorMetaDeleteConfirmOpen) DeleteEditorDifficultyFromSession();
                return true;
            case "editor.meta.create_cancel":
                CancelCreateEditorDifficulty();
                return true;
            case "editor.meta.create_yes":
                if (_editorCreateDifficultyConfirmOpen) ConfirmCreateEditorDifficulty();
                return true;
            case "editor.meta.export_toggle":
                CancelEditorMetaField();
                _editorMetaExportExpanded = true;
                return true;
            case "editor.meta.export_close":
                _editorMetaExportExpanded = false;
                return true;
            case "editor.meta.export_option":
                HandleEditorMetaExportOption(Number());
                return true;
            case "editor.meta.media_album":
                EditorMediaPickRequested?.Invoke("album"); return true;
            case "editor.meta.media_album_big":
                if (_editorBundleTemplate != ChartBundleTemplate.Tsts) EditorMediaPickRequested?.Invoke("album_big");
                return true;
            case "editor.meta.media_video":
                EditorMediaPickRequested?.Invoke("video");
                return true;
            case "editor.meta.media_video_remove":
                RemoveEditorSongVideo();
                return true;
            case "editor.background_video_import.block":
                return true;
            case "editor.background_video_import.format":
                SetEditorBackgroundVideoImportFormat(value as string);
                return true;
            case "editor.background_video_import.quality.change":
            {
                var changingVideoQuality = Number();
                if (changingVideoQuality >= 0)
                    SetEditorBackgroundVideoImportQuality(changingVideoQuality);
                return true;
            }
            case "editor.background_video_import.quality.apply":
            {
                var finalVideoQuality = Number();
                if (finalVideoQuality >= 0)
                    SetEditorBackgroundVideoImportQuality(finalVideoQuality);
                SaveEditorBackgroundVideoImportQuality();
                return true;
            }
            case "editor.background_video_import.fps.edit":
                BeginEditorVisualizerValueEdit("background_video_fps");
                return true;
            case "editor.background_video_import.height.edit":
                BeginEditorVisualizerValueEdit("background_video_height");
                return true;
            case "editor.background_video_import.confirm":
                EditorMediaPickRequested?.Invoke("video_import_confirm");
                return true;
            case "editor.background_video_import.cancel":
                CloseEditorBackgroundVideoImportSettings();
                return true;
            case "editor.meta.visualizer_settings":
                CancelEditorMetaField();
                OpenEditorVisualizerSettings();
                return true;
            case "editor.visualizer.block":
                return true;
            case "editor.visualizer.edit_value":
                BeginEditorVisualizerValueEdit(value as string);
                return true;
            case "editor.visualizer.export":
                if (CanExportEditorPreviewVideo())
                {
                    SaveEditorPreviewVideoVisualizerSettings();
                    CloseEditorVisualizerSettings();
                    EditorPreviewVideoExportRequested?.Invoke();
                }
                else
                {
                    _statusMessage = "Import the song audio and album cover, and set a valid preview range before exporting.";
                }
                return true;
            case "editor.visualizer.gain.change":
                SetEditorPreviewVideoVisualizerSetting("gain", value);
                return true;
            case "editor.visualizer.bars.change":
                SetEditorPreviewVideoVisualizerSetting("bars", value);
                return true;
            case "editor.visualizer.height.change":
                SetEditorPreviewVideoVisualizerSetting("height", value);
                return true;
            case "editor.visualizer.opacity.change":
                SetEditorPreviewVideoVisualizerSetting("opacity", value);
                return true;
            case "editor.visualizer.gap.change":
                SetEditorPreviewVideoVisualizerSetting("gap", value);
                return true;
            case "editor.visualizer.image_pulse.change":
                SetEditorPreviewVideoVisualizerSetting("image_pulse", value);
                return true;
            case "editor.visualizer.use_background_video":
                _skin.GameConfig.PreviewVideoVisualizerUseBackgroundVideo = value is bool useVideo
                    ? useVideo : !_skin.GameConfig.PreviewVideoVisualizerUseBackgroundVideo;
                SaveEditorPreviewVideoVisualizerSettings();
                return true;
            case "editor.visualizer.show_album_image_on_first_frame":
                _skin.GameConfig.PreviewVideoVisualizerShowAlbumImageOnFirstFrame = value is bool showAlbum
                    ? showAlbum : !_skin.GameConfig.PreviewVideoVisualizerShowAlbumImageOnFirstFrame;
                SaveEditorPreviewVideoVisualizerSettings();
                return true;
            case "editor.visualizer.fit_background_video":
                _skin.GameConfig.PreviewVideoVisualizerFitBackgroundVideo = value is bool fitVideo
                    ? fitVideo : !_skin.GameConfig.PreviewVideoVisualizerFitBackgroundVideo;
                SaveEditorPreviewVideoVisualizerSettings();
                return true;
            case "editor.visualizer.background_dimmer.change":
                SetEditorPreviewVideoVisualizerSetting("background_dimmer", value);
                return true;
            case "editor.visualizer.album_fade.change":
                if (Number() >= 100)
                    _skin.GameConfig.PreviewVideoVisualizerAlbumImageFadeTimeMs =
                        Math.Clamp((int)Math.Round(Number() / 100.0) * 100, 100, 10000);
                return true;
            case "editor.visualizer.blend_mode":
                if (value is string blendMode)
                {
                    _skin.GameConfig.PreviewVideoVisualizerBlendMode =
                        GameConfig.NormalizePreviewVideoVisualizerBlendMode(blendMode);
                    SaveEditorPreviewVideoVisualizerSettings();
                }
                return true;
            case "editor.visualizer.color":
                if (value is string visualizerColor)
                {
                    _skin.GameConfig.PreviewVideoVisualizerColor =
                        GameConfig.NormalizePreviewVideoVisualizerColor(visualizerColor);
                    SaveEditorPreviewVideoVisualizerSettings();
                }
                return true;
            case "editor.visualizer.save":
                SaveEditorPreviewVideoVisualizerSettings();
                return true;
            case "editor.visualizer.fft":
                if (Number() is 1024 or 2048 or 4096)
                {
                    _skin.GameConfig.PreviewVideoVisualizerFftSize = Number();
                    SaveEditorPreviewVideoVisualizerSettings();
                }
                return true;
            case "editor.visualizer.reset":
                ResetEditorPreviewVideoVisualizerSettings();
                return true;
            case "editor.visualizer.play":
                try
                {
                    if (_editorVisualizerPreviewPlayer?.IsPlaying == true)
                        StopEditorVisualizerPreviewPlayback();
                    else
                        StartEditorVisualizerPreviewPlayback();
                }
                catch (Exception ex)
                {
                    _statusMessage = $"Could not play visualizer preview: {ex.Message}";
                }
                return true;
            case "editor.visualizer.close":
                SaveEditorPreviewVideoVisualizerSettings();
                CloseEditorVisualizerSettings();
                return true;
            case "editor.meta.export_preview_video":
                EditorPreviewVideoExportRequested?.Invoke();
                return true;
            case "editor.meta.preview_play":
                if (_editorPreviewPlayer?.IsPlaying == true)
                {
                    StopEditorPreviewPlayback();
                    _statusMessage = "Preview playback stopped. Chart playback remains paused.";
                }
                else PlayExistingEditorPreview();
                return true;
            case "editor.meta.preview_edit":
                OpenEditorPreviewEditor();
                return true;
            case "editor.preview.focus_start":
                if (!_audio.IsLoading) FocusEditorPreviewInterfaceField(0, width, height);
                else _editorPreviewDialogMessage = "Music is still being prepared. Preview controls will be available shortly.";
                return true;
            case "editor.preview.focus_end":
                if (!_audio.IsLoading) FocusEditorPreviewInterfaceField(1, width, height);
                else _editorPreviewDialogMessage = "Music is still being prepared. Preview controls will be available shortly.";
                return true;
            case "editor.preview.play":
                if (_editorPreviewFocusedField >= 0)
                {
                    CommitEditorPreviewFocusedTime();
                    if (_editorPreviewFocusedField >= 0) return true;
                }
                try { PlayEditorPreviewSelectionFromPlayhead(); }
                catch (Exception ex) { _editorPreviewDialogMessage = ex.Message; _statusMessage = $"Could not play music preview: {ex.Message}"; }
                return true;
            case "editor.preview.pause":
                PauseEditorPreviewSelection();
                _editorPreviewDialogMessage = "Preview paused. The playhead position was kept.";
                return true;
            case "editor.preview.stop":
                StopEditorPreviewSelectionPlayback();
                _editorPreviewDialogMessage = "Preview stopped. The playhead returned to the start marker.";
                return true;
            case "editor.preview.save":
                if (_editorPreviewFocusedField >= 0)
                {
                    CommitEditorPreviewFocusedTime();
                    if (_editorPreviewFocusedField >= 0) DiscardEditorPreviewFocusedTimeInput();
                }
                try { RequestEditorPreviewSave(); }
                catch (Exception ex) { _editorPreviewDialogMessage = ex.Message; _statusMessage = $"Could not save music preview: {ex.Message}"; }
                return true;
            case "editor.preview.close":
                CloseEditorPreviewEditor(); return true;
            case "editor.preview.scrub":
                UpdateEditorPreviewRangeFromValue(value is double scrubValue ? scrubValue : 0.0); return true;
            case "editor.meta.media_music": ImportEditorSongRequested?.Invoke(); return true;
            case "editor.meta.music_volume.change":
                if (value is double pendingMusicVolume)
                    SetEditorMusicVolumePendingPercent(pendingMusicVolume);
                return true;
            case "editor.meta.music_volume.apply":
                if (value is double finalMusicVolume)
                    SetEditorMusicVolumePendingPercent(finalMusicVolume);
                try
                {
                    ApplyEditorMusicVolumePendingPercent();
                }
                catch (Exception ex)
                {
                    _editorMusicVolumePendingPercent = _editorMusicVolumePercent;
                    ApplyEditorMusicPlaybackVolume();
                    _statusMessage = $"Could not change song volume: {ex.Message}";
                }
                return true;
            case "editor.lan_test.start": StartEditorLanTest(); return true;
            case "editor.lan_test.refresh": RefreshEditorLanTest(); return true;
            case "editor.lan_test.stop": StopEditorLanTest(); return true;
            case "editor.lan_test.segment.set_start": ArmEditorLanTestSegmentPlacement(isStart: true); return true;
            case "editor.lan_test.segment.set_end": ArmEditorLanTestSegmentPlacement(isStart: false); return true;
            case "editor.lan_test.segment.clear": ClearEditorLanTestSegment(); return true;
            case "editor.lan_test.adb.toggle": ToggleEditorLanTestAdb(); return true;
            case "editor.lan_test.legacy.toggle": ToggleEditorLanTestLegacyMode(); return true;
            case "editor.lan_test.adb.disconnect":
                if (value is string serial) DisconnectEditorLanTestWirelessDevice(serial);
                return true;
            default:
                return true;
        }

        int rowsCount() => GetEditorMetaRows(_tempo?.SecondsToTick(_playSeconds) ?? 0.0).Count;
    }

    private void CloseEditorInterfaceMenu()
    {
        if (_editorMenuSection == EditorMenuSection.Duration && _editorDurationInputFocused)
        {
            if (!TryCommitEditorDurationInput()) return;
            _editorDurationInputFocused = false;
            _editorDurationInputReplaceOnNextKey = false;
            _editorDurationInputText = string.Empty;
        }
        if (_editorMenuSection == EditorMenuSection.Stutter && _editorStutterInputField != EditorStutterInputField.None)
        {
            if (!TryCommitEditorStutterInput()) return;
            _editorStutterInputField = EditorStutterInputField.None;
            _editorStutterInputReplaceOnNextKey = false;
            _editorStutterInputText = string.Empty;
        }
        if (_editorMenuSection == EditorMenuSection.SuperFlick && _editorSuperFlickPlacementPending)
            CancelEditorSuperFlickPlacement("SuperFlick placement cancelled.", deactivateTool: true);

        if (_editorMenuSection == EditorMenuSection.Select)
        {
            _editorSelectReferenceTickOverride = null;
            _editorSelectReferenceLineTick = null;
        }
        if (_editorMenuSection == EditorMenuSection.Stutter)
        {
            _editorStutterStartPlacementPending = false;
            _editorStutterEndPlacementPending = false;
            _editorStutterPatternDropdownOpen = false;
        }
        _editorMenuSection = EditorMenuSection.None;
        _editorSelectLineDragging = false;
        _editorSelectLineStartTrack = -1;
        _editorSelectedTempoEvent = null;
        _editorBpmPlacementPending = false;
        ClearEditorMenuTransientInputState();
    }

    private void HandleEditorMetaExportOption(int index)
    {
        if (index < 0 || index >= GetEditorMetaExportOptionCount()) return;
        CancelEditorMetaField();
        _editorMetaExportExpanded = false;
        switch (GetEditorMetaExportOption(index).Action)
        {
            case EditorMetaExportAction.Native:
                if (_editorBundleTemplate == ChartBundleTemplate.Tsts)
                {
                    SaveTstsRequested?.Invoke();
                    _statusMessage = "Native TSTS export requested.";
                }
                else if (_editorBundleTemplate == ChartBundleTemplate.Bold)
                {
                    SaveAresRequested?.Invoke();
                    _statusMessage = "Native BOLD ARES export requested.";
                }
                else
                {
                    SaveTscZipRequested?.Invoke();
                    _statusMessage = "TSC ZIP export requested.";
                }
                break;
            case EditorMetaExportAction.TscOnly:
                SaveTscOnlyRequested?.Invoke(); _statusMessage = "TSC-only export requested."; break;
            case EditorMetaExportAction.JsonOnly:
                SaveJsonRequested?.Invoke(); _statusMessage = "JSON metadata export requested."; break;
            case EditorMetaExportAction.TscZip:
                SaveTscZipRequested?.Invoke(); _statusMessage = "TSC ZIP export requested."; break;
            case EditorMetaExportAction.Ares:
                SaveAresRequested?.Invoke(); _statusMessage = "ARES export requested."; break;
#if !TSC_PUBLISH
            case EditorMetaExportAction.Fpk:
                SaveFpkRequested?.Invoke(); _statusMessage = "FPK export requested."; break;
#endif
            case EditorMetaExportAction.Tsts:
                SaveTstsRequested?.Invoke(); _statusMessage = "TSTS export requested."; break;
        }
    }

    private void FocusEditorPreviewInterfaceField(int field, int width, int height)
    {
        if (_editorPreviewFocusedField >= 0 && _editorPreviewFocusedField != field)
        {
            CommitEditorPreviewFocusedTime();
            if (_editorPreviewFocusedField >= 0)
                return;
        }
        _editorPreviewFocusedField = field;
        _editorPreviewInputReplaceOnNextKey = false;
        EndEditorTextFieldMouseSelection();
        var bounds = field == 0 ? GetEditorPreviewStartInputBounds(width, height) : GetEditorPreviewEndInputBounds(width, height);
        _editorPreviewStartCaret = _editorPreviewStartText.Length;
        _editorPreviewEndCaret = _editorPreviewEndText.Length;
        _editorPreviewStartSelectionAnchor = _editorPreviewStartCaret;
        _editorPreviewEndSelectionAnchor = _editorPreviewEndCaret;
        _editorTextActiveFieldId = field == 0 ? "preview-start" : "preview-end";
        _editorTextActiveBounds = bounds;
        _editorPreviewDialogMessage = null;
    }

    private void UpdateEditorPreviewRangeFromValue(double value)
    {
        if (_audio.IsLoading)
        {
            _editorPreviewDialogMessage = "Music is still being prepared. Preview controls will be available shortly.";
            return;
        }
        if (_editorPreviewFocusedField >= 0)
        {
            CommitEditorPreviewFocusedTime();
            if (_editorPreviewFocusedField >= 0) DiscardEditorPreviewFocusedTimeInput();
        }

        var duration = EditorPreviewSourceDurationSeconds;
        if (duration <= 0) return;
        if (!_editorPreviewDraggingStart && !_editorPreviewDraggingEnd)
        {
            if (Math.Abs(value - _editorPreviewStartSeconds) <= Math.Abs(value - _editorPreviewEndSeconds))
                _editorPreviewDraggingStart = true;
            else
                _editorPreviewDraggingEnd = true;
        }
        const double minRange = 0.05;
        if (_editorPreviewDraggingStart)
            _editorPreviewStartSeconds = Math.Clamp(value, 0.0, Math.Max(0.0, _editorPreviewEndSeconds - minRange));
        else if (_editorPreviewDraggingEnd)
            _editorPreviewEndSeconds = Math.Clamp(value, Math.Min(duration, _editorPreviewStartSeconds + minRange), duration);
        _editorPreviewDialogMessage = null;
        SyncEditorPreviewTimeTexts();
    }

    private const int LAYOUT_PROBLEM_ROW_COUNT = 5;

    private void UpdateChartEditorInterfacePointer(Vector2 point, bool leftDown)
    {
        if (_chartEditorInterfaceRuntime.IsLoaded)
            _chartEditorInterfaceRuntime.UpdateUiPointer(point.X, point.Y, leftDown);
    }
}
