using TSC;
using TSC.Ares;
using TSC.Input;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Color = Microsoft.Xna.Framework.Color;
using Keys = Microsoft.Xna.Framework.Input.Keys;
using Rectangle = Microsoft.Xna.Framework.Rectangle;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Reflection;

namespace TSC.Rendering;

public sealed partial class Playfield
{
    // Frame update/render orchestration and playfield/background rendering.
    private double _debugBackgroundDrawMs;
    private int _debugBackgroundDrawCommandCount;

    private bool Pressed(KeyboardState keyboard, Keys key) => keyboard.IsKeyDown(key) && !_previousKeyboard.IsKeyDown(key);

    private double ChartDuration()
    {
        if (_chart is null || _tempo is null)
            return 0;
        if (_chart.PlayTime > 0)
        {
            // PlayTime is the source music duration. The editor uses this to keep
            // the complete waveform/audio timeline available even when the
            // authored Play End marker intentionally stops gameplay earlier.
            var audioOriginSeconds = _tempo.TickToSeconds(Math.Max(0, _chart.AudioOriginTick));
            return audioOriginSeconds + _chart.PlayTime;
        }

        var lastTick = _chart.PlayTick;
        if (lastTick <= 0 && _chart.Events.Count > 0)
            lastTick = _chart.Events.Max(e => e.Tick);
        return _tempo.TickToSeconds(lastTick) + 1.0;
    }

    private double GameplayDuration()
    {
        if (_chart is null || _tempo is null)
            return 0;

        // PlayTick is the authored Play End marker. It is independent of the
        // source music duration: a marker before the end of the music must end
        // gameplay early, while a marker after the music may let the chart clock
        // continue after audio playback has naturally stopped.
        if (_chart.PlayTick > 0)
        {
            var playEndSeconds = _tempo.TickToSeconds(_chart.PlayTick);
            if (double.IsFinite(playEndSeconds) && playEndSeconds >= 0.0)
                return playEndSeconds;
        }

        // Older charts without an explicit Play End marker retain their previous
        // music-duration fallback.
        return ChartDuration();
    }

    private double ActivePlaybackDuration()
        => (_gameplayMode || _lockMenuPlayMode) ? GameplayDuration() : ChartDuration();

    public void Draw() => DrawToTarget(null);

    internal void Draw(RenderTarget2D outputTarget) => DrawToTarget(outputTarget);

    private void DrawToTarget(RenderTarget2D? outputTarget)
    {
#if DEBUG
        var frameStartTimestamp = Stopwatch.GetTimestamp();
        if (_debugLastDrawStartTimestamp != 0)
        {
            _debugDrawIntervalMs = (frameStartTimestamp - _debugLastDrawStartTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (_debugDrawIntervalWindowStartTimestamp == 0)
            {
                _debugDrawIntervalWindowStartTimestamp = _debugLastDrawStartTimestamp;
                _debugDrawIntervalWindowFrameCount = 1;
                _debugDrawIntervalMaxWindowMs = _debugDrawIntervalMs;
                _debugDrawLateIntervalsInWindow = _debugDrawIntervalMs > 20.0 ? 1 : 0;
            }
            else
            {
                _debugDrawIntervalWindowFrameCount++;
                if (_debugDrawIntervalMs > _debugDrawIntervalMaxWindowMs)
                    _debugDrawIntervalMaxWindowMs = _debugDrawIntervalMs;
                if (_debugDrawIntervalMs > 20.0)
                    _debugDrawLateIntervalsInWindow++;

                var windowTicks = frameStartTimestamp - _debugDrawIntervalWindowStartTimestamp;
                if (windowTicks >= Stopwatch.Frequency)
                {
                    _debugDrawFpsAverage = _debugDrawIntervalWindowFrameCount * (double)Stopwatch.Frequency / windowTicks;
                    _debugDrawIntervalCompletedWindowMaxMs = _debugDrawIntervalMaxWindowMs;
                    _debugDrawLateIntervalsLastWindow = _debugDrawLateIntervalsInWindow;
                    _debugDrawIntervalWindowStartTimestamp = frameStartTimestamp;
                    _debugDrawIntervalWindowFrameCount = 0;
                    _debugDrawIntervalMaxWindowMs = 0.0;
                    _debugDrawLateIntervalsInWindow = 0;
                }
            }
        }
        _debugLastDrawStartTimestamp = frameStartTimestamp;

        var frameAllocStart = GC.GetAllocatedBytesForCurrentThread();
        var gc0Start = GC.CollectionCount(0);
        var gc1Start = GC.CollectionCount(1);
        var gc2Start = GC.CollectionCount(2);

        // F8 is a diagnostic view, not a reason to instrument every single
        // gameplay frame. Sample the expensive timing/counter instrumentation
        // at 10 Hz while keeping the overlay itself visible every frame.
        var debugNow = frameStartTimestamp;
        if (_showPerformanceDebug)
        {
            _performanceDebugInstrumentFrame =
                !_performanceDebugWasVisible ||
                debugNow >= _performanceDebugNextSampleTimestamp;

            if (_performanceDebugInstrumentFrame)
                _performanceDebugNextSampleTimestamp =
                    debugNow + Math.Max(1L, Stopwatch.Frequency / 10);
        }
        else
        {
            _performanceDebugInstrumentFrame = false;
        }

        _performanceDebugWasVisible = _showPerformanceDebug;

        if (_performanceDebugInstrumentFrame)
        {
            ResetPerformanceDebugFrame();
            _projection.ResetPerformanceDebugCounters();
        }
        _projection.PerformanceDebugEnabled = _performanceDebugInstrumentFrame;
#endif

        var outputViewport = outputTarget is null
            ? _graphics.Viewport
            : new Viewport(0, 0, outputTarget.Width, outputTarget.Height);
        var (virtualWidth, virtualHeight) = GetVirtualResolution(outputViewport.Width, outputViewport.Height);
        EnsureGameplayRenderTarget(virtualWidth, virtualHeight);
        if (_gameplayRenderTarget is null)
            return;

        _graphics.SetRenderTarget(_gameplayRenderTarget);
        _graphics.Viewport = new Viewport(0, 0, virtualWidth, virtualHeight);
        _projection.Resize(virtualWidth, virtualHeight);
        SyncEditorConstantScrollMode();
        _projection.Compact = _compact;

        // Build current-view anchors before the hit-effect callback runs. Lua keeps
        // the originating chart track ID in each effect; frame.anchors supplies a
        // fresh 3D projection of that same physical track every render, so effects
        // follow camera/view changes without jumping to another bank after a gear
        // transition.
        var laneTick = _tempo?.SecondsToTick(_playSeconds) ?? 0.0;
        GearState? laneState = _chart is not null && _tempo is not null && _gear is not null
            ? RenderGearState(laneTick)
            : null;
        _skinHitEffectAnchorScratch.Clear();
        if (_skinRuntime.SupportsHitEffectRenderer && laneState is { } hitEffectGearState)
            BuildSkinHitEffectAnchorData(hitEffectGearState, _skinHitEffectAnchorScratch);
        _skinRuntime.SetHitEffectAnchors(_skinHitEffectAnchorScratch);

        // SuperFlick warning HUD data must be available before BuildDrawCommands()
        // invokes the gameplay HUD's render() callback. render_notes() runs later,
        // after the HUD command list has already been captured.
        _superFlickWarningScratch.Clear();
        if (laneState is { } warningGearState)
        {
            CollectNeoClassicSuperFlickWarnings(
                GearTimeline.ActiveBankForSide(warningGearState, "left"),
                GearTimeline.ActiveBankForSide(warningGearState, "right"),
                _superFlickWarningScratch);
        }
        _skinRuntime.SetSuperFlickWarnings(_superFlickWarningScratch);

        // Build the Lua skin once for this frame. Negative layers are rendered
        // between the default background and the 3D playfield; non-negative
        // layers are rendered after the normal HUD.
        _skinRuntime.SetCompactMode(_compact);
#if DEBUG
        _skinRuntime.DebugMeasureApiAllocations = _performanceDebugInstrumentFrame;
        var allocStart = GC.GetAllocatedBytesForCurrentThread();
        var skinBuildStartTimestamp = Stopwatch.GetTimestamp();
#endif
        var useVisualizerBackgroundVideo = _chartEditorMode && _editorVisualizerSettingsOpen &&
            GetEditorPreviewVideoVisualizerUseBackgroundVideo();
        double? songBackgroundVideoSeconds = useVisualizerBackgroundVideo
            ? GetEditorVisualizerPreviewVideoSourceSeconds()
            : null;
        _skinDrawCommands = _skinRuntime.BuildDrawCommands(
            virtualWidth,
            virtualHeight,
            _font,
            _uiTimeSeconds,
            _playSeconds,
            _chartEditorMode && _topDownViewEnabled ? "editor" : "gameplay",
            songBackgroundVideoPath: ResolveSongBackgroundVideoPath(),
            songBackgroundVideoSeconds: songBackgroundVideoSeconds,
            immediateSongBackgroundVideoSeek: useVisualizerBackgroundVideo);
#if DEBUG
        _debugSkinBuildMs = ElapsedMilliseconds(skinBuildStartTimestamp);
        _debugAllocSkinBuildBytes += GC.GetAllocatedBytesForCurrentThread() - allocStart;
#endif

        _graphics.Clear(Background);
        WarmFeedbackRenderingIfNeeded();

        var editorGroupInactiveBanks = _chartEditorMode && !_editorPreviewMode && !_compact &&
            _chart is not null && _tempo is not null && _gear is not null &&
            Math.Clamp(_editorPlayfieldConfig.Editor.InactiveBankOpacity, 0f, 1f) > 0.001f &&
            Math.Clamp(_editorPlayfieldConfig.Editor.InactiveBankOpacity, 0f, 1f) < 0.999f;
#if DEBUG
        if (_showGameplayTouchHitAreasDebug)
        {
            if (laneState is { } touchAreaGear)
                BuildGameplayTouchHitAreas(touchAreaGear);
            else
                _gameplayTouchHitAreas.Clear();
        }
#endif

        BeginEditorMultiSelectionRenderFrame();
        if (editorGroupInactiveBanks && laneState is not null)
        {
            PrepareEditorInactiveBankLayer(laneTick, laneState, virtualWidth, virtualHeight);
            // The main target has not had any scene content drawn yet. Clear it
            // again after switching back from the layer target so this remains safe
            // even on graphics drivers that discard contents when an RT is unbound.
            _graphics.Clear(Background);
        }

#if DEBUG
        allocStart = GC.GetAllocatedBytesForCurrentThread();
        var skinDrawStartTimestamp = Stopwatch.GetTimestamp();
        var backgroundDrawStartTimestamp = _performanceDebugInstrumentFrame
            ? Stopwatch.GetTimestamp()
            : 0L;
#endif
        DrawSkinScriptUiLayers(_skinDrawCommands, true, _skinRuntime);
#if DEBUG
        _debugSkinDrawMs = ElapsedMilliseconds(skinDrawStartTimestamp);
        if (_performanceDebugInstrumentFrame)
        {
            _debugBackgroundDrawMs = ElapsedMilliseconds(backgroundDrawStartTimestamp);
            var backgroundCommandCount = 0;
            for (var commandIndex = 0; commandIndex < _skinDrawCommands.Count; commandIndex++)
            {
                var command = _skinDrawCommands[commandIndex];
                var isBetweenDimAndLane =
                    command.Layer >= SkinUiLayerAfterDimBeforeLaneMin &&
                    command.Layer <= SkinUiLayerAfterDimBeforeLaneMax;
                if (command.Layer < 0 && !isBetweenDimAndLane && !command.IsHitEffect &&
                    (command.Kind == SkinDrawCommandKind.Sprite || command.Kind == SkinDrawCommandKind.Sparkles))
                    backgroundCommandCount++;
            }
            _debugBackgroundDrawCommandCount = backgroundCommandCount;
        }
        _debugAllocSkinDrawBytes += GC.GetAllocatedBytesForCurrentThread() - allocStart;
#endif

        // The editor owns its dimmer. Apply it after skin/background layers,
        // then draw the reserved between-dimmer-and-lane skin layer. This keeps
        // rank-up effects visible without letting them cover notes or lanes.
        // 2D always uses DEFAULT DIM; panels always use RANK UP DIM; 3D switches
        // at grade A (and above) and follows the current grade when it changes.
        if (_chartEditorMode)
        {
            var rankUpGrade = _skinRuntime.CurrentGrade is "A" or "S" or "S+" or "SP";
            var useRankUpDim = _editorPanelsViewEnabled || (!_topDownViewEnabled && rankUpGrade);
            var dimPercent = _skinRuntime.GetSkinDisplayNumber(useRankUpDim ? "rank_up_dim" : "default_dim");
            var dimAlpha = (byte)Math.Clamp((int)Math.Round(dimPercent * 2.55), 0, 255);
            if (dimAlpha > 0)
            {
                _spriteBatch.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.NonPremultiplied);
                _spriteBatch.Draw(_pixel, new Rectangle(0, 0, virtualWidth, virtualHeight), new Color((byte)0, (byte)0, (byte)0, dimAlpha));
                _spriteBatch.End();
            }
        }

#if DEBUG
        var rankUpSkinDrawStartTimestamp = Stopwatch.GetTimestamp();
#endif
        DrawSkinScriptUiLayers(_skinDrawCommands, false, _skinRuntime, betweenDimAndLane: true);
#if DEBUG
        _debugSkinDrawMs += ElapsedMilliseconds(rankUpSkinDrawStartTimestamp);
        var laneDrawCallsStart = _debugTexturedDrawCalls;
        var laneVerticesStart = _debugTexturedVertices;
#endif
        // Draw the currently active banks normally. Inactive banks are skipped
        // here and rendered, together with their notes, into a separate layer below.
        _editorActiveBanksOnlyPass = editorGroupInactiveBanks;
#if DEBUG
        allocStart = GC.GetAllocatedBytesForCurrentThread();
#endif
        DrawPlayfield();
        DrawLaneHighlights();
        DrawTransitionFlashes();
        _editorActiveBanksOnlyPass = false;
#if DEBUG
        _debugAllocLaneBytes += GC.GetAllocatedBytesForCurrentThread() - allocStart;
        if (_performanceDebugInstrumentFrame)
        {
            _debugTexturedLaneDrawCalls = _debugTexturedDrawCalls - laneDrawCallsStart;
            _debugTexturedLaneVertices = _debugTexturedVertices - laneVerticesStart;
        }
#endif
        if (editorGroupInactiveBanks && laneState is not null)
        {
            var inactiveBankOpacity = Math.Clamp(_editorPlayfieldConfig.Editor.InactiveBankOpacity, 0f, 1f);
            CompositeEditorInactiveBankLayer(virtualWidth, virtualHeight, inactiveBankOpacity);
            // Draw inactive-bank connector textures only after the bank layer is
            // blended into the scene. This avoids applying inactiveBankOpacity to
            // the whole preview target a second time. Its route lines and placement
            // ring are then drawn as a full-opacity overlay, like the selection
            // highlighter, while only the body/head texture receives preview fade.
            DrawEditorInactiveBankConnectorPreview(laneTick, laneState, inactiveBankOpacity);
        }
        if (_chart is null || _tempo is null || _gear is null)
        {
            DrawOverlay("No chart loaded");
        }
        else
        {
            var currentTick = laneTick;
            var currentState = laneState ?? RenderGearState(currentTick);
#if DEBUG
            var guideDrawCallsStart = _debugTexturedDrawCalls;
            var guideVerticesStart = _debugTexturedVertices;
#endif

            // Beat subdivisions and tempo-change guide lines are editor-only.
            // Do not call their projection/drawing paths during normal gameplay:
            // the judgement line is the only timing line needed while playing.
            if (_chartEditorMode && !_editorPreviewMode)
            {
#if DEBUG
                allocStart = GC.GetAllocatedBytesForCurrentThread();
#endif
                DrawEditorBankSeparators();
                // Keep gameplay beat lines visible behind the translucent panel
                // overlay; the panel tracks also draw their own flat 2D snap grid.
                DrawBeatLines(currentTick, currentState);
                DrawBeatNumbers(currentTick, currentState);
                DrawTempoChanges(currentTick, currentState);
                DrawPlayTickMarker(currentTick, currentState);
#if DEBUG
                _debugAllocBeatTempoBytes += GC.GetAllocatedBytesForCurrentThread() - allocStart;
#endif
            }

            // Only active-bank judge markers remain in the normal pass. Inactive
            // markers were already drawn into the shared faded bank layer above.
            _editorActiveBanksOnlyPass = editorGroupInactiveBanks;
            DrawJudgementLine(currentTick);
            _editorActiveBanksOnlyPass = false;
#if DEBUG
            if (_performanceDebugInstrumentFrame)
            {
                _debugTexturedGuideDrawCalls = _debugTexturedDrawCalls - guideDrawCallsStart;
                _debugTexturedGuideVertices = _debugTexturedVertices - guideVerticesStart;
            }
#endif

#if DEBUG
            var noteDrawCallsStart = _debugTexturedDrawCalls;
            var noteVerticesStart = _debugTexturedVertices;
            var drawNotesStartTimestamp = Stopwatch.GetTimestamp();
            allocStart = GC.GetAllocatedBytesForCurrentThread();
#endif
            _editorActiveBanksOnlyPass = editorGroupInactiveBanks;
            DrawNotes(currentTick, currentState);
            _editorActiveBanksOnlyPass = false;
            if (_chartEditorMode && !_editorPreviewMode)
                DrawEditorProblemNoteMarkers(currentTick, currentState);
#if DEBUG
            _debugAllocNotesBytes += GC.GetAllocatedBytesForCurrentThread() - allocStart;
            _debugDrawNotesMs = ElapsedMilliseconds(drawNotesStartTimestamp);
            if (_performanceDebugInstrumentFrame)
            {
                _debugTexturedNoteDrawCalls = _debugTexturedDrawCalls - noteDrawCallsStart;
                _debugTexturedNoteVertices = _debugTexturedVertices - noteVerticesStart;
            }
#endif
            // The inactive-bank layer is collected first, but the active-bank
            // note pass runs later in the main target. Draw the brackets only
            // after both passes have contributed their bounds so active notes
            // receive the same edited-instance highlight as inactive notes.
            DrawEditorEditedGroupHighlights();

#if DEBUG
            var feedbackDrawCallsStart = _debugTexturedDrawCalls;
            var feedbackVerticesStart = _debugTexturedVertices;
            allocStart = GC.GetAllocatedBytesForCurrentThread();
#endif
            DrawHitAnimations();
            DrawSkinScriptUiLayers(_skinDrawCommands, false, _skinRuntime, hitEffectsOnly: true);
            if (_chartEditorMode && !_editorPreviewMode && !_editorPanelsViewEnabled)
                DrawEditorNotePlacementPreview(currentTick, currentState);
            if (!_editorPreviewMode)
                DrawSelectionOverlay(currentTick, currentState);
            if (_chartEditorMode && !_editorPreviewMode && _editorPanelsViewEnabled)
                DrawEditorPanelsView(currentTick, currentState);
            if (_chartEditorMode && !_editorPreviewMode && !_editorPanelsViewEnabled)
                DrawEditorNoteGroupPlacementPreview(currentTick, currentState);
            if (!_hideDebugHud && !_chartEditorMode)
                DrawHud(currentState, currentTick);
            if (_showAuxTrackDebug && !_chartEditorMode)
                DrawAuxTrackDebugOverlay(currentTick);
#if DEBUG
            _debugAllocFeedbackHudBytes += GC.GetAllocatedBytesForCurrentThread() - allocStart;
            if (_performanceDebugInstrumentFrame)
            {
                _debugTexturedFeedbackDrawCalls = _debugTexturedDrawCalls - feedbackDrawCallsStart;
                _debugTexturedFeedbackVertices = _debugTexturedVertices - feedbackVerticesStart;
            }
#endif
        }

#if DEBUG
        allocStart = GC.GetAllocatedBytesForCurrentThread();
        skinDrawStartTimestamp = Stopwatch.GetTimestamp();
#endif
        DrawSkinScriptUiLayers(_skinDrawCommands, false, _skinRuntime);
#if DEBUG
        _debugSkinDrawMs += ElapsedMilliseconds(skinDrawStartTimestamp);
        _debugAllocSkinDrawBytes += GC.GetAllocatedBytesForCurrentThread() - allocStart;
#endif
        if (_gameplayPaused)
        {
            var pauseSkinDrawn = false;
            if (_pauseSkinRuntime.IsLoaded)
            {
                try
                {
                    _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, true, _pauseSelection);
                    _pauseSkinDrawCommands = _pauseSkinRuntime.BuildDrawCommands(virtualWidth, virtualHeight, _font);
                    if (_pauseSkinRuntime.IsLoaded)
                    {
                        DrawSkinScriptUiLayers(_pauseSkinDrawCommands, false, _pauseSkinRuntime);
                        pauseSkinDrawn = _pauseSkinRuntime.IsLoaded;
                    }
                }
                catch (Exception ex)
                {
                    Program.LogFatal("GAMEPLAY_PAUSE_SKIN_DRAW", ex);
                }
            }

            // A broken/missing Lua pause skin must never make gameplay unpausable.
            if (!pauseSkinDrawn)
                DrawFallbackPauseMenu(virtualWidth, virtualHeight);
        }
        if (_gameplayResultActive)
        {
            _resultSkinDrawCommands = _resultSkinRuntime.BuildDrawCommands(virtualWidth, virtualHeight, _font);
            DrawSkinScriptUiLayers(_resultSkinDrawCommands, false, _resultSkinRuntime);
        }
        // The Problems panel belongs to the editor-control layer: put it above
        // the chart/HUD content but immediately below the toolbar. This keeps
        // the bottom-left controls and their SNAPS popup fully visible and usable.
        if (_chartEditorMode && _chart is not null && _tempo is not null)
        {
            var chartEditorLuaDrawn = false;
            try
            {
                // Artwork is data supplied by the editor; chartEditorInterface.lua
                // owns where/how it is rendered and registers the matching hitboxes.
                if (_chartEditorInterfaceRuntime.IsLoaded && _chartEditorInterfaceRuntime.LastError is null)
                {
                    // Keep album artwork attached to the editor UI runtime even while
                    // the chart is playing or another metadata category is selected.
                    // The media cards and visualizer modal can both request it, and
                    // SetEditorMediaArtwork skips unchanged paths/byte references.
                    _chartEditorInterfaceRuntime.SetEditorMediaArtwork(
                        GetEditorArtworkAssetPath("album"),
                        GetEditorArtworkAssetPath("album_big"),
                        _editorSharedAlbumBytes,
                        _editorSharedAlbumBigBytes);
                }
                _chartEditorInterfaceRuntime.UpdateChartEditorInterfaceState(
                    BuildChartEditorInterfaceState(virtualWidth, virtualHeight));
                var editorCommands = _chartEditorInterfaceRuntime.BuildDrawCommands(
                    virtualWidth, virtualHeight, _font,
                    externalBackgroundVideo: useVisualizerBackgroundVideo
                        ? _skinRuntime.CurrentSongBackgroundVideo
                        : null);
                RefreshChartEditorInterfaceLayoutForActiveScript();
                if (_chartEditorInterfaceRuntime.IsLoaded && _chartEditorInterfaceRuntime.LastError is null)
                {
                    DrawSkinScriptUiLayers(editorCommands, false, _chartEditorInterfaceRuntime);
                    chartEditorLuaDrawn = true;
                }
            }
            catch (Exception ex)
            {
                Program.LogFatal("CHART_EDITOR_INTERFACE_LUA_DRAW", ex);
            }

            if (!chartEditorLuaDrawn)
            {
                if (!_hideDebugHud && !_editorPreviewMode)
                {
                    var fallbackTick = _tempo!.SecondsToTick(_playSeconds);
                    DrawHud(RenderGearState(fallbackTick), fallbackTick);
                }
                if (_showAuxTrackDebug && !_editorPreviewMode)
                    DrawAuxTrackDebugOverlay(_tempo!.SecondsToTick(_playSeconds));
                if (_editorPreviewMode)
                    DrawEditorPreviewToolbar();
                else
                {
                    DrawEditorProblemsPanel(virtualWidth, virtualHeight);
                    DrawEditorBankIndicators();
                    DrawEditorToolbar();
                }
            }

            // The active Lua skin owns the visualizer settings modal. The C# modal
            // remains available only through the emergency/fallback editor renderer.
        }

        // The Lua editor draws the formatter at the active text caret using uiStyle.
        // Keep the C# drawing path only for the stable emergency/fallback editor UI.
        if (_chartEditorMode && !_editorPreviewMode && !IsEditorMetaBbCodeStripRenderedByLua &&
            _editorMetaPanelOpen && _editorMetaBbCodeStripOpen)
            DrawEditorMetaBbCodeStripOverlay(virtualWidth, virtualHeight);

#if DEBUG
        if (_showGameplayTouchHitAreasDebug)
            DrawGameplayTouchHitAreasDebugOverlay();
        if (_showPerformanceDebug)
            DrawPerformanceDebugOverlay();
#endif

        _graphics.SetRenderTarget(outputTarget);
        var backBufferWidth = outputTarget?.Width ?? Math.Max(1, _graphics.PresentationParameters.BackBufferWidth);
        var backBufferHeight = outputTarget?.Height ?? Math.Max(1, _graphics.PresentationParameters.BackBufferHeight);
        var fullBackBufferViewport = new Viewport(0, 0, backBufferWidth, backBufferHeight);
        _graphics.Viewport = fullBackBufferViewport;
        _graphics.RasterizerState = RasterizerState.CullNone;
        _graphics.ScissorRectangle = fullBackBufferViewport.Bounds;
        _graphics.Clear(Color.Black);
        _graphics.Viewport = outputViewport;
        _graphics.BlendState = BlendState.Opaque;
        _graphics.DepthStencilState = DepthStencilState.None;
        _spriteBatch.Begin(
            samplerState: SamplerState.LinearClamp,
            blendState: BlendState.Opaque);
        _spriteBatch.Draw(
            _gameplayRenderTarget,
            new Rectangle(0, 0, outputViewport.Width, outputViewport.Height),
            Color.White);
        _spriteBatch.End();

        // Measure after drawing the diagnostics overlay and compositing the render
        // target. The overlay shown above contains the previous completed frame's
        // value, which is preferable to reporting a partial frame time.
#if DEBUG
        _debugFrameMs = ElapsedMilliseconds(frameStartTimestamp);
        _debugAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - frameAllocStart;
        _debugGc0Delta = Math.Max(0, GC.CollectionCount(0) - gc0Start);
        _debugGc1Delta = Math.Max(0, GC.CollectionCount(1) - gc1Start);
        _debugGc2Delta = Math.Max(0, GC.CollectionCount(2) - gc2Start);

        if (_debugClearProbeFrames > 0)
        {
            _debugClearProbeFrames--;
            _debugClearMaxFrameMs = Math.Max(_debugClearMaxFrameMs, _debugFrameMs);
            _debugClearMaxSkinBuildMs = Math.Max(_debugClearMaxSkinBuildMs, _debugSkinBuildMs);
            _debugClearMaxSkinDrawMs = Math.Max(_debugClearMaxSkinDrawMs, _debugSkinDrawMs);
            _debugClearMaxAllocBytes = Math.Max(_debugClearMaxAllocBytes, _debugAllocatedBytes);
            _debugClearGc0 += _debugGc0Delta;
            _debugClearGc1 += _debugGc1Delta;
            _debugClearGc2 += _debugGc2Delta;
        }
#endif

        // Count only complete gameplay renders made while the opaque transition
        // is holding the intro. The transition cannot reveal the playfield until
        // these full passes have exercised the real chart, skin, and GPU paths.
        if (_playbackStartPending && !_chartEditorMode &&
            _holdGameplayIntroUntilTransitionComplete &&
            _textures.PendingHitAnimationFrames == 0 &&
            _feedbackRenderWarmupDone &&
            _skinRuntime.IsGameplayIntroWarmupReady)
        {
            _gameplayStartupHiddenDrawFrames = Math.Min(
                GameplayStartupHiddenDrawFramesRequired,
                _gameplayStartupHiddenDrawFrames + 1);
#if DEBUG
            Program.LogRuntime(
                $"GAMEPLAY_STARTUP_HIDDEN_FRAME frame={_gameplayStartupHiddenDrawFrames}/{GameplayStartupHiddenDrawFramesRequired} " +
                $"frameMs={_debugFrameMs:0.00} skinBuildMs={_debugSkinBuildMs:0.00} skinDrawMs={_debugSkinDrawMs:0.00} " +
                $"allocatedBytes={_debugAllocatedBytes} gc0={_debugGc0Delta} gc1={_debugGc1Delta} gc2={_debugGc2Delta}");
#else
            Program.LogRuntime(
                $"GAMEPLAY_STARTUP_HIDDEN_FRAME frame={_gameplayStartupHiddenDrawFrames}/{GameplayStartupHiddenDrawFramesRequired}");
#endif
        }
    }

    private (Rectangle Panel, Rectangle[] Buttons, Rectangle SpeedRow) GetFallbackPauseLayout(int width, int height)
    {
        var panelWidth = Math.Min(760, Math.Max(300, width - 40));
        var panelHeight = Math.Min(500, Math.Max(360, height - 40));
        var panel = new Rectangle((width - panelWidth) / 2, (height - panelHeight) / 2, panelWidth, panelHeight);
        var buttonWidth = Math.Min(620, panelWidth - 56);
        var buttonHeight = Math.Clamp((int)MathF.Round(height * 0.048f), 42, 54);
        var buttonGap = Math.Clamp((int)MathF.Round(height * 0.012f), 8, 14);
        var buttonX = panel.X + (panel.Width - buttonWidth) / 2;
        var firstButtonY = panel.Y + (int)MathF.Round(panel.Height * 0.30f);
        var buttons = new Rectangle[3];
        for (var i = 0; i < buttons.Length; i++)
            buttons[i] = new Rectangle(buttonX, firstButtonY + i * (buttonHeight + buttonGap), buttonWidth, buttonHeight);
        var speedRow = new Rectangle(panel.X + 28, panel.Bottom - Math.Max(76, (int)MathF.Round(panel.Height * 0.20f)), panel.Width - 56,
            Math.Max(52, (int)MathF.Round(height * 0.06f)));
        return (panel, buttons, speedRow);
    }

    private void DrawFallbackPauseMenu(int virtualWidth, int virtualHeight)
    {
        if (_pixel is null || _font is null)
            return;

        var layout = GetFallbackPauseLayout(virtualWidth, virtualHeight);
        _spriteBatch.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.NonPremultiplied);
        _spriteBatch.Draw(_pixel, new Rectangle(0, 0, virtualWidth, virtualHeight), new Color(0, 0, 0, 174));
        _spriteBatch.Draw(_pixel, layout.Panel, new Color(14, 15, 18, 250));
        var edge = Math.Max(2, (int)MathF.Round(virtualHeight / 540f));
        _spriteBatch.Draw(_pixel, new Rectangle(layout.Panel.X, layout.Panel.Y, layout.Panel.Width, edge), new Color(232, 185, 76));
        _spriteBatch.Draw(_pixel, new Rectangle(layout.Panel.X, layout.Panel.Bottom - edge, layout.Panel.Width, edge), new Color(65, 66, 70));
        _spriteBatch.Draw(_pixel, new Rectangle(layout.Panel.X, layout.Panel.Y, edge, layout.Panel.Height), new Color(65, 66, 70));
        _spriteBatch.Draw(_pixel, new Rectangle(layout.Panel.Right - edge, layout.Panel.Y, edge, layout.Panel.Height), new Color(65, 66, 70));

        DrawFallbackPauseText("PAUSED", new Vector2(layout.Panel.Center.X, layout.Panel.Y + layout.Panel.Height * 0.13f),
            Math.Clamp(virtualHeight * 0.045f, 28f, 48f), Color.White, centered: true);

        string[] labels = { "CONTINUE", "RETRY SONG", "BACK TO MENU" };
        for (var i = 0; i < layout.Buttons.Length; i++)
        {
            var bounds = layout.Buttons[i];
            var selected = _pauseSelection == i;
            _spriteBatch.Draw(_pixel, bounds, selected ? new Color(85, 64, 24, 255) : new Color(31, 32, 36, 255));
            var border = selected ? new Color(245, 192, 73, 255) : new Color(75, 76, 82, 255);
            _spriteBatch.Draw(_pixel, new Rectangle(bounds.X, bounds.Y, bounds.Width, 2), border);
            _spriteBatch.Draw(_pixel, new Rectangle(bounds.X, bounds.Bottom - 2, bounds.Width, 2), border);
            DrawFallbackPauseText(labels[i], new Vector2(bounds.Center.X, bounds.Center.Y),
                Math.Clamp(virtualHeight * 0.022f, 16f, 24f), Color.White, centered: true);
        }

        var speed = layout.SpeedRow;
        _spriteBatch.Draw(_pixel, speed, _pauseSelection == 3 ? new Color(42, 39, 31, 255) : new Color(24, 25, 28, 255));
        var speedText = $"SCROLL SPEED     {_projection.ScrollSpeedScale:0.00}x     (LEFT / RIGHT)";
        DrawFallbackPauseText(speedText, new Vector2(speed.Center.X, speed.Center.Y),
            Math.Clamp(virtualHeight * 0.018f, 14f, 20f), _pauseSelection == 3 ? new Color(255, 222, 145) : new Color(215, 216, 220), centered: true);
        DrawFallbackPauseText("UP / DOWN: SELECT     CONFIRM: ACTIVATE     BACK: RESUME",
            new Vector2(layout.Panel.Center.X, layout.Panel.Bottom - Math.Max(18, (int)(virtualHeight * 0.025f))),
            Math.Clamp(virtualHeight * 0.014f, 11f, 16f), new Color(145, 148, 156), centered: true);
        _spriteBatch.End();
    }

    private void DrawFallbackPauseText(string text, Vector2 position, float targetHeight, Color color, bool centered)
    {
        var measured = UnicodeTextRenderer.MeasureString(_font, text);
        if (measured.X <= 0 || measured.Y <= 0)
            return;
        var scale = targetHeight / measured.Y;
        var origin = centered ? measured * 0.5f : Vector2.Zero;
        UnicodeTextRenderer.DrawString(_spriteBatch, _font, text, position, color, 0f, origin, scale, SpriteEffects.None, 0f);
    }

    private static (int Width, int Height) GetVirtualResolution(int outputWidth, int outputHeight)
    {
        var height = Math.Max(1, (int)MathF.Round(ChartProjection.ReferenceResolutionHeight));
        var safeOutputHeight = Math.Max(1, outputHeight);
        var aspect = Math.Max(0.1f, outputWidth / (float)safeOutputHeight);
        var width = Math.Max(1, (int)MathF.Round(height * aspect));
        return (width, height);
    }

    private RenderTarget2D EnsureEditorInactiveBankRenderTarget(int width, int height)
    {
        if (_editorInactiveBankRenderTarget is null ||
            _editorInactiveBankRenderTarget.Width != width ||
            _editorInactiveBankRenderTarget.Height != height)
        {
            _editorInactiveBankRenderTarget?.Dispose();
            _editorInactiveBankRenderTarget = NativeResourceDiagnostics.TrackTexture(
                new RenderTarget2D(
                    _graphics,
                    width,
                    height,
                    false,
                    SurfaceFormat.Color,
                    DepthFormat.None,
                    0,
                    RenderTargetUsage.DiscardContents),
                NativeResourceCategory.Editor);
        }

        return _editorInactiveBankRenderTarget!;
    }

    private void PrepareEditorInactiveBankLayer(
        double currentTick, GearState currentState, int width, int height)
    {
        if (_gameplayRenderTarget is null)
            return;

        var target = EnsureEditorInactiveBankRenderTarget(width, height);
        var mainViewport = _graphics.Viewport;
        _graphics.SetRenderTarget(target);
        _graphics.Viewport = new Viewport(0, 0, width, height);
        _graphics.Clear(Color.Transparent);
        _editorActiveBanksOnlyPass = false;
        _editorInactiveBankLayerPass = true;
        try
        {
            // Compose lane surfaces, lane highlights, transition flashes, note
            // heads, bodies, link connectors, and note overlays into the same image.
            DrawPlayfield();
            DrawLaneHighlights();
            DrawTransitionFlashes();
            // Judge textures belong to the same composite as each bank surface
            // and its notes, so the inactive-bank opacity is applied exactly once.
            DrawJudgementLine(currentTick);
            DrawNotes(currentTick, currentState);
        }
        finally
        {
            _editorInactiveBankLayerPass = false;
            _editorActiveBanksOnlyPass = false;
            _graphics.SetRenderTarget(_gameplayRenderTarget);
            _graphics.Viewport = mainViewport;
        }

    }

    private void CompositeEditorInactiveBankLayer(int width, int height, float opacity)
    {
        if (_editorInactiveBankRenderTarget is null || opacity <= 0.001f)
            return;

        // The isolated layer has already resolved all texture overlap internally;
        // apply inactiveBankOpacity once to the finished image.
        _spriteBatch.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.AlphaBlend);
        _spriteBatch.Draw(_editorInactiveBankRenderTarget,
            new Rectangle(0, 0, width, height), Color.White * opacity);
        _spriteBatch.End();
    }

    /// <summary>
    /// Warms the gameplay skin with the same display flags used by editor
    /// gameplay-preview mode. This runs during editor loading, not on the first
    /// preview toggle, and renders into the normal gameplay target which the next
    /// frame clears before drawing the editor scene.
    /// </summary>
    private void PrewarmEditorGameplayPreviewSkin()
    {
        if (!_chartEditorMode || _editorGameplayPreviewSkinWarmupAttempted)
            return;

        // An absent/failed Lua skin uses the built-in C# fallback and has no
        // deferred skin render resources to prepare. Mark the attempt so toggling
        // preview cannot retry a known-unavailable runtime on the interactive path.
        if (!_skinRuntime.IsLoaded)
        {
            _editorGameplayPreviewSkinWarmupAttempted = true;
            return;
        }

        // The Default skin's background panels are lazy GPU assets. Upload them
        // a little at a time while the editor loading overlay is still active;
        // don't let the first visible preview frame pay those uploads.
        using (new LoadTimingScope("editor_gameplay_intro_assets_step"))
            _ = _skinRuntime.PrepareGameplayIntroResourcesStep(1);
        if (!_skinRuntime.AreGameplayIntroAssetsReady)
            return;

        _editorGameplayPreviewSkinWarmupAttempted = true;

        var (width, height) = GetVirtualResolution(_graphics.Viewport.Width, _graphics.Viewport.Height);
        var previousTargets = _graphics.GetRenderTargets();
        var previousViewport = _graphics.Viewport;
        var previousScissor = _graphics.ScissorRectangle;
        var previousBlend = _graphics.BlendState;
        var previousDepth = _graphics.DepthStencilState;
        var previousRasterizer = _graphics.RasterizerState;
        var previousSampler0 = _graphics.SamplerStates[0];
        var previousSampler1 = _graphics.SamplerStates[1];

        var warmed = false;
        try
        {
            using var timing = new LoadTimingScope("editor_gameplay_skin_prewarm");
            EnsureGameplayRenderTarget(width, height);
            if (_gameplayRenderTarget is null)
                return;

            _graphics.SetRenderTarget(_gameplayRenderTarget);
            _graphics.Viewport = new Viewport(0, 0, width, height);
            _graphics.ScissorRectangle = new Rectangle(0, 0, width, height);
            _graphics.Clear(Color.Transparent);

            // Generate commands with the same flags as gameplay preview, then
            // send both layers through the exact renderer used by the normal
            // gameplay frame. This prepares first-use font/shadow atlases, 3D
            // texture composites, sparkles, and SpriteBatch/effect state without
            // running gameplay lifecycle callbacks or starting audio.
            var previousEditorMode = _chartEditorMode && !_editorPreviewMode;
            var previousEditorPreviewMode = _editorPreviewMode;
            var previousPlaying = _playing;
            try
            {
                // Some skins only submit their gameplay HUD while the chart is
                // playing. Expose a temporary active-playback state so those
                // commands also get their first GPU/font preparation here.
                if (!_playing)
                {
                    _playing = true;
                    RefreshSkinGameState();
                }

                _skinRuntime.SetEditorMode(false);
                _skinRuntime.SetEditorPreviewMode(true);
                _skinRuntime.PrepareGameplayAnimationFonts();
                var commands = _skinRuntime.BuildDrawCommands(
                    width, height, _font, _uiTimeSeconds, _playSeconds,
                    _chartEditorMode && _topDownViewEnabled ? "editor" : "gameplay",
                    songBackgroundVideoPath: ResolveSongBackgroundVideoPath());
                warmed = commands.Count > 0;
                DrawSkinScriptUiLayers(commands, true, _skinRuntime);
                DrawSkinScriptUiLayers(commands, false, _skinRuntime, betweenDimAndLane: true);
                DrawSkinScriptUiLayers(commands, false, _skinRuntime);
            }
            finally
            {
                _skinRuntime.SetEditorMode(previousEditorMode);
                _skinRuntime.SetEditorPreviewMode(previousEditorPreviewMode);
                if (_playing != previousPlaying)
                {
                    _playing = previousPlaying;
                    RefreshSkinGameState();
                }
            }
            Program.LogRuntime(
                $"EDITOR_GAMEPLAY_SKIN_PREWARM_DONE warmed={warmed} " +
                $"loaded={_skinRuntime.IsLoaded} error={_skinRuntime.LastError ?? "none"}");
        }
        catch (Exception ex)
        {
            // Preview skin preparation is an optimization, never a reason to make
            // an otherwise valid chart impossible to open. The normal skin path
            // remains available and will surface its own error if it cannot draw.
            Program.LogFatal("EDITOR_GAMEPLAY_SKIN_PREWARM", ex);
        }
        finally
        {
            try
            {
                if (previousTargets.Length == 0)
                    _graphics.SetRenderTarget(null);
                else
                    _graphics.SetRenderTargets(previousTargets);
                _graphics.Viewport = previousViewport;
                _graphics.ScissorRectangle = previousScissor;
                _graphics.BlendState = previousBlend;
                _graphics.DepthStencilState = previousDepth;
                _graphics.RasterizerState = previousRasterizer;
                _graphics.SamplerStates[0] = previousSampler0;
                _graphics.SamplerStates[1] = previousSampler1;
            }
            catch (Exception ex)
            {
                Program.LogFatal("EDITOR_GAMEPLAY_SKIN_PREWARM_RESTORE", ex);
            }
        }
    }

    private void EnsureGameplayRenderTarget(int width, int height)
    {
        // Connector, note-group, and single-note placement previews render to
        // transparent overlays before blending them back. Preserve the in-progress
        // scene while any of those overlay targets is bound; otherwise keep the
        // faster discard-contents path. The single-note preview must be included
        // here because it temporarily switches away from this target every time
        // its hovered grid cell changes.
        var preserveContents = _chartEditorMode && !_editorPreviewMode &&
                               _chart is not null &&
                               (_editorConnectorMode || _editorNoteGroupPlacementArmed ||
                                _editorPlacementEnabled);
        if (_gameplayRenderTarget is not null &&
            _gameplayRenderTarget.Width == width &&
            _gameplayRenderTarget.Height == height &&
            _gameplayRenderTargetPreservesContents == preserveContents)
            return;

        _gameplayRenderTarget?.Dispose();
        _gameplayRenderTarget = NativeResourceDiagnostics.TrackTexture(
            new RenderTarget2D(
                _graphics,
                width,
                height,
                false,
                SurfaceFormat.Color,
                DepthFormat.None,
                0,
                preserveContents ? RenderTargetUsage.PreserveContents : RenderTargetUsage.DiscardContents),
            NativeResourceCategory.Gameplay);
        _gameplayRenderTargetPreservesContents = preserveContents;
    }


    /// <summary>
    /// Finishes the one-time graphics work that would otherwise be deferred to
    /// the first visible editor frames. Uploads hit-animation textures in small
    /// batches, pre-allocates the editor render targets, and primes the feedback
    /// SpriteBatch/audio path while the loading overlay is still active.
    /// </summary>
    internal bool PrepareEditorStartupGraphicsResources()
    {
        if (!_chartEditorMode || _chart is null || _tempo is null)
            return true;

        _textures.ProcessPendingHitAnimationPreload(maxFrames: 6, budgetMilliseconds: 10.0);
        if (_textures.PendingHitAnimationFrames > 0)
            return false;

        PrewarmEditorGameplayPreviewSkin();
        if (!_editorGameplayPreviewSkinWarmupAttempted)
            return false;

        var (width, height) = GetVirtualResolution(_graphics.Viewport.Width, _graphics.Viewport.Height);
        EnsureGameplayRenderTarget(width, height);

        var inactiveBankOpacity = Math.Clamp(_editorPlayfieldConfig.Editor.InactiveBankOpacity, 0f, 1f);
        var needsInactiveBankTarget = !_editorPreviewMode && !_compact &&
            _gear is not null && inactiveBankOpacity > 0.001f && inactiveBankOpacity < 0.999f;
        if (needsInactiveBankTarget)
            _ = EnsureEditorInactiveBankRenderTarget(width, height);

        if (!_feedbackRenderWarmupDone)
        {
            using var timing = new LoadTimingScope("editor_startup_feedback_render_warmup");
            WarmFeedbackRenderingOnHiddenTarget(width, height);
        }

        if (_editorStartupViewWarmupFrames < EditorStartupViewWarmupFramesRequired &&
            _gameplayRenderTarget is not null)
        {
            // Run several complete, input-suppressed editor update/render cycles
            // under the loading cover. A single hidden draw was not enough to
            // exercise all first-use JIT, chart-render caches, Lua UI layout, and
            // GPU pipeline paths before the editor became interactive.
            var warmupStarted = Stopwatch.GetTimestamp();
            try
            {
                _editorStartupWarmupUpdateActive = true;
                try
                {
                    var elapsed = EditorStartupWarmupFrameDuration;
                    var total = TimeSpan.FromTicks(elapsed.Ticks * (_editorStartupViewWarmupFrames + 1));
                    using (new LoadTimingScope("editor_startup_hidden_update"))
                        Update(new GameTime(total, elapsed));
                    _previousKeyboard = Keyboard.GetState();
                }
                finally
                {
                    _editorStartupWarmupUpdateActive = false;
                }

                using (new LoadTimingScope("editor_startup_hidden_view_render"))
                    Draw();
                _editorStartupViewWarmupFrames++;
                Program.LogRuntime(
                    $"EDITOR_STARTUP_HIDDEN_FRAME frame={_editorStartupViewWarmupFrames}/{EditorStartupViewWarmupFramesRequired} " +
                    $"elapsedMs={Stopwatch.GetElapsedTime(warmupStarted).TotalMilliseconds:0.00}");
                if (_editorStartupViewWarmupFrames >= EditorStartupViewWarmupFramesRequired)
                    Program.LogRuntime("EDITOR_STARTUP_WARMUP_DONE frames=" + EditorStartupViewWarmupFramesRequired);
            }
            catch (Exception ex)
            {
                // A hidden warmup is an optimization. Keep a working fallback
                // path if a custom skin or graphics driver rejects preparation.
                _editorStartupViewWarmupFrames = EditorStartupViewWarmupFramesRequired;
                Program.LogFatal("EDITOR_STARTUP_HIDDEN_VIEW_WARMUP", ex);
            }
            finally
            {
                _editorStartupWarmupUpdateActive = false;
                _previousKeyboard = Keyboard.GetState();
            }
        }

        return _textures.PendingHitAnimationFrames == 0 && _feedbackRenderWarmupDone &&
               _gameplayRenderTarget is not null &&
               _editorStartupViewWarmupFrames >= EditorStartupViewWarmupFramesRequired &&
               (!needsInactiveBankTarget || _editorInactiveBankRenderTarget is not null);
    }

    private void WarmFeedbackRenderingOnHiddenTarget(int width, int height)
    {
        if (_gameplayRenderTarget is null || _textures.PendingHitAnimationFrames > 0)
            return;

        var previousTargets = _graphics.GetRenderTargets();
        var previousViewport = _graphics.Viewport;
        var previousScissor = _graphics.ScissorRectangle;
        var previousBlend = _graphics.BlendState;
        var previousDepth = _graphics.DepthStencilState;
        var previousRasterizer = _graphics.RasterizerState;
        var previousSampler0 = _graphics.SamplerStates[0];
        var previousSampler1 = _graphics.SamplerStates[1];

        try
        {
            _graphics.SetRenderTarget(_gameplayRenderTarget);
            _graphics.Viewport = new Viewport(0, 0, width, height);
            _graphics.ScissorRectangle = new Rectangle(0, 0, width, height);
            _graphics.Clear(Background);
            WarmFeedbackRenderingIfNeeded();
        }
        catch (Exception ex)
        {
            // Feedback warm-up is an optimization. A custom driver/device failure
            // must not make an otherwise valid chart impossible to open.
            Program.LogFatal("EDITOR_STARTUP_FEEDBACK_WARMUP", ex);
            _feedbackRenderWarmupDone = true;
        }
        finally
        {
            try
            {
                if (previousTargets.Length == 0)
                    _graphics.SetRenderTarget(null);
                else
                    _graphics.SetRenderTargets(previousTargets);
                _graphics.Viewport = previousViewport;
                _graphics.ScissorRectangle = previousScissor;
                _graphics.BlendState = previousBlend;
                _graphics.DepthStencilState = previousDepth;
                _graphics.RasterizerState = previousRasterizer;
                _graphics.SamplerStates[0] = previousSampler0;
                _graphics.SamplerStates[1] = previousSampler1;
            }
            catch (Exception ex)
            {
                Program.LogFatal("EDITOR_STARTUP_FEEDBACK_WARMUP_RESTORE", ex);
            }
        }
    }

    private void WarmFeedbackRenderingIfNeeded()
    {
        if (_feedbackRenderWarmupDone || _textures.PendingHitAnimationFrames > 0)
            return;

        // Hit textures are prepared in batches during the hidden startup warm-up.
        // The first SpriteBatch submission can still initialize its internal
        // batch/shader state, so exercise that path before the first judgement.
        var textures = new List<Texture2D>();
        if (!_skinRuntime.SupportsHitEffectRenderer)
        {
            foreach (var (variant, frameCount) in new[]
                     {
                         ("regular", _skin.RenderConfig.HitAnimation.Regular.FrameCount),
                         ("multi", _skin.RenderConfig.HitAnimation.Multi.FrameCount),
                         ("long", _skin.RenderConfig.HitAnimation.Long.FrameCount),
                         ("superFlickOuter", _skin.RenderConfig.HitAnimation.SuperFlick.Outer.FrameCount),
                         ("superFlickInner", _skin.RenderConfig.HitAnimation.SuperFlick.Inner.FrameCount)
                     })
            {
                for (var frame = 1; frame <= Math.Max(0, frameCount); frame++)
                {
                    var texture = _textures.GetHitFrame(variant, frame);
                    if (texture is not null)
                        textures.Add(texture);
                }
            }
        }

        for (var digit = 0; digit <= 9; digit++)
        {
            var texture = _textures.GetComboDigit(digit);
            if (texture is not null)
                textures.Add(texture);
        }

        foreach (var key in new[]
                 {
                     "judgement-perfect-plus", "judgement-perfect",
                     "judgement-good", "judgement-miss"
                 })
        {
            var texture = _textures.Get(key);
            if (texture is not null)
                textures.Add(texture);
        }

        if (textures.Count > 0)
        {
            _spriteBatch.Begin(
                samplerState: SamplerState.LinearClamp,
                blendState: BlendState.NonPremultiplied);
            foreach (var texture in textures)
            {
                _spriteBatch.Draw(texture, new Vector2(-10000f, -10000f), null,
                    Color.Transparent, 0f, Vector2.Zero, 0.001f,
                    SpriteEffects.None, 0f);
            }
            _spriteBatch.End();
        }

        // Prime the reusable audio voices. The WavSoundEffect instances are
        // allocated up front, so a real hit no longer needs to create a voice.
        _hitSounds.Warmup();

        // The first judgement can also be the first execution of a whole group of
        // feedback methods. Exercise those paths once now, while we can discard
        // the result, instead of making the first real hit pay the JIT/allocation
        // cost.
        PrepareFeedbackMethods();

        if (_chart is not null && _tempo is not null && _gear is not null)
        {
            var primeEvent = _orderedRenderableEvents.FirstOrDefault(e => !e.IsSuperFlick)
                             ?? _orderedRenderableEvents.FirstOrDefault();
            if (primeEvent is not null)
            {
                var savedAnimations = _hitAnimations.ToArray();
                var savedCombo = _combo;
                var savedJudgement = _lastJudgement;
                var savedJudgementColor = _lastJudgementColor;
                var savedJudgementUiTimer = _judgementUiTimer;
                var savedComboUiTimer = _comboUiTimer;
                var savedComboPulseTimer = _comboPulseTimer;
                var savedJudgementPulseTimer = _judgementPulseTimer;
                var savedEarlyLateUiTimer = _earlyLateUiTimer;
                var savedEarlyLatePulseTimer = _earlyLatePulseTimer;
                var savedTimingOffsetUiTimer = _timingOffsetUiTimer;
                var savedTimingOffsetPulseTimer = _timingOffsetPulseTimer;
                var savedLastTimingOffsetMs = _lastTimingOffsetMs;
                var savedHasTimingOffset = _hasTimingOffset;
                var savedHitDeltaSamples = _hitDeltaSamples.ToArray();

                _hitAnimations.Clear();
                _combo = 1;
                _lastJudgement = "PERFECT";
                _lastJudgementColor = Color.Yellow;
                TriggerComboPulse();
                StartJudgementUiLifetime();
                StartTimingUi(1.0, JudgementTier.Perfect);
                RecordHitDelta(1.0, JudgementTier.Perfect);
                if (!_skinRuntime.SupportsHitEffectRenderer)
                    StartHitAnimation(primeEvent);

                DrawHitAnimations();
                DrawHud(RenderGearState(_tempo.SecondsToTick(_playSeconds)),
                    _tempo.SecondsToTick(_playSeconds));

                _graphics.Clear(Background);

                _hitAnimations.Clear();
                _hitAnimations.AddRange(savedAnimations);
                _combo = savedCombo;
                _lastJudgement = savedJudgement;
                _lastJudgementColor = savedJudgementColor;
                _judgementUiTimer = savedJudgementUiTimer;
                _comboUiTimer = savedComboUiTimer;
                _comboPulseTimer = savedComboPulseTimer;
                _judgementPulseTimer = savedJudgementPulseTimer;
                _earlyLateUiTimer = savedEarlyLateUiTimer;
                _earlyLatePulseTimer = savedEarlyLatePulseTimer;
                _timingOffsetUiTimer = savedTimingOffsetUiTimer;
                _timingOffsetPulseTimer = savedTimingOffsetPulseTimer;
                _lastTimingOffsetMs = savedLastTimingOffsetMs;
                _hasTimingOffset = savedHasTimingOffset;
                _hitDeltaSamples.Clear();
                _hitDeltaSamples.AddRange(savedHitDeltaSamples);
            }
        }

        _feedbackRenderWarmupDone = true;
    }

    private static void PrepareFeedbackMethods()
    {
        foreach (var name in new[]
                 {
                     nameof(RegisterHit), nameof(PlayHitSound), nameof(ApplyJudgement),
                     nameof(StartHitAnimation), nameof(TriggerComboPulse), nameof(StartJudgementUiLifetime),
                     nameof(StartTimingUi), nameof(RecordHitDelta), nameof(DrawHitAnimations),
                     nameof(DrawHud), nameof(DrawComboSprite), nameof(DrawJudgementSprite),
                     nameof(DrawTimingFeedbackUi), nameof(DrawHitDeltaBar), nameof(GetHitAnimationFrame)
                 })
        {
            var method = typeof(Playfield).GetMethod(
                name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic);
            if (method is not null)
                RuntimeHelpers.PrepareMethod(method.MethodHandle);
        }
    }

    private (int First, int Last) GetGameplayEventRange(double currentSeconds)
    {
        // Gameplay only needs the timing window plus a tiny margin. Events farther
        // away cannot be hit this frame and will be resolved when their turn comes.
        const double lookBehind = 0.30;
        const double lookAhead = 0.150 + 0.01;
        var first = LowerBound(_eventSeconds, currentSeconds - lookBehind);
        var last = UpperBound(_eventSeconds, currentSeconds + lookAhead);
        return (Math.Max(0, first - 1), Math.Min(_orderedRenderableEvents.Count, last + 1));
    }

    private void DrawPlayfield()
    {
        _skinPlayfieldUnifiedRendererThisPass = false;
        _skinPlayfieldReplacesJudgementLineThisPass = false;
        var currentTick = _tempo?.SecondsToTick(_playSeconds) ?? 0;
        var state = RenderGearState(currentTick);
        var laneTexture = _textures.Get("lane");
        var lineTexture = _textures.Get("line");
        // Lane surfaces and their guide-line textures are Lua-rendered in every
        // playfield mode that has a chart clock, including the normal editor.
        // Native editor-only overlays (beat lines, selection, tempo guides, etc.)
        // are drawn separately and are intentionally unaffected by this switch.
        var useSkinRenderer = CanUseSkinPlayfieldEffects && _skinRuntime.SupportsPlayfieldRenderer;
        if (useSkinRenderer)
        {
            laneTexture ??= _skinRuntime.PlayfieldGeometryWhiteTexture;
            lineTexture ??= _skinRuntime.PlayfieldGeometryWhiteTexture;
        }
        var useSkinLaneLineRenderer = CanUseSkinPlayfieldEffects && _skinRuntime.SupportsLaneLineRenderer;
        if (laneTexture is null && lineTexture is null && !useSkinLaneLineRenderer)
            return;

        var signature = ComputeLaneMeshCacheSignature(state);
        if (_laneMeshCacheSignature != signature)
            InvalidateLaneMeshCache();
        _laneMeshCacheSignature = signature;

        var laneCommands = _laneCommandsScratch;
        var lineCommands = _lineCommandsScratch;
        laneCommands.Clear();
        lineCommands.Clear();

        foreach (var bank in VisibleBanks(state))
        {
            if (!ShouldRenderBankInCurrentEditorPass(bank.Side, bank.Bank, state))
                continue;

            var isTransitionBank = _bankSwitchTransitions.TryGetValue(bank.Side, out var transition) &&
                                   transition.Active &&
                                   string.Equals(transition.Bank, bank.Bank, StringComparison.OrdinalIgnoreCase);

            if (!isTransitionBank && _laneBankMeshCache.TryGetValue((bank.Side, bank.Bank), out var cached))
            {
                laneCommands.AddRange(cached.Lane);
                lineCommands.AddRange(cached.Line);
                continue;
            }

            var built = BuildLaneBankMeshes(bank.Side, bank.Bank, laneTexture, lineTexture);
            laneCommands.AddRange(built.Lane);
            lineCommands.AddRange(built.Line);

            // Never overwrite a neutral cached bank with a transition frame.
            // Once the transition is finished, the existing neutral cache is valid
            // again and the expensive dynamic geometry disappears automatically.
            if (!isTransitionBank)
                _laneBankMeshCache[(bank.Side, bank.Bank)] = built;
        }

        if (useSkinRenderer)
        {
            var control = ApplySkinPlayfieldSurfaceRenderer(laneCommands, lineCommands, state, currentTick);
            _skinPlayfieldUnifiedRendererThisPass = control.Unified;
            _skinPlayfieldReplacesJudgementLineThisPass = control.Unified && control.ReplaceJudgementLine;
            if (!control.Unified && useSkinLaneLineRenderer)
                ApplySkinLaneLineRenderer(lineCommands, state, currentTick);
        }
        else if (useSkinLaneLineRenderer)
        {
            ApplySkinLaneLineRenderer(lineCommands, state, currentTick);
        }

        _graphics.BlendState = BlendState.AlphaBlend;
        _graphics.RasterizerState = RasterizerState.CullNone;
        DrawLaneTextureMeshLayers(laneCommands, lineCommands, state);
    }

    private void BuildSkinLaneLineAnchors(GearState state)
    {
        var bankAnchors = _skinLaneLineBankAnchorScratch;
        var laneAnchors = _skinLaneLineAnchorScratch;
        bankAnchors.Clear();
        laneAnchors.Clear();

        foreach (var visibleBank in VisibleBanks(state))
        {
            if (!ShouldRenderBankInCurrentEditorPass(visibleBank.Side, visibleBank.Bank, state))
                continue;

            var bankEdges = _projection.LaneBankEdgesNormalized(visibleBank.Side, visibleBank.Bank);
            var bankWidth = Math.Max(0.0001f, bankEdges.Right - bankEdges.Left);
            var bankCenter = (bankEdges.Left + bankEdges.Right) * 0.5f;
            var nearDepth = _projection.DepthForExtendedLaneNear(visibleBank.Side, visibleBank.Bank);
            var sideGear = visibleBank.Bank == "Center"
                ? "2K"
                : visibleBank.Side == "left" ? state.LeftMode : state.RightMode;

            bankAnchors.Add(new SkinLaneLineAnchorSnapshot(
                visibleBank.Side,
                visibleBank.Bank,
                state.GlobalMode,
                sideGear,
                visibleBank.Active,
                visibleBank.Active,
                -1,
                -1,
                0f,
                1f,
                bankCenter,
                bankWidth,
                bankEdges.Left,
                bankEdges.Right,
                nearDepth,
                _projection.LaneLineNearWidth,
                _projection.LaneLineFarWidth,
                1f));

            var activeColumns = ActiveColumns(visibleBank.Side, visibleBank.Bank);
            for (var column = 0; column < 3; column++)
            {
                var columnEdges = ColumnEdges(visibleBank.Side, visibleBank.Bank, column);
                var columnWidth = Math.Max(0.0001f, columnEdges.Right - columnEdges.Left);
                var columnCenter = (columnEdges.Left + columnEdges.Right) * 0.5f;
                var active = activeColumns.Contains(column);
                var track = TryGetTrackForBankColumn(visibleBank.Side, visibleBank.Bank, column, out var mappedTrack)
                    ? mappedTrack
                    : -1;
                // Match BuildLaneBankMeshes exactly: mapped columns use the
                // track's canonical normalized position; decorative columns use
                // their physical column center.
                var lineCenter = track >= 0 ? _projection.LaneNormalizedX(track) : columnCenter;
                var outwardSign = visibleBank.Side == "left" ? -1f : 1f;
                var x = (lineCenter - bankCenter) / bankWidth * outwardSign;
                var width = columnWidth / bankWidth;
                var opacity = active ? 1f : Math.Clamp(_projection.OuterTrackOpacity, 0f, 1f);

                laneAnchors.Add(new SkinLaneLineAnchorSnapshot(
                    visibleBank.Side,
                    visibleBank.Bank,
                    state.GlobalMode,
                    sideGear,
                    visibleBank.Active,
                    active,
                    track,
                    column,
                    x,
                    width,
                    lineCenter,
                    columnWidth,
                    bankEdges.Left,
                    bankEdges.Right,
                    nearDepth,
                    _projection.LaneLineNearWidth,
                    _projection.LaneLineFarWidth,
                    opacity));
            }
        }
    }

    private void AppendSkinLaneLineDrawRequests(List<LaneTextureMeshCommand> lineCommands)
    {
        var requests = _skinRuntime.LaneLineDrawRequests;
        for (var i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            var texture = request.Asset?.Texture ?? _skinRuntime.PlayfieldGeometryWhiteTexture;
            var command = BuildLaneLineTextureMesh(
                texture,
                request.Side,
                request.CenterNormalized,
                request.NearDepth,
                request.HalfNormalizedWidth,
                request.Bank,
                request.NearWidth,
                request.FarWidth) with
            {
                Opacity = request.Alpha,
                Tint = request.Tint,
                Layer = request.Layer
            };
            lineCommands.Add(command);
        }
        _skinRuntime.ClearLaneLineDrawRequests();
    }

    private void ApplySkinLaneLineRenderer(
        List<LaneTextureMeshCommand> lineCommands,
        GearState state,
        double currentTick)
    {

        BuildSkinLaneLineAnchors(state);
        var replaced = _skinRuntime.InvokeLaneLineRenderer(
            _skinLaneLineBankAnchorScratch, _skinLaneLineAnchorScratch, _playSeconds, currentTick);
        if (!replaced)
        {
            _skinRuntime.ClearLaneLineDrawRequests();
            return;
        }

        // Returning true means the legacy skin owns the complete lane-line
        // layer, including the ability to intentionally submit no lines.
        lineCommands.Clear();
        AppendSkinLaneLineDrawRequests(lineCommands);
    }

    private void DrawLaneTextureMeshLayers(
        List<LaneTextureMeshCommand> laneCommands,
        List<LaneTextureMeshCommand> lineCommands,
        GearState state)
    {
        var laneQuadRequests = _skinRuntime.LaneQuadDrawRequests;
        if (laneCommands.Count == 0 && lineCommands.Count == 0 && laneQuadRequests.Count == 0)
            return;

        var minimumLayer = int.MaxValue;
        var maximumLayer = int.MinValue;
        for (var i = 0; i < laneCommands.Count; i++)
        {
            minimumLayer = Math.Min(minimumLayer, laneCommands[i].Layer);
            maximumLayer = Math.Max(maximumLayer, laneCommands[i].Layer);
        }
        for (var i = 0; i < lineCommands.Count; i++)
        {
            minimumLayer = Math.Min(minimumLayer, lineCommands[i].Layer);
            maximumLayer = Math.Max(maximumLayer, lineCommands[i].Layer);
        }
        for (var i = 0; i < laneQuadRequests.Count; i++)
        {
            minimumLayer = Math.Min(minimumLayer, laneQuadRequests[i].Layer);
            maximumLayer = Math.Max(maximumLayer, laneQuadRequests[i].Layer);
        }

        var lanesAtLayer = _laneLayerScratch;
        var additiveLanesAtLayer = _laneLayerAdditiveScratch;
        var linesAtLayer = _lineLayerScratch;
        for (var layer = minimumLayer; layer <= maximumLayer; layer++)
        {
            lanesAtLayer.Clear();
            additiveLanesAtLayer.Clear();
            for (var i = 0; i < laneCommands.Count; i++)
            {
                var command = laneCommands[i];
                if (command.Layer != layer)
                    continue;
                if (string.Equals(command.Blend, "add", StringComparison.OrdinalIgnoreCase))
                    additiveLanesAtLayer.Add(command);
                else
                    lanesAtLayer.Add(command);
            }
            if (lanesAtLayer.Count > 0)
                DrawLaneTextureMeshes(lanesAtLayer, BlendState.NonPremultiplied, debugOrbitKind: 1, state: state);
            if (additiveLanesAtLayer.Count > 0)
                DrawLaneTextureMeshes(additiveLanesAtLayer, BlendState.Additive, debugOrbitKind: 1, state: state);

            linesAtLayer.Clear();
            for (var i = 0; i < lineCommands.Count; i++)
            {
                if (lineCommands[i].Layer == layer)
                    linesAtLayer.Add(lineCommands[i]);
            }
            if (linesAtLayer.Count > 0)
                DrawLaneTextureMeshes(linesAtLayer, debugOrbitKind: 2, state: state);

            // All skin-owned playfield primitives share this same Z-index loop.
            // Lane quads are submitted after lane and line meshes at equal layer;
            // a higher skin layer can place them above either primitive.
            DrawSkinLaneQuadRequestsAtLayer(layer, "playfield", "skin_playfield_lane_quad");
        }
        lanesAtLayer.Clear();
        additiveLanesAtLayer.Clear();
        linesAtLayer.Clear();
        _skinRuntime.ClearLaneQuadDrawRequests();
    }

    private SkinPlayfieldRendererControl ApplySkinPlayfieldSurfaceRenderer(
        List<LaneTextureMeshCommand> laneCommands,
        List<LaneTextureMeshCommand> lineCommands,
        GearState state,
        double currentTick)
    {
        var geometry = _skinPlayfieldSurfaceScratch;
        geometry.Clear();
        for (var i = 0; i < laneCommands.Count; i++)
        {
            var item = laneCommands[i];
            geometry.Add(new SkinPlayfieldSurfaceGeometrySnapshot(
                item.Vertices, item.Depth, item.Side, item.Bank,
                item.CenterNormalized, item.HalfNormalizedWidth,
                item.IsTransition, false, item.NearDepth, item.Opacity, Role: "lane"));
        }
        for (var i = 0; i < lineCommands.Count; i++)
        {
            var item = lineCommands[i];
            geometry.Add(new SkinPlayfieldSurfaceGeometrySnapshot(
                item.Vertices, item.Depth, item.Side, item.Bank,
                item.CenterNormalized, item.HalfNormalizedWidth,
                item.IsTransition, true, item.NearDepth, item.Opacity, Role: "line"));
        }

        // Neo-Classic's outside bank strips are a physical extension of the bank
        // surface, not a scaled copy of whichever lane happens to be outermost.
        // Build them only in compact/collapsed mode and deliberately use the
        // neutral projection so SuperFlick bank-orbit transitions cannot rotate
        // or hide the edge.
        if (_skinRuntime.IsNeoClassic && _projection.Compact)
            AppendNeoClassicCompactBankEdges(geometry, state);

        var replaced = _skinReplacedLaneVertices;
        replaced.Clear();
        var customLanes = _skinLaneCommandScratch;
        var customLines = _skinLineCommandScratch;
        customLanes.Clear();
        customLines.Clear();

        var judges = _skinJudgementLineAnchorScratch;
        var lanes = _skinJudgementLineLaneScratch;
        BuildSkinJudgeAnchorData(
            state, judges, lanes,
            includeInactiveColumns: true,
            useJudgeOpacity: false);
        BuildSkinLaneLineAnchors(state);
        var control = default(SkinPlayfieldRendererControl);
        var replaceRequested = _skinRuntime.InvokePlayfieldSurfaceRenderer(
            geometry, judges, lanes,
            _skinLaneLineBankAnchorScratch, _skinLaneLineAnchorScratch,
            _playSeconds, currentTick, out control);
        var requests = _skinRuntime.PlayfieldSurfaceDrawRequests;
        for (var i = 0; i < requests.Count; i++)
        {
            var request = requests[i];
            var snapshot = request.Geometry.Snapshot;
            var effectiveOpacity = request.RespectGeometryOpacity
                ? snapshot.Opacity * request.Alpha
                : request.Alpha;
            var customCommand = new LaneTextureMeshCommand(
                request.Asset?.Texture ?? _skinRuntime.PlayfieldGeometryWhiteTexture,
                snapshot.Vertices,
                snapshot.Depth,
                snapshot.IsTransition,
                snapshot.Side,
                snapshot.Bank,
                snapshot.CenterNormalized,
                snapshot.HalfNormalizedWidth,
                snapshot.IsLine,
                snapshot.NearDepth,
                effectiveOpacity,
                request.Tint,
                request.Layer,
                request.ScaleX,
                request.ScaleY,
                request.OffsetX,
                request.OffsetY,
                request.AnchorX,
                request.AnchorY,
                request.Blend,
                snapshot.Preprojected);

            if (snapshot.IsLine)
                customLines.Add(customCommand);
            else
                customLanes.Add(customCommand);

            if (replaceRequested)
                replaced.Add(snapshot.Vertices);
        }

        if (control.Unified)
        {
            if (control.ReplaceSurfaces)
                laneCommands.Clear();
            if (control.ReplaceLaneLines)
                lineCommands.Clear();
        }
        else if (replaceRequested && replaced.Count > 0)
        {
            for (var i = laneCommands.Count - 1; i >= 0; i--)
            {
                var source = laneCommands[i].Vertices;
                if (ContainsVertexArrayReference(replaced, source))
                    laneCommands.RemoveAt(i);
            }
            for (var i = lineCommands.Count - 1; i >= 0; i--)
            {
                var source = lineCommands[i].Vertices;
                if (ContainsVertexArrayReference(replaced, source))
                    lineCommands.RemoveAt(i);
            }
        }

        if (customLanes.Count > 0)
        {
            laneCommands.AddRange(customLanes);
            customLanes.Clear();
        }
        if (customLines.Count > 0)
        {
            lineCommands.AddRange(customLines);
            customLines.Clear();
        }

        if (control.Unified)
            AppendSkinLaneLineDrawRequests(lineCommands);
        else
            _skinRuntime.ClearLaneLineDrawRequests();

        _skinRuntime.ClearPlayfieldSurfaceDrawRequests();
        return control;
    }

    private void AppendNeoClassicCompactBankEdges(
        List<SkinPlayfieldSurfaceGeometrySnapshot> geometry,
        GearState state)
    {
        foreach (var side in Sides)
        {
            var bank = GearTimeline.ActiveBankForSide(state, side);
            if (string.IsNullOrWhiteSpace(bank) ||
                !ShouldRenderBankInCurrentEditorPass(side, bank, state))
                continue;

            var bankEdges = _projection.LaneBankEdgesNormalized(side, bank);
            var bankCenter = (bankEdges.Left + bankEdges.Right) * 0.5f;
            var innerX = side == "left" ? bankEdges.Right : bankEdges.Left;
            var outerX = side == "left" ? bankEdges.Left : bankEdges.Right;
            var nearTravel = -Math.Max(0f, _projection.LaneEndLength) * _projection.ResolutionScale;
            var farTravel = Math.Max(1f,
                _projection.LaneTravelDistanceForNormalizedX(bankCenter, side, bank));

            // Follow the complete lane surface, including its extension below
            // the judge line. All four points at each row use one shared depth,
            // and the neutral projector deliberately omits SuperFlick rotation.
            var nearInner = _projection.CameraSpacePointAtLaneTravelSharedDepth(
                innerX, nearTravel, bankCenter, side, bank);
            var nearOuter = _projection.CameraSpacePointAtLaneTravelSharedDepth(
                outerX, nearTravel, bankCenter, side, bank);
            var farInner = _projection.CameraSpacePointAtLaneTravelSharedDepth(
                innerX, farTravel, bankCenter, side, bank);
            var farOuter = _projection.CameraSpacePointAtLaneTravelSharedDepth(
                outerX, farTravel, bankCenter, side, bank);

            var nearAcross = nearOuter - nearInner;
            var farAcross = farOuter - farInner;
            var nearWidth = nearAcross.Length();
            var farWidth = farAcross.Length();
            if (!float.IsFinite(nearWidth) || !float.IsFinite(farWidth) ||
                nearWidth <= 0.0001f || farWidth <= 0.0001f)
                continue;

            // Match the 95%-width track fill: its outside edge is 2.5% of
            // one track inward from the physical bank boundary. Centering the
            // 10%-wide trim at 52.5% puts its inner edge exactly against that
            // fill, with the remaining width extending outside the bank.
            var nearDirection = nearAcross / nearWidth;
            var farDirection = farAcross / farWidth;
            var nearTrackWidth = nearWidth / 3f;
            var farTrackWidth = farWidth / 3f;
            var nearTrimInner = nearOuter - nearDirection * (nearTrackWidth * 0.025f);
            var farTrimInner = farOuter - farDirection * (farTrackWidth * 0.025f);
            var nearTrimOuter = nearTrimInner + nearDirection * (nearTrackWidth * 0.10f);
            var farTrimOuter = farTrimInner + farDirection * (farTrackWidth * 0.10f);

            var vertices = new VertexPositionColorTexture[6];
            vertices[0] = new VertexPositionColorTexture(
                farTrimInner, Color.White, new Vector2(0f, 0f));
            vertices[1] = new VertexPositionColorTexture(
                farTrimOuter, Color.White, new Vector2(1f, 0f));
            vertices[2] = new VertexPositionColorTexture(
                nearTrimOuter, Color.White, new Vector2(1f, 1f));
            vertices[3] = new VertexPositionColorTexture(
                farTrimInner, Color.White, new Vector2(0f, 0f));
            vertices[4] = new VertexPositionColorTexture(
                nearTrimOuter, Color.White, new Vector2(1f, 1f));
            vertices[5] = new VertexPositionColorTexture(
                nearTrimInner, Color.White, new Vector2(0f, 1f));

            var depth = Math.Max(
                Math.Max(-farTrimInner.Z, -farTrimOuter.Z),
                Math.Max(-nearTrimInner.Z, -nearTrimOuter.Z));
            var bankWidthNormalized = Math.Max(0.0001f, bankEdges.Right - bankEdges.Left);
            var trackEdgeWidthNormalized = bankWidthNormalized / 3f * 0.10f;
            var edgeCenter = side == "left"
                ? bankEdges.Left - trackEdgeWidthNormalized * 0.25f
                : bankEdges.Right + trackEdgeWidthNormalized * 0.25f;

            geometry.Add(new SkinPlayfieldSurfaceGeometrySnapshot(
                vertices,
                depth,
                side,
                bank,
                edgeCenter,
                trackEdgeWidthNormalized * 0.5f,
                false,
                false,
                0f,
                1f,
                Role: "bank_edge",
                Preprojected: true));
        }
    }

    private static bool ContainsVertexArrayReference(
        List<VertexPositionColorTexture[]> arrays,
        VertexPositionColorTexture[] candidate)
    {
        for (var i = 0; i < arrays.Count; i++)
        {
            if (ReferenceEquals(arrays[i], candidate))
                return true;
        }
        return false;
    }

    private (List<LaneTextureMeshCommand> Lane, List<LaneTextureMeshCommand> Line) BuildLaneBankMeshes(
        string side,
        string bank,
        Texture2D? laneTexture,
        Texture2D? lineTexture)
    {
        var laneCommands = new List<LaneTextureMeshCommand>(3);
        var lineCommands = new List<LaneTextureMeshCommand>(3);
        // The lane surface itself owns the behind-camera extension. Both the
        // 3D and legacy paths use the configured LaneEndLength; the
        // 3D path carries that near depth into its physical 3D bank surface.
        var nearLaneDepth = _projection.DepthForExtendedLaneNear(side, bank);
        var columns = ActiveColumns(side, bank);

        foreach (var column in Columns)
        {
            var activeColumn = columns.Contains(column);
            var center = LaneColumnCenter(side, bank, column);
            if (TryGetTrackForBankColumn(side, bank, column, out var laneTrack))
                center = _projection.LaneNormalizedX(laneTrack);

            var columnOpacity = activeColumn
                ? 1f
                : Math.Clamp(_projection.OuterTrackOpacity, 0f, 1f);

            // Decorative outer columns in 1K and 2K banks keep their lane surface
            // and lane line, but both are dimmed by the same configured opacity.
            if (lineTexture is not null)
            {
                var halfWidth = LaneColumnHalfWidth(side, bank);
                lineCommands.Add(BuildLaneLineTextureMesh(
                    lineTexture,
                    side,
                    center,
                    nearLaneDepth,
                    halfWidth,
                    bank,
                    _projection.LaneLineNearWidth,
                    _projection.LaneLineFarWidth) with { Opacity = columnOpacity, Layer = 1 });
            }

            if (laneTexture is not null)
            {
                var laneWidthRatio = _projection.LaneTrackWidth <= 0.001f ? 1f : _projection.LaneTextureWidth / _projection.LaneTrackWidth;
                var halfWidth = LaneColumnHalfWidth(side, bank) * laneWidthRatio;
                laneCommands.Add(BuildLaneTextureMesh(laneTexture, side, center, nearLaneDepth, halfWidth, bank)
                    with { Opacity = columnOpacity });
            }
        }

        return (laneCommands, lineCommands);
    }
}
