using TSC;
using TSC.Ares;
using TSC.Input;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Color = Microsoft.Xna.Framework.Color;
using Keys = Microsoft.Xna.Framework.Input.Keys;
using ButtonState = Microsoft.Xna.Framework.Input.ButtonState;
using Rectangle = Microsoft.Xna.Framework.Rectangle;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO.Compression;

namespace TSC.Rendering;

public sealed partial class Playfield
{
#if DEBUG
    private sealed class LoadTimingScope : IDisposable
    {
        private readonly string _stage;
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly long _allocatedBytesAtStart = GC.GetAllocatedBytesForCurrentThread();
        private readonly long _managedBytesAtStart = GC.GetTotalMemory(forceFullCollection: false);

        public LoadTimingScope(string stage) => _stage = stage;

        public void Dispose()
        {
            var allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - _allocatedBytesAtStart;
            var managedDeltaBytes = GC.GetTotalMemory(forceFullCollection: false) - _managedBytesAtStart;
            Program.LogRuntime(
                $"LOAD_TIMING stage={_stage} elapsedMs={_stopwatch.Elapsed.TotalMilliseconds:0.00} " +
                $"allocatedBytes={allocatedBytes} managedDeltaBytes={managedDeltaBytes}");
        }
    }
#else
    // Keep the using sites allocation-free in shipping builds.
    private readonly struct LoadTimingScope : IDisposable
    {
        public LoadTimingScope(string stage) { }
        public void Dispose() { }
    }
#endif

    public event Action? OpenFpkRequested;
    public event Action? OpenAresRequested;
    public event Action? ImportEditorSongRequested;
    public event Action<string>? EditorMediaPickRequested;
    public event Action? EditorPreviewVideoExportRequested;
    public event Action<double, double>? EditorPreviewSaveRequested;
    public event Action? EditorExitRequested;
    public event Action? EditorSettingsRequested;

    private Action<double, string, string>? _editorExportProgressReporter;

    internal void SetEditorExportProgressReporter(Action<double, string, string>? reporter)
        => _editorExportProgressReporter = reporter;

    private void ReportEditorExportProgress(double progress, string stage, string item = "")
        => _editorExportProgressReporter?.Invoke(progress, stage, item);

    private sealed class EditorDifficultyState
    {
        public required AresChart Chart { get; init; }
        public string? SourcePath { get; set; }
        public required string SourceName { get; set; }
        public string? FpkChartName { get; set; }
        // Compressed song data is immutable after extraction and shared by all
        // difficulty states; never mutate this buffer in place.
        public byte[]? MusicBytes { get; set; }
        public bool ImportedSongAudio { get; set; }
        public bool HasSourceChart { get; set; }
        public byte[]? AresHeaderTemplate { get; set; }
    }

    private static readonly string[] EditorDifficultyCodes = { "ez", "nm", "hd", "ex", "xt" };
    private static readonly string[] EditorDifficultyNames = { "Easy", "Normal", "Hard", "Expert", "Extra" };
    private static readonly string[] EditorMetaCategories = { "SONG", "MEDIA", "JUDGEMENT", "STATS", "TEST" };
    private static readonly string[] SongBackgroundVideoAssetNames = { "video.webm", "video.mp4" };
    private readonly Dictionary<string, EditorDifficultyState> _editorDifficultyStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AresChart, double?> _editorLevelEstimateCache = new(ReferenceEqualityComparer.Instance);
    private AresChart? _editorInitialChartBpmCacheChart;
    private long _editorInitialChartBpmCacheRevision = -1;
    private double _editorInitialChartBpmCacheValue = 120.0;
    private readonly HashSet<string> _editorDeletedDifficultyCodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _editorCommittedDeletedDifficultyCodes = new(StringComparer.OrdinalIgnoreCase);
    private bool _editorDifficultySessionActive;
    private bool _switchingEditorDifficulty;
    private string? _editorActiveDifficultyCode;
    private string? _editorDifficultyDiscoverySourcePath;
    private byte[]? _editorSharedMusicBytes;
    private bool _editorSharedSongImportedAudio;
    private byte[]? _editorSharedAlbumBytes;
    private byte[]? _editorSharedAlbumBigBytes;
    private byte[]? _editorSharedVideoBytes;
    private string _editorSharedVideoExtension = ".webm";
    private bool _editorSharedVideoRemoved;
    private string? _songBackgroundVideoTemporaryPath;
    private byte[]? _songBackgroundVideoTemporaryBytes;
    private string? _songBackgroundVideoTemporaryExtension;
    private readonly HashSet<string> _songBackgroundVideoTemporaryPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool _songBackgroundVideoPathCacheValid;
    private string? _songBackgroundVideoPathCacheSource;
    private string? _songBackgroundVideoPathCacheResult;
    private string? _resultArtworkAlbumPathOverride;
    private string? _resultArtworkAlbumBigPathOverride;
    private readonly HashSet<string> _editorCustomJudgementWindowEnabledDifficulties = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _editorDisabledDifficultyCodes = new(StringComparer.OrdinalIgnoreCase);
    private bool _editorCustomJudgementWindowsEnabled
    {
        get => IsEditorCustomJudgementWindowsEnabled(_editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName));
        set
        {
            var code = GetEditorDifficultyCode(_editorActiveDifficultyCode ?? _chart?.Difficulty, _sourceName);
            if (value) _editorCustomJudgementWindowEnabledDifficulties.Add(code);
            else _editorCustomJudgementWindowEnabledDifficulties.Remove(code);
        }
    }
    private bool? _editorExtraDifficultyEnabledFromMetadata;
    private string _editorMetaCategory = "SONG";
    private int _editorMetaScrollOffset;
    private readonly TSC.UI.SmoothScrollHandler _editorMetaScroll = new();
    private bool _editorMetaExportExpanded;
    private bool _editorMetaDeleteConfirmOpen;
    private bool _editorCreateDifficultyConfirmOpen;
    private string? _editorPendingCreateDifficultyCode;
    private bool _editorExtraDifficultyEnabled = true;
    private bool _editorElementDropdownOpen;
    private bool _editorProblemsExpanded;
    private int _editorProblemsScrollOffset;
    private readonly TSC.UI.SmoothScrollHandler _editorProblemsScroll = new();
    private bool _editorDiagnosticsDirty = true;
    private AresChart? _editorDiagnosticsChart;
    private List<EditorChartProblem> _editorProblems = new();
    private HashSet<ChartEventKey> _editorProblemEventKeys = new();
    private List<ChartEvent> _editorProblemMarkerEvents = new();
    private int _editorProblemErrorCount;
    private int _editorProblemWarningCount;

    private readonly record struct ChartEventKey(int Tick, int Track, int EventIndex);
    private readonly record struct SkinPlayfieldRoleSizeReferenceKey(
        string NoteType, int Track, int Tick, int EventIndex, string Role);
    private readonly record struct SkinSuperFlickComponentKey(int Track, int Tick, int EventIndex, string Side, string Bank, string Component);
    private readonly record struct SuperFlickVisualKey(int Tick, string Side, string Bank, SuperFlickFamily Family, string TrackSide, int Direction);
    private readonly Dictionary<SkinPlayfieldRoleSizeReferenceKey, Vector2> _skinPlayfieldRoleSizeReferences = new();
    private readonly HashSet<SkinPlayfieldRoleSizeReferenceKey> _skinPlayfieldRoleSizeReferenceNeeds = new();

    private readonly record struct TexturedBodyCommand(
        Texture2D Texture,
        VertexPositionColorTexture[] Vertices,
        float Depth,
        int Layer = 0);

    private readonly record struct TexturedQuadCommand(
        Texture2D Texture,
        Vector2 TopLeft,
        Vector2 TopRight,
        Vector2 BottomRight,
        Vector2 BottomLeft,
        float Depth,
        bool FlipV = false,
        Color? Tint = null,
        int Layer = 0,
        bool FlipU = false,
        int Track = -1,
        int Tick = -1,
        int EventIndex = -1,
        int Attr = 0,
        int DurationTicks = 0,
        string NoteType = "",
        string Component = "",
        bool Simultaneous = false,
        bool SkinMissed = false);

    private readonly record struct Textured3DQuadCommand(
        Texture2D Texture,
        VertexPositionColorTexture[] Vertices,
        float Depth,
        bool FlipV = false,
        Color? Tint = null,
        int Layer = 0,
        bool FlipU = false,
        int Track = -1,
        int Tick = -1,
        int EventIndex = -1,
        int Attr = 0,
        int DurationTicks = 0,
        string NoteType = "",
        string Component = "",
        bool Simultaneous = false,
        int GeometryTrack = -1,
        bool SkinMissed = false,
        StandingNoteBasis? LaneBasis = null,
        int GeometrySourceTrack = -1,
        bool IsTerminalLinkTail = false);

    private readonly record struct LaneTextureMeshCommand(
        Texture2D Texture,
        VertexPositionColorTexture[] Vertices,
        float Depth,
        bool IsTransition = false,
        string Side = "",
        string Bank = "",
        float CenterNormalized = 0f,
        float HalfNormalizedWidth = 0f,
        bool IsLine = false,
        float NearDepth = 0f,
        float Opacity = 1f,
        Color? Tint = null,
        int Layer = 0,
        float SurfaceScaleX = 1f,
        float SurfaceScaleY = 1f,
        float SurfaceOffsetX = 0f,
        float SurfaceOffsetY = 0f,
        float SurfaceAnchorX = 0.5f,
        float SurfaceAnchorY = 0.5f,
        string Blend = "normal",
        bool Preprojected = false);

    private VertexPositionColorTexture[] _laneTextureBatchScratch = Array.Empty<VertexPositionColorTexture>();
#if TSC_WINDOWS_DX12
    private int[] _laneTextureDx12IdentityIndices = Array.Empty<int>();
#endif
#if TSC_SM6_BACKEND
    private VertexPositionTexture[] _laneLineSm6Scratch = Array.Empty<VertexPositionTexture>();
#endif
    private readonly List<LaneTextureMeshCommand> _laneCommandsScratch = new(18);
    private readonly List<LaneTextureMeshCommand> _lineCommandsScratch = new(18);
    private readonly List<SkinPlayfieldSurfaceGeometrySnapshot> _skinPlayfieldSurfaceScratch = new(36);
    private readonly List<SkinPlayfieldSurfaceGeometrySnapshot> _skinPlayfieldEffectGeometryScratch = new(16);
    private readonly List<VertexPositionColorTexture[]> _skinPlayfieldEffectGeometryVerticesScratch = new(16);
    private readonly List<Textured3DQuadCommand> _skinPlayfieldEffectCommandScratch = new(16);
    private readonly List<LaneTextureMeshCommand> _skinLaneCommandScratch = new(18);
    private readonly List<LaneTextureMeshCommand> _skinLineCommandScratch = new(18);
    private readonly List<LaneTextureMeshCommand> _laneLayerScratch = new(18);
    private readonly List<LaneTextureMeshCommand> _laneLayerAdditiveScratch = new(18);
    private readonly List<LaneTextureMeshCommand> _lineLayerScratch = new(18);
    private readonly List<VertexPositionColorTexture[]> _skinReplacedLaneVertices = new(36);
    private readonly List<(float Depth, ChartEvent Event, ProjectedPoint Point, float Radius, Color Color)> _fallbackHeadScratch = new();
    private readonly List<SkinDrawCommand> _skinLayerScratch = new();
    private readonly List<SkinDrawCommand> _skinSpriteScratch = new();
    private readonly List<SkinDrawCommand> _skinTextPrimitiveScratch = new();
    private readonly List<SkinDrawCommand> _skinQuad3DScratch = new();

    private static readonly string[] Sides = { "left", "right" };
    private static readonly string[] Banks = { "Forward", "Center", "Backward" };
    private static readonly int[] Columns = { 0, 1, 2 };
    private static readonly int[] ForwardColumns = { 1 };
    private static readonly int[] LeftCenterColumns = { 1, 2 };
    private static readonly int[] RightCenterColumns = { 0, 1 };
    private static readonly int[] BackwardColumns = { 0, 1, 2 };

    private readonly record struct LaneMeshTemplateKey(
        Texture2D Texture,
        string Side,
        string Bank,
        float CenterNormalized,
        float HalfNormalizedWidth,
        float NearDepth,
        float NearLineWidth = 0f,
        float FarLineWidth = 0f);

    private sealed class LaneMeshTemplate
    {
        public required ProjectedPoint[] Points { get; init; }
        public required Vector2[] Uvs { get; init; }
        public required VertexPositionColorTexture[] NeutralVertices { get; init; }

        // The orbit transition does not need the same 48-depth-slice resolution
        // as the neutral lane. Keeping a dedicated lower-resolution transition mesh
        // cuts the per-frame orbit transform/raster vertex workload in half while
        // preserving the neutral lane's high-quality perspective UV mapping.
        public required ProjectedPoint[] TransitionPoints { get; init; }
        public required Vector2[] TransitionUvs { get; init; }
        public required VertexPositionColorTexture[] TransitionVertices { get; init; }
        public required VertexPositionColorTexture[] TintedNeutralVertices { get; init; }
        public required VertexPositionColorTexture[] TintedTransitionVertices { get; init; }
        public required float CenterNormalized { get; init; }
        public required float HalfNormalizedWidth { get; init; }
        public required float Depth { get; init; }
        public required float NearDepth { get; init; }
    }

    private readonly record struct UiSpriteLayout(
        Vector2 Position,
        Vector2 Size,
        Vector2 Anchor);

    private sealed class LaneHighlightState
    {
        public bool Held { get; set; }
        // Autoplay uses a synthetic press instead of a physical keyboard state.
        // Keep that press alive until this authored/real-time deadline.
        public bool AutoplayHeld { get; set; }
        public double AutoplayHoldUntilSeconds { get; set; }
        // Input timestamps are animation inputs for skin.lua. C# records when
        // the lane changed state, but does not choose a release animation.
        public double PressedAtSeconds { get; set; } = -1.0;
        public double ReleasedAtSeconds { get; set; } = -1.0;
        public bool IsAutoplay { get; set; }
        // The skin uses this to tint the lane highlight from the latest result.
        // A new press resets it to "empty" until a note judgement arrives.
        public string Judgement { get; set; } = "empty";
        // Signed timing offset for the visual result: negative is early, positive is late.
        public double JudgementOffsetMs { get; set; }
        public double JudgementAtSeconds { get; set; } = -1.0;
        // Retained only for the native compatibility renderer used by older skins.
        public float RiseDepth { get; set; }
    }

    private sealed class BankSwitchTransitionState
    {
        public string Bank { get; set; } = "";
        public float ElapsedSeconds { get; set; }
        public bool Active { get; set; }
        public float Direction { get; set; } = 1f;
        public float FlashElapsedSeconds { get; set; }
        public bool FlashActive { get; set; }
    }

    private sealed class HitAnimationState
    {
        public required string Variant { get; init; }
        public required int Track { get; init; }
        public required Vector2 Position { get; set; }
        public required float BaseWidth { get; set; }
        public required float Rotation { get; set; }
        public required int FrameCount { get; init; }
        public required float TotalDurationSeconds { get; init; }
        public required bool IsHold { get; init; }
        public required double HoldEndSeconds { get; init; }
        public ChartEventKey? HoldRootKey { get; init; }
        public required int HoldLoopStartFrame { get; init; }
        public required int HoldLoopEndFrame { get; init; }
        public required bool HoldUsesLoop { get; init; }
        public required bool LoopOnly { get; init; }
        public required bool IsLinkAnimation { get; init; }
        public required bool IsTerminalLinkTail { get; init; }
        public required bool StopAtHoldEnd { get; init; }
        public bool Cancelled { get; set; }
        // For a non-terminal LinkHead, the loop ends when the connected LinkTail
        // is actually judged, not merely when the authored LinkTail tick passes.
        // This prevents a late-but-good key switch from producing a visual gap.
        public ChartEventKey? HoldTransitionKey { get; init; }
        public double ElapsedSeconds { get; set; }
        public double? PostLoopStartElapsedSeconds { get; set; }
    }

    private readonly GraphicsDevice _graphics;
    private SkinContext _skin;
    private SkinRuntime _skinRuntime;
    private SkinRuntime _pauseSkinRuntime;
    private SkinRuntime _resultSkinRuntime;
    private SkinRuntime _chartEditorInterfaceRuntime;
    private ChartEditorInterfaceLayout _chartEditorInterfaceLayout = ChartEditorInterfaceLayout.Default;
    private string? _chartEditorInterfaceLayoutScriptPath;
    // The native editor UI follows the same built-in font path as the C# menus.
    private HitSoundPlayer _hitSounds;
    private readonly Effect? _skinSparklesEffect;
    private readonly Effect? _skinQuad3DEffect;
    private readonly SpriteBatch _spriteBatch;
    private readonly RasterizerState _skinUiScissorRasterizerState = new()
    {
        CullMode = CullMode.None,
        ScissorTestEnable = true,
    };
    private readonly BasicEffect _primitiveEffect;
    private readonly BasicEffect _textureEffect;
    private readonly Effect _laneLineEffect;
    private readonly Texture2D _pixel;
    private readonly Texture2D _circle;
    private readonly SpriteFont _font;
    private NoteTextures _textures;
    private RenderTarget2D? _gameplayRenderTarget;
    private bool _gameplayRenderTargetPreservesContents;
    private RenderTarget2D? _editorInactiveBankRenderTarget;
    private RenderTarget2D? _editorConnectorPreviewRenderTarget;
    private RenderTarget2D? _editorNoteGroupPlacementPreviewRenderTarget;
    private bool _editorNoteGroupPlacementPreviewRendering;
    private bool _editorNoteGroupPlacementPreviewCacheValid;
    private int _editorNoteGroupPlacementPreviewCacheKey;
    private readonly List<Textured3DQuadCommand> _editorConnectorPreviewBody3DCommands = new();
    private readonly List<TexturedQuadCommand> _editorConnectorPreviewHeadCommands = new();
    // During editor rendering, the inactive banks and their notes are rendered
    // together into one transparent layer, then faded once as a group.
    private bool _editorActiveBanksOnlyPass;
    private bool _editorInactiveBankLayerPass;
    private readonly ChartProjection _projection = new();
    // Reused by the sequential beat-line and tempo-change render passes to avoid
    // allocating a temporary list every frame.
    private readonly List<Vector2> _projectedBankLineEdges = new(12);
    // Bank-indicator positions are always derived from the expanded top-down
    // editor layout, regardless of the active gameplay view or compact mode.
    private readonly ChartProjection _editorIndicatorProjection = new();
    private RenderConfig? _editorIndicatorProjectionPlayfieldConfig;
    private TempoMap? _editorIndicatorProjectionTempo;
    private int _editorIndicatorProjectionWidth = -1;
    private int _editorIndicatorProjectionHeight = -1;
    private readonly OpusAudioPlayer _audio = new();
    private IReadOnlyList<SkinDrawCommand> _skinDrawCommands = Array.Empty<SkinDrawCommand>();
    private IReadOnlyList<SkinDrawCommand> _pauseSkinDrawCommands = Array.Empty<SkinDrawCommand>();
    private IReadOnlyList<SkinDrawCommand> _resultSkinDrawCommands = Array.Empty<SkinDrawCommand>();

    private AresChart? _chart;
    private string? _scoreRecordPath;
    private bool _scoreSavedForCurrentRun;
    private TempoMap? _tempo;
    private GearTimeline? _gear;
    private GearTimeline? _editorTimelineTraceGear;
    private TempoMap? _editorTimelineTraceTempo;
    private AresChart? _editorTimelineTraceChart;
    private List<ChartEvent> _editorTimelineTraceSuperFlicks = new();
    private readonly List<(double Seconds, GearState State)> _editorTimelineRouteHistory = new();
    private readonly List<(double Seconds, GearState State)> _editorTimelineForecastRoute = new();
    private double _playSeconds;
    // Monotonic UI/animation clock. Unlike _playSeconds, this advances while the
    // chart is paused so input-release and skin-authored effects can finish.
    private double _uiTimeSeconds;
    private bool _playing;
    private bool _compact;
    // In the chart editor, both 3D and PANELS use a collapsed layout. Preserve the
    // user's preferred LANE/2D expand state separately so either temporary view
    // can be entered without losing the user's preferred bank layout.
    private bool _editorPreferredCompact;
    // The panels editor exposes the four background-animation event tracks
    // (17-20) beside the normal collapsed playfield.
    private bool _editorPanelsViewEnabled;
    private int _editorPanelsSelectedAttr = 101;
    private bool _editorShowAttributes;
    private bool _beatLines = false;
    private bool _tempoLines = true;
    private bool _constantScroll;
    private bool _editorMetaPanelOpen;
    private ChartBundleTemplate _editorBundleTemplate = ChartBundleTemplate.Tsc;
    private readonly Dictionary<string, (double PerfectPlusMs, double PerfectMs, double GoodMs)> _bundleJudgementWindows = new(StringComparer.OrdinalIgnoreCase);
    private string? _bundleSeries;
    private bool _scoreDebugEnabled = false;
#if DEBUG
    private bool _showPerformanceDebug;
    private bool _performanceDebugWasVisible;
    private bool _performanceDebugInstrumentFrame;
    private long _performanceDebugNextSampleTimestamp;
    private long _performanceDebugOverlayNextRefreshTimestamp;
    private string _performanceDebugOverlayText = string.Empty;
#else
    private const bool _performanceDebugInstrumentFrame = false;
#endif
    private bool _showAuxTrackDebug;
#if DEBUG
    private readonly Process _debugProcess = Process.GetCurrentProcess();
#endif
    private bool _disableOrbitLaneTransition;
    private bool _disableTransitionFlash;
    private double _debugFrameMs;
    // Draw-body time is not the same as actual frame cadence: MonoGame presents
    // after Draw returns. Track the interval between Draw calls as a separate
    // signal so F8 can reveal pacing stalls hidden by a very fast CPU draw.
    private long _debugLastDrawStartTimestamp;
    private long _debugDrawIntervalWindowStartTimestamp;
    private long _debugDrawIntervalWindowFrameCount;
    private double _debugDrawFpsAverage;
    private double _debugDrawIntervalMs;
    private double _debugDrawIntervalMaxWindowMs;
    private double _debugDrawIntervalCompletedWindowMaxMs;
    private int _debugDrawLateIntervalsInWindow;
    private int _debugDrawLateIntervalsLastWindow;
    private double _debugSkinBuildMs;
    private double _debugSkinDrawMs;
    private int _debugGc0Delta;
    private int _debugGc1Delta;
    private int _debugGc2Delta;
    private int _debugClearTriggerCount;
    private int _debugClearProbeFrames;
    private double _debugClearMaxFrameMs;
    private double _debugClearMaxSkinBuildMs;
    private double _debugClearMaxSkinDrawMs;
    private long _debugClearMaxAllocBytes;
    private int _debugClearGc0;
    private int _debugClearGc1;
    private int _debugClearGc2;
    private double _debugDrawNotesMs;
    private double _debugAutoLinkBuildMs;
    private double _debugGameplayLinkBuildMs;
    private double _debugLinkBodyBuildMs;
    private double _debugLinkConnectorBuildMs;
    private double _debugLinkTailBuildMs;
    private long _debugLinkBodyAllocatedBytes;
    private long _debugLinkConnectorAllocatedBytes;
    private long _debugLinkTailAllocatedBytes;
    private int _debugLinkTailPlaneCount;
    private double _debugTexturedDrawMs;
    private double _debugTexturedSortMs;
    private long _debugAllocSkinBuildBytes;
    private long _debugAllocSkinDrawBytes;
    private long _debugAllocLaneBytes;
    private long _debugAllocBeatTempoBytes;
    private long _debugAllocNotesBytes;
    private long _debugAllocFeedbackHudBytes;
    private double _debugTexturedSubmitMs;
    private long _debugAllocatedBytes;
#if DEBUG
    private double _debugLastGameplayDtMs;
    private double _debugLastTimingOffsetMs;
    private readonly double[] _debugTimingOffsets = new double[12];
    private int _debugTimingOffsetWriteIndex;
    private int _debugTimingOffsetCount;
    private double _debugSkinNoteBridgeMs;
    private long _debugSkinNoteBridgeAllocatedBytes;
    private double _debugSkinNoteSnapshotMs;
    private long _debugSkinNoteSnapshotAllocatedBytes;
    private double _debugSkinNoteApplyMs;
    private long _debugSkinNoteApplyAllocatedBytes;
#endif
    private int _debugVisibleGameplayChains;
    private int _debugGameplayLinkSegments;
    private int _debugLinkBodyQuads;
    private int _debugLinkConnectorQuads;
    private int _debugLinkTailEndQuads;
    private int _debugTexturedCommands;
    private int _debugTexturedDrawCalls;
    private int _debugTexturedVertices;
    private int _debugTexturedLaneDrawCalls;
    private int _debugTexturedLaneVertices;
    private int _debugTexturedGuideDrawCalls;
    private int _debugTexturedGuideVertices;
    private int _debugTexturedNoteDrawCalls;
    private int _debugTexturedNoteVertices;
    private int _debugTexturedFeedbackDrawCalls;
    private int _debugTexturedFeedbackVertices;
    private int _debugLinkChainCalls;
    private int _debugLinkGeneratedCommands;
    private int _debugLinkGeneratedVertices;
    private int _debugLinkMaxVerticesPerChain;
    private int _debugHeadCommands;
    private int _debug3DHeadCommands;
    private int _debugBodyCommands;
    private int _debug3DBodyCommands;
    private int _debugConnectorCommands;
    private int _debugSuperFlickCommands;
    private int _debugVisibleRenderableNotes;
    private int _debugVisibleHolds;
    private int _debugVisible3DPlanes;
    private int _debugPrimitiveDrawCalls;
    private int _debugPrimitiveVertices;
    private bool _audioResyncPending;
    private bool _audioStartedForCurrentRun;
    private bool _audioLoadFailed;
    private int _lastAudioRecoveryGeneration;
    private double _pendingAudioRecoveryClockCorrectionSeconds;
    private long _nextUnexpectedAudioResyncAt;
    private bool _playbackStartPending;
    // Keep the Default skin intro in its hidden prewarm state until the global
    // incoming transition has fully disappeared. This prevents panels from
    // appearing underneath a partially transparent screen fade.
    private bool _holdGameplayIntroUntilTransitionComplete;
    private int _gameplayStartupHiddenDrawFrames;
    private const int GameplayStartupHiddenDrawFramesRequired = 3;
    private double _startupWarmupRemainingSeconds;
    private long _startupWarmupLastTimestamp;
    private double _skinIntroRemainingSeconds;
    private double _skinOutroRemainingSeconds;
    private bool _skinIntroStarted;
    private bool _skinOutroStarted;
    private bool _gameplayMode;
    private int _lastPlayableTick = -1;
    private bool _lastPlayableTickReached;
    private bool _hideDebugHud;
    private bool _lockMenuPlayMode;
    private bool _gameplayPaused;
    private int _pauseSelection;
    private bool _pauseBackRequested;
    private bool _gameplayResultActive;
    private bool _gameplayResultTransitionPending;
    private bool _gameplayRetryTransitionRequested;
    private bool _hardGaugeGameOverActive;
    private readonly double _pauseScrollSpeedMin = 0.25;
    private readonly double _pauseScrollSpeedMax = 9.0;
    private const double PauseScrollSpeedStep = 0.05;
    // Give the freshly loaded gameplay screen a little time to render before
    // revealing it. For menu gameplay, the chart/audio clock can already be
    // running underneath the covered transition during this warm-up.
    private const double StartupWarmupSeconds = 1.0;

    private void BeginGameplayStartupWarmup()
    {
        _startupWarmupRemainingSeconds = StartupWarmupSeconds;
        _startupWarmupLastTimestamp = Stopwatch.GetTimestamp();
        _gameplayStartupHiddenDrawFrames = 0;
    }

    private void AdvanceGameplayStartupWarmup(GameTime gameTime)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = _startupWarmupLastTimestamp;
        _startupWarmupLastTimestamp = now;

        var elapsedSeconds = previous > 0
            ? Stopwatch.GetElapsedTime(previous, now).TotalSeconds
            : Math.Max(0.0, gameTime.ElapsedGameTime.TotalSeconds);
        if (!double.IsFinite(elapsedSeconds) || elapsedSeconds < 0.0)
            elapsedSeconds = 0.0;

        // Startup updates run once per drawn transition frame, while GameTime may
        // still advance by the configured fixed-step interval (for example 2 ms
        // at a 500 FPS cap). Use real time between those frames so the one-second
        // warm-up remains one second regardless of the FPS cap or display refresh.
        // Cap unusually long gaps so a debugger pause/native stall does not consume
        // the entire warm-up in one update.
        elapsedSeconds = Math.Min(elapsedSeconds, 0.25);
        _startupWarmupRemainingSeconds = Math.Max(0.0, _startupWarmupRemainingSeconds - elapsedSeconds);
    }

    /// <summary>
    /// Advances the non-chart game/UI clock while the incoming gameplay screen
    /// is loading and fading in. This drives skin animation and background
    /// scrolling without starting chart playback, music, judgements, or intro
    /// callbacks.
    /// </summary>
    public void AdvanceGameClockDuringTransition(GameTime gameTime)
    {
        if (!_holdGameplayIntroUntilTransitionComplete || !_playbackStartPending || _chart is null)
            return;

        var elapsedSeconds = Math.Max(0.0, gameTime.ElapsedGameTime.TotalSeconds);
        _uiTimeSeconds += elapsedSeconds;
        AdvanceSkinGameClock(elapsedSeconds);
    }

    private void AdvanceSkinGameClock(double elapsedSeconds)
    {
        var safeElapsedSeconds = Math.Max(0.0, elapsedSeconds);
        _skinRuntime.Update((float)safeElapsedSeconds);
        _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, false, _pauseSelection);
    }

    private string? _lastLoadedSourceName;
    private GearState _gameplayState = new();
    private readonly HashSet<ChartEventKey> _hitEvents = new();
    private double _autoSoundSeconds;
    private string? _sourceName;
    private string? _loadedSourcePath;
    private string? _loadedTstsBundlePath;
    private string? _tstsWorkingDirectory;
    private bool _loadingTstsBundleChart;
    private string? _loadedFpkChartName;
    private FpkPackage? _cachedFpkPackage;
    private string? _cachedFpkPackagePath;
    private long _cachedFpkPackageLength = -1;
    private long _cachedFpkPackageLastWriteUtcTicks = -1;
    private byte[]? _cachedFpkSongJsonBytes;
    private bool _cachedFpkSongJsonLoaded;
    private FpkPackage? _loadedFpkPackage;
    private byte[]? _loadedFpkSongJsonBytes;
    private bool _loadedFpkSongJsonLoaded;
    private byte[]? _loadedMusicBytes;
    // Keep the untouched session source separately from any file produced by a
    // save/export. Media-volume edits affect the live playback gain only; exported
    // Opus is always rendered from these original bytes.
    private byte[]? _editorOriginalMusicSourceBytes;
    private byte[]? _editorOriginalMusicOpusBytes;
    private string _editorOriginalMusicSourceExtension = ".opus";
    private int _editorMusicVolumePercent = 100;
    private int _editorMusicVolumePendingPercent = 100;
    private bool _editorMusicVolumeSliderDragging;
    private bool _editorImportedSongAudio;
    private byte[]? _loadedAresHeaderTemplate;
    private string? _statusMessage;
    // get_playfield_config(view) in skin.lua can use screen.width/height/aspect.
    // Re-evaluate it automatically when the virtual gameplay resolution changes so
    // resizing the window does not require a manual F10 refresh.
    private int _lastPlayfieldConfigVirtualWidth = -1;
    private int _lastPlayfieldConfigVirtualHeight = -1;
    // Lua scripts capture screen dimensions during execution. Track those separately
    // from the playfield config dimensions so startup can skip a redundant reload.
    private int _lastSkinScriptVirtualWidth = -1;
    private int _lastSkinScriptVirtualHeight = -1;
    private bool _topDownViewEnabled;
    private RenderConfig _editorPlayfieldConfig = new();
    private KeyboardState _previousKeyboard;
    private ChartEventKey? _selectedEventKey;
    private int? _selectedBeatTick;
    private int? _selectedBeatTrack;
    private int? _hoverBeatTick;
    private int? _hoverTrack;
    private Vector2 _lastEditorHoverPointer;
    private double _lastEditorHoverCurrentTick = double.NaN;
    private int _lastEditorHoverSignature;
    private bool _editorHoverCacheValid;
    private bool _chartEditorMode;
    private bool _editorPreviewMode;
    private bool _editorGameplayPreviewSkinWarmupAttempted;
    private int _editorStartupViewWarmupFrames;
    private bool _editorStartupWarmupUpdateActive;
    private const int EditorStartupViewWarmupFramesRequired = 8;
    private static readonly TimeSpan EditorStartupWarmupFrameDuration = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 60);
    private bool _editorPreviewPreviousBeatLines;
    private bool _editorPreviewPreviousTempoLines;
    private bool _editorPreviewPreviousTopDownViewEnabled;
    private bool _editorHasUnsavedChanges;
    private long _editorRecoveryRevision;
    // Changes to bundle/session assets that are not part of the active ARES chart
    // (audio, artwork, preview, difficulty enablement, etc.) are tracked separately
    // from the chart snapshot comparison.
    private bool _editorHasAuxiliaryUnsavedChanges;
    // The preview bank buttons show the current active bank. These separate
    // seed values preserve the user's chosen starting route when a preview is
    // restarted or the playhead is repositioned.
    private string? _editorPreviewLeftBank;
    private string? _editorPreviewRightBank;
    private string? _editorPreviewStartLeftBank;
    private string? _editorPreviewStartRightBank;
    private bool _editorPreviewLeftBankLocked;
    private bool _editorPreviewRightBankLocked;
    private GearState? _editorPreviewGearState;
    private enum EditorMenuSection
    {
        None = -1,
        Notes = 0,
        Snap = 1,
        Bpm = 2,
        SuperFlick = 3,
        Tools = 4,
        Stutter = 5,
        Select = 6,
        Duration = 7,
        Metronome = 8,
        NoteGroups = 9
    }

    private enum EditorSelectYMode
    {
        All = 0,
        Above = 1,
        Below = 2
    }

    private enum EditorStutterInputField
    {
        None = 0,
        PulseIntervalBeats,
        SlowBpm,
        FastBpm,
        SlowTimeBeats,
        FastTimeBeats,
        RampStartBpm,
        RampTargetBpm,
        PatternGapBeats,
        PatternHighBpm,
        PatternHighTimeBeats
    }

    private enum EditorSuperFlickTool
    {
        None = 0,
        Place = 1
    }

    private EditorMenuSection _editorMenuSection = EditorMenuSection.None;
    private EditorSelectYMode _editorSelectYMode = EditorSelectYMode.All;
    private bool _editorSelectXSelected;
    private int? _editorSelectReferenceTickOverride;
    private EditorSuperFlickTool _editorSuperFlickTool = EditorSuperFlickTool.None;
    private bool _editorSuperFlickPlacementPending;
    private int _editorSuperFlickPendingTick = -1;
    private int _editorSuperFlickPendingTrack = -1;
    private string? _editorSuperFlickPendingSide;
    private string? _editorSuperFlickSourceBank;
    private int _editorSnapDivisor = 4;
    private string _editorBpmInputText = "120";
    private bool _editorBpmInputFocused;
    private bool _editorBpmInputReplaceOnNextKey;
    private bool _editorBpmInputPreserveOnRefocus;
    private int _editorBpmInputCaretIndex;
    private string? _editorMetaEditingField;
    private string _editorMetaInputText = string.Empty;
    private int _editorMetaInputCaretIndex;
    private bool _editorMetaInputReplaceOnNextKey;
    private bool _editorMetaBbCodeStripOpen;
    private string? _editorMetaBbCodeStripField;
    private bool _editorBpmPlacementPending;
    private bool _editorAutoAdjustBpm;
    private EditorStutterInputField _editorStutterInputField;
    private string _editorStutterInputText = string.Empty;
    private bool _editorStutterInputReplaceOnNextKey;
    private int _editorStutterInputCaretIndex;
    private double _editorStutterPulseIntervalBeats = 0.25;
    private double _editorStutterSlowBpm = 60.0;
    private double _editorStutterFastBpm = 120.0;
    private double _editorStutterSlowTimeBeats = 0.5;
    private double _editorStutterFastTimeBeats = 0.125;
    private bool _editorStutterBalanced = true;
    private bool _editorStutterAlternate;
    private bool _editorStutterRamp;
    private bool _editorStutterPattern;
    private bool _editorStutterPatternDropdownOpen;
    private bool _editorPatternEqualSpacing;
    private bool _editorPatternIncludeHoldEnds;
    private bool _editorPatternStartHigh;
    private double _editorPatternGapBeats = 0.25;
    private double _editorPatternHighBpm = 120.0;
    private double _editorPatternHighTimeBeats = 0.25;
    private double _editorRampStartBpm = 120.0;
    private double _editorRampTargetBpm = 180.0;
    // Sampling density for the piecewise-constant BPM events used to approximate a ramp.
    // Index 0..1 maps to 1/4 and 1/8 beat intervals.
    private int _editorRampResolutionIndex = 0;
    private int _editorStutterStartTick = -1;
    private int _editorStutterEndTick = -1;
    private bool _editorStutterStartPlacementPending;
    private bool _editorStutterEndPlacementPending;
    private ChartEvent? _editorStutterEditingGroup;
    private ChartEvent? _editorSelectedTempoEvent;
    private int _editorTrack;
    private int _editorAttr;
    private int _editorDuration = 6;
    private int _editorDurationToolValue = 6;
    private bool _editorDurationInputFocused;
    private bool _editorDurationInputReplaceOnNextKey;
    private bool _editorDurationInputValuePending;
    private string _editorDurationInputText = string.Empty;
    private int _editorDurationInputCaretIndex;
    private NoteType _editorNoteType = NoteType.Single;
    private bool _editorPlacementEnabled;
    private bool _editorConnectorMode;
    // Resolved once per DrawNotes call so the editor can hide connector-preview
    // target/source heads without scanning the chart for every rendered event.
    private ChartEvent? _editorConnectorPreviewTargetHead;
    private ChartEvent? _editorConnectorPreviewSourceTap;
    private ChartEvent? _editorConnectorPreviewAbsorbedTargetBody;
    private ChartEvent? _editorConnectorSplitPreviewRoot;
    private List<ChartEvent>? _editorConnectorSplitPreviewNodes;
    private ChartEvent? _editorConnectorSplitPreviewMarkerNode;
    // The normal connector-extension preview has its own proposed route/point so
    // its marker and route overlay can be drawn just like the split preview.
    private ChartEvent? _editorConnectorExtensionPreviewRoot;
    private readonly List<ChartEvent> _editorConnectorExtensionPreviewNodes = new(2);
    private readonly ChartEvent _editorConnectorExtensionPreviewPoint = new();
    private ChartEvent? _editorConnectorExtensionPreviewMarkerNode;
    private AresChart? _editorConnectorSplitPreviewCacheChart;
    private ChartEvent? _editorConnectorSplitPreviewCacheRoot;
    private int _editorConnectorSplitPreviewCacheRootTick = int.MinValue;
    private int _editorConnectorSplitPreviewCacheRootTrack = -1;
    private int _editorConnectorSplitPreviewCacheRootEventIndex = -1;
    private int _editorConnectorSplitPreviewCacheTick = int.MinValue;
    private int _editorConnectorSplitPreviewCacheTrack = -1;
    private int _editorConnectorSplitPreviewCacheInsertedEventIndex = int.MinValue;
    private bool _editorConnectorSplitPreviewCacheHorizontalFirst;
    private bool _editorConnectorSplitPreviewCacheGroupEditMode;
    private int? _editorConnectorSplitPreviewCacheGroupId;
    private int? _editorConnectorSplitPreviewCacheInstanceId;
    private bool _editorConnectorSplitPreviewCacheResolved;
    private bool _editorConnectorSplitPreviewCacheValid;
    private readonly List<ChartEvent> _editorConnectorSplitPreviewCacheNodes = new();
    private ChartEvent? _editorSelectedLinkRoot;
    private readonly record struct EditorMultiDragItem(
        ChartEvent Event, int Tick, int Track, int Duration, int EventIndex);
    private readonly List<EditorMultiDragItem> _editorMultiDragItems = new();
    private ChartEvent? _editorDraggedEvent;
    private bool _editorDragIsHoldEnd;
    private bool _editorDragStartedByTouch;
    private bool _editorDragChanged;
    private bool _editorDragIsMultiSelection;
    private int _editorMultiDragAnchorTick;
    private int _editorMultiDragAnchorTrack;
    private int _editorMultiDragLastTickDelta;
    private int _editorMultiDragLastTrackDelta;
    private int _editorDragOriginalTick;
    private int _editorDragOriginalTrack;
    private int _editorDragOriginalDuration;
    private int _editorDragOriginalEventIndex;
    private NoteType _editorDragOriginalNoteType;
    private int _editorDragOriginalAttr;
    private int _editorDragOriginalLinePair;
    private ChartEvent? _editorDragMovedEndpoint;
    private int _editorDragEndpointOriginalTick;
    private int _editorDragLastTick;
    private int _editorDragLastTrack;
    private int _editorDragLastDuration;
    private Dictionary<(int Tick, int Track, int EventIndex), ChartEvent> _linkRootByKey = new();
    // Link adjacency caches. These are built once when a chart is loaded so the
    // frame loop never scans the full link list for every LinkHead/LinkTail.
    private Dictionary<ChartEventKey, LinkSegment> _nextLinkByHeadKey = new();
    private Dictionary<ChartEventKey, ChartEvent> _linkHeadByTailKey = new();
    private HashSet<ChartEventKey> _ambiguousNextLinkHeadKeys = new();
    private HashSet<ChartEventKey> _linkHeadKeys = new();

    // Render/gameplay caches. The chart never changes after LoadChart, so keep
    // expensive ordering/tempo conversion out of the frame loop.
    private List<ChartEvent> _orderedRenderableEvents = new();
    private readonly List<(ProjectedPoint Point, int Attribute)> _editorNoteAttributeLabels = new();
    private List<double> _eventSeconds = new();
    private List<double> _eventScrollUnits = new();
    // Effective end time/scroll for render lifetime. This differs from EndTick for
    // short holds and link-chain heads, where the visible lifetime belongs to the
    // actual chain endpoint.
    private List<double> _eventEffectiveEndSeconds = new();
    private List<double> _eventEffectiveEndScrollUnits = new();
    private List<ChartEventKey> _orderedRenderableEventKeys = new();
    private Dictionary<ChartEvent, ChartEventKey> _eventKeyByReference = new();
    // Reference-based lane index for every event in the chart model, including
    // events that are temporarily absent from the flattened render list. This lets
    // incremental note refreshes recover stale/missing render entries without
    // relying on ChartEventKey dictionaries that can collide on malformed charts.
    private readonly Dictionary<int, HashSet<ChartEvent>> _editorEventsByTrack = new();
    private readonly Dictionary<ChartEvent, int> _editorEventTrackByReference = new();
    // Long-lived renderables are indexed by effective end distance so old heads do not
    // force DrawNotes to scan every earlier chart event.
    private List<double> _longEventEndScrollUnits = new();
    private List<int> _longRenderableEventIndicesByEnd = new();
    private List<int> _renderEventIndexScratch = new(256);
    private int[] _renderEventMarks = Array.Empty<int>();
    private int _renderEventMarkStamp;
    private Dictionary<ChartEventKey, List<ChartEvent>> _linkChainCache = new();
    private bool _editorLinkHoverChainCacheComplete;
    private Dictionary<ChartEventKey, int> _linkChainEffectiveEndTickCache = new();
    private Dictionary<ChartEventKey, double> _eventSecondsByKey = new();
    private Dictionary<ChartEventKey, ChartEvent> _eventsByKey = new();
    // Panel animation notes are intentionally excluded from the gameplay render
    // cache, but editor selection/history still needs a fast current-chart lookup.
    private Dictionary<ChartEventKey, ChartEvent> _editorPanelEventsByKey = new();
    private readonly List<HitAnimationState> _hitAnimations = new();
    private bool _feedbackRenderWarmupDone;
    private Dictionary<(string Left, string Right), Dictionary<int, int>> _simultaneousCountsCache = new();
    private List<(int Tick, string Side, ChartEvent Event)> _bankChangingSuperFlicks = new();
    private HashSet<(int Tick, string Side)> _bankChangingSuperFlickTicks = new();
    private readonly HashSet<string> _gameplayConsumedPressedKeys = new(StringComparer.OrdinalIgnoreCase);
    private sealed class GameplayLaneInputEdge
    {
        public required string Action { get; init; }
        public required double Seconds { get; init; }
        public bool Consumed { get; set; }
    }
    private readonly List<GameplayLaneInputEdge> _gameplayLaneInputEdges = new(32);
    private readonly List<HoldRuntime> _gameplayNewlyStartedLinkRuntimes = new(4);
    private readonly List<TexturedBodyCommand> _bodyCommands = new();
    private readonly List<TexturedQuadCommand> _connectorCommands = new();
    private readonly List<TexturedQuadCommand> _headCommands = new();
    private readonly List<TexturedQuadCommand> _headBatchScratch = new();
    private readonly List<Textured3DQuadCommand> _head3DCommands = new();
    private readonly List<Textured3DQuadCommand> _head3DBatchScratch = new();
    private readonly Dictionary<VertexPositionColorTexture[], SkinPlayfieldGeometryDrawRequest> _skinPlayfieldInPlaceGeometryRequests = new(64);
    private readonly List<SkinPlayfieldGeometrySnapshot> _skinPlayfieldGeometryScratch = new(512);
    private readonly List<SkinPlayfieldSpriteGeometrySnapshot> _skinPlayfieldSpriteGeometryScratch = new(64);
    private readonly List<SkinPlayfieldSpriteGeometrySnapshot> _skinJudgementLineGeometryScratch = new(16);
    private readonly List<SkinJudgeAnchorSnapshot> _skinJudgementLineAnchorScratch = new(8);
    private readonly List<SkinJudgeLaneSnapshot> _skinJudgementLineLaneScratch = new(32);
    private readonly List<SkinHitEffectAnchorSnapshot> _skinHitEffectAnchorScratch = new(16);
    private readonly List<SkinLaneLineAnchorSnapshot> _skinLaneLineBankAnchorScratch = new(8);
    private readonly List<SkinLaneLineAnchorSnapshot> _skinLaneLineAnchorScratch = new(32);
    private bool _skinPlayfieldUnifiedRendererThisPass;
    private bool _skinPlayfieldReplacesJudgementLineThisPass;
    private readonly List<TexturedQuadCommand> _skinJudgementLineCommandScratch = new(16);
    private readonly List<Textured3DQuadCommand> _skinLaneQuad3DCommandScratch = new(8);
    private readonly HashSet<SkinSuperFlickComponentKey> _skinReplacedSuperFlickComponents = new();
    private readonly List<Textured3DQuadCommand> _skinPlayfieldHeadScratch = new(256);
    private readonly List<Textured3DQuadCommand> _skinPlayfieldBodyScratch = new(128);
    private readonly List<TexturedQuadCommand> _skinPlayfieldAttachmentScratch = new(32);
    private readonly HashSet<ChartEventKey> _skinReplacedFlickAttachments = new();
    private readonly HashSet<VertexPositionColorTexture[]> _skinPlayfieldReplacedGeometryVertices =
        new(ReferenceEqualityComparer.Instance);
    private ChartEvent? _skinNoteGeometryContext;
    private bool _skinNoteSimultaneousContext;
    private bool _skinNoteMissedContext;
    // A chart event must emit at most one longitudinal body per frame even if
    // it is visited through both the ordinary-note and link-chain render paths.
    private readonly HashSet<ChartEventKey> _bodySourceKeysThisFrame = new();
    private int _debugDuplicateBodySourceSkips;
    private readonly List<Textured3DQuadCommand> _body3DCommands = new();
    private readonly List<Textured3DQuadCommand> _command3DBatchScratch = new();
    private readonly List<(float Depth, ChartEvent Event, ProjectedPoint Point, string Side, string Bank, SuperFlickFamily Family)> _superFlickBatchScratch = new();
    private readonly ChartEvent _editorSuperFlickPreviewEvent = new()
    {
        RawType = 1,
        TypeIndex = -1,
        Duration = 6,
        NoteType = NoteType.Single,
        EventIndex = -1,
        LinePair = -1,
        Kind = "Note",
        Instrument = 0,
        Velocity = 127,
        Pan = 64
    };
    private readonly List<(float Depth, ChartEvent Event, ProjectedPoint Point, string Side, string Bank, SuperFlickFamily Family)> _editorSuperFlickPreviewScratch = new(1);
    private readonly List<(float Depth, ChartEvent Event, ProjectedPoint Point, string Side, string Bank, SuperFlickFamily Family)> _superFlickCommands = new();
    private readonly List<SkinSuperFlickWarningSnapshot> _superFlickWarningScratch = new(2);
    private readonly Dictionary<string, float> _superFlickWarningEdgeCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly VertexPositionColorTexture[] _quadVertexBuffer = new VertexPositionColorTexture[6];

    // Static lane geometry is cached per side/bank. During a bank-switch only
    // the destination bank actually changes, so the transition frame rebuilds
    // only that bank while reusing the other cached meshes.
    private readonly Dictionary<(string Side, string Bank), (List<LaneTextureMeshCommand> Lane, List<LaneTextureMeshCommand> Line)> _laneBankMeshCache = new();
    // Per-frame caches for 3D note/hold geometry. Bank surfaces and explicit
    // bank-center lookups are bank-scoped; plane-note height calibration is
    // track-scoped so it matches connector endpoint projection during rotation.
    private readonly Dictionary<(string Side, string Bank), BankSurface> _noteSurfaceCache = new();
    private readonly Dictionary<(string Side, string Bank), StandingNoteBasis> _bankJudgeBasisCache = new();
    private readonly Dictionary<(int Track, string Side, string Bank, float TargetHalfHeightPixels, float StandAngleDegrees), float> _judgeHalfHeightCache = new();
    private readonly Dictionary<(string Side, string Bank), (float AcrossPixelsPerWorld, float AlongPixelsPerWorld)> _bankJudgePixelScaleCache = new();
    private VertexPositionColorTexture[] _texturedBatchScratch = Array.Empty<VertexPositionColorTexture>();
    private readonly Stack<VertexPositionColorTexture[]> _quad3DVertexPool = new();
    private readonly Dictionary<int, Stack<VertexPositionColorTexture[]>> _body3DVertexPools = new();
    private readonly Dictionary<LaneMeshTemplateKey, LaneMeshTemplate> _laneMeshTemplates = new();

    private sealed class LaneLineMeshTemplate
    {
        public required ProjectedPoint[] Centers { get; init; }
        public required ProjectedPoint[] Lefts { get; init; }
        public required ProjectedPoint[] Rights { get; init; }
        public required VertexPositionColorTexture[] NeutralVertices { get; init; }
        public required VertexPositionColorTexture[] TransitionVertices { get; init; }
        public required float Depth { get; init; }
        public required float NearDepth { get; init; }
        public required float StartSize { get; init; }
        public required float EndSize { get; init; }
    }

    private readonly Dictionary<LaneMeshTemplateKey, LaneLineMeshTemplate> _laneLineMeshTemplates = new();
    // Lane highlights are temporary animated overlays. Each active input lane is
    // represented by one textured 3D quad spanning the visible highlight travel.
    // The lane itself is a rigid surface, so there is no need for per-lane depth
    // tessellation here.
    private readonly List<Textured3DQuadCommand> _laneHighlight3DCommands = new();
    private int _laneMeshCacheSignature;
    private double _cachedRenderRangeTick = double.NaN;
    private int _cachedRenderRangeFirst;
    private int _cachedRenderRangeLast;

    private enum JudgementTier
    {
        PerfectPlus,
        Perfect,
        Good,
        Miss
    }

    private enum ScoreEntryKind
    {
        Event,
        SuperFlick,
        HoldTick
    }

    private sealed class ScoreEntry
    {
        public int Id { get; init; }
        public double Tick { get; init; }
        public int Track { get; init; }
        public double Seconds { get; init; }
        public string Side { get; init; } = string.Empty;
        public string Bank { get; init; } = string.Empty;
        public double RawWeight { get; init; }
        public double BasePoints { get; set; }
        public double AccuracyWeight { get; set; }
        public ScoreEntryKind Kind { get; init; }
        public ChartEventKey? EventKey { get; init; }
        public SuperFlickVisualKey? SuperFlickKey { get; init; }
        // For SuperFlicks, this distinguishes events on the chart's default route
        // from valid alternate-route events that are playable in the editor preview.
        public bool IsAuthoredRoute { get; init; } = true;
        public bool CountsCombo { get; init; } = true;
        public ChartEventKey? HoldRootKey { get; init; }
        public int HoldTickIndex { get; init; } = -1;
    }

    private sealed class HoldRuntime
    {
        public required ChartEvent Root { get; init; }
        public List<ChartEvent> ChainNodes { get; } = new();
        public bool Started { get; set; }
        public bool StartMissed { get; set; }
        public bool Dropped { get; set; }
        public bool Completed { get; set; }
        public double StartSeconds { get; set; }
        public double StartOffsetMs { get; set; }
        public double DropSeconds { get; set; }
        public double DropTick { get; set; }
        public double NextComboTick { get; set; }
        public int NextScoreTickIndex { get; set; }
        public int CurrentNodeIndex { get; set; }
        // Time of the most recent physical press that opened/refreshed LinkTail
        // assistance. Auto-judged tails never move this timestamp, so a single
        // press cannot cascade through a long, tightly spaced link trill.
        public double CurrentNodeAssistPressSeconds { get; set; }
        public bool AccuracyCompletionReserved { get; set; }
        public bool AccuracyCompletionResolved { get; set; }
        public double AccuracyCompletionWeight { get; set; }
        public JudgementTier StartJudgement { get; set; } = JudgementTier.Good;
        public int NextTailSoundIndex { get; set; }
    }

    private readonly Dictionary<ChartEventKey, HoldRuntime> _holdStates = new();
    private readonly HashSet<ChartEventKey> _missedEvents = new();
    // Events can become active only after a successful bank-switch superFlick. If an
    // event was already past its judgement window before the bank became active,
    // it was never hittable and must be consumed without generating a MISS.
    private readonly HashSet<ChartEventKey> _gameplaySeenActiveEvents = new();
    private readonly HashSet<ChartEventKey> _gameplayIgnoredEvents = new();
    private readonly HashSet<SuperFlickVisualKey> _superFlickResolvedThisFrame = new();
    private readonly HashSet<SuperFlickVisualKey> _resolvedSuperFlicks = new();
    // Once an incoming SuperFlick warning is shown, keep it alive through its
    // authored timing and short exit animation even if that SuperFlick switches
    // the active bank at the same instant.
    private readonly Dictionary<SuperFlickVisualKey, double> _neoClassicSuperFlickWarningExpiry = new();
    private readonly List<SuperFlickVisualKey> _neoClassicSuperFlickWarningExpiredScratch = new();
    private readonly List<ChartEvent> _pendingSuperFlickStateChanges = new();
    private bool _superFlickDebugEnabled;
    private readonly Queue<string> _superFlickDebugRecent = new();
    private readonly LaneHighlightState[] _laneHighlights =
        Enumerable.Range(0, 16).Select(_ => new LaneHighlightState()).ToArray();
    private readonly Dictionary<string, BankSwitchTransitionState> _bankSwitchTransitions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["left"] = new BankSwitchTransitionState(),
        ["right"] = new BankSwitchTransitionState()
    };
    private string _superFlickDebugPath = string.Empty;
    private int _superFlickDebugFrame;
    private int _superFlickDebugMaxRecent = 12;
    private int _combo;
    private int _maxCombo;
    private string _lastJudgement = string.Empty;
    private Color _lastJudgementColor = Text;
    private double _judgementUiTimer;
    private double _comboUiTimer;
    private double _comboPulseTimer;
    private double _judgementPulseTimer;
    private double _earlyLateUiTimer;
    private double _earlyLatePulseTimer;
    private double _timingOffsetUiTimer;
    private double _timingOffsetPulseTimer;
    private double _lastTimingOffsetMs;
    private bool _hasTimingOffset;

    private sealed class HitDeltaSample
    {
        public double OffsetMs;
        public JudgementTier Tier;
        public double RemainingLifetime;

        public HitDeltaSample(double offsetMs, JudgementTier tier, double remainingLifetime)
        {
            OffsetMs = offsetMs;
            Tier = tier;
            RemainingLifetime = remainingLifetime;
        }
    }

    private readonly List<HitDeltaSample> _hitDeltaSamples = new();
    private readonly List<ScoreEntry> _scoreEntries = new();
    private bool _scoreModelDirty;
    private readonly Dictionary<ChartEventKey, ScoreEntry> _scoreEventEntries = new();
    private readonly Dictionary<SuperFlickVisualKey, ScoreEntry> _scoreSuperFlickEntries = new();
    private readonly Dictionary<ChartEventKey, List<ScoreEntry>> _scoreHoldTickEntries = new();
    private readonly HashSet<int> _scoredEntryIds = new();
    private readonly Dictionary<string, List<int>> _scoreBoundaries = new(StringComparer.OrdinalIgnoreCase)
    {
        ["left"] = new List<int>(),
        ["right"] = new List<int>()
    };
    private readonly Dictionary<(string Side, int Segment), double> _scoreSegmentBudgets = new();
    private double _scoreBasePoints;
    private double _scorePerfectPlusBonus;
    private double _autoJudgementSeconds;

    // Both gauge models are tracked internally, but gameConfig.gauge selects
    // which one is active for gameplay clearing and for the skin-facing value.
    // "easy" is Effective-style (0 -> 100, 70 clear); "hard" is
    // Excessive-style (100 -> 0, failure at 0).
    private double _easyGauge;
    private double _hardGauge;
    private string _activeGaugeType = "hard";
    private double _accuracySum;
    private double _accuracyResolvedWeight;
    private double _accuracyBudget;
    private int _perfectPlusCount;
    private int _perfectCount;
    private int _goodCount;
    private int _missCount;
    private readonly HashSet<int> _resolvedAccuracyEntryIds = new();
    private double _gaugeCheckpointWeight;

    private const double BaseScoreTarget = 10_000_000.0;
    private const double PerfectPlusBonusTarget = 1_000_000.0;
    // One successful lane-switch superFlick is worth five ordinary score units.
    private const double SuperFlickScoreWeight = 5.0;
    // Hold ticks are worth only a fraction of a normal judgement. The same
    // fractional weight is used by the accuracy budget; judgement quality then
    // applies on top of that (for example, Good receives the normal Good
    // reduction).
    private const double HoldTickScoreWeight = 0.25;
    private const double HoldTickAccuracyWeight = 0.25;
    // Score rewards are intentionally independent from timing accuracy:
    // Perfect+ earns the full base value, Perfect earns 80%, Good earns 40%,
    // and Miss earns nothing. Perfect+ also receives the separate 10% bonus.
    private const double PerfectScoreMultiplier = 0.80;
    private const double GoodScoreMultiplier = 0.40;

    private const double EasyGaugeClear = 70.0;
    private const double GaugeMax = 100.0;
    private const double EasyGoodGaugeMultiplier = 0.25;
    // Effective-style recovery is intentionally a little larger than one full
    // gauge bar over a perfect chart, so a small number of Goods can be
    // recovered later instead of making 100% effectively perfect-only.
    // Hold ticks use a reduced checkpoint weight just like accuracy.
    private const double EasyPerfectRecoveryBudget = 200.0;
    private const double HardPerfectRecoveryBudget = 60.0;
    private const double EasyMinimumPerfectRecovery = 0.15;
    private const double HardMinimumPerfectRecovery = 0.0375;

    // Defaults for charts without saved per-difficulty timing windows.
    private const double DefaultPerfectPlusWindowMs = 30.0;
    private const double DefaultPerfectWindowMs = 70.0;
    private const double DefaultGoodWindowMs = 120.0;

    // The active chart carries its own per-difficulty windows. Use the same
    // values for hit grades, auto-miss timing, and the accuracy curve.
    private double PerfectPlusWindowMs => _chart?.PerfectPlusWindowMs ?? DefaultPerfectPlusWindowMs;
    private double PerfectWindowMs => _chart?.PerfectWindowMs ?? DefaultPerfectWindowMs;
    private double GoodWindowMs => _chart?.GoodWindowMs ?? DefaultGoodWindowMs;
    private double GameplayHitWindowSeconds => GoodWindowMs / 1000.0;
    private double LinkAssistWindowSeconds => GameplayHitWindowSeconds;

    private const double EasyMissPenalty = 2.0;
    private const double EasyLongMissPenalty = 0.5;
    private const double HardPerfectGaugeMultiplier = 0.25;
    private const double HardGoodGaugeMultiplier = 0.0625;
    private const double HardMissPenalty = 9.0;
    private const double HardLongMissPenalty = 2.25;

    private static readonly Color Background = new(9, 12, 18);
    private static readonly Color Grid = new(54, 62, 76, 125);
    private static readonly Color Text = new(232, 234, 237);
    private static readonly Color Muted = new(141, 149, 165);
    private static readonly Color Active = new(255, 215, 0, 220);
    private static readonly Color Inactive = new(62, 67, 77, 120);
    private static readonly Color Tap = new(59, 130, 246);
    private static readonly Color Hold = new(245, 158, 11);
    private static readonly Color Simultaneous = new(168, 85, 247);
    private static readonly Color OuterSuperFlick = new(34, 197, 94);
    private static readonly Color InnerSuperFlick = new(217, 70, 239);

    private const float BodyWidthFraction = 1.00f;
    private const float LinkTailScale = 1.00f;



    public double PlaySeconds => _playSeconds;
    public bool Playing => _playing;
    public bool MainMenuPlayMode => _lockMenuPlayMode;
    private bool IsAutoplayRun => _lockMenuPlayMode && !_gameplayMode && !_chartEditorMode;
    // Keep editor overlays, selection, hover, and live update behavior distinct from
    // gameplay note visuals. Manual editor gameplay uses the normal gameplay travel,
    // judgement, and hold/link rendering paths without switching off editor UI.
    private bool UsesInteractiveGameplayRendering => _gameplayMode && !_chartEditorMode;
    private bool UsesGameplayNoteRendering => _gameplayMode;
    public bool GameplayPaused => _gameplayPaused;
    /// <summary>True while the global screen is showing the gameplay result view.</summary>
    public bool GameplayResultActive => _gameplayResultActive;
    public bool HardGaugeGameOverActive => _hardGaugeGameOverActive;
    public bool HandlesResultActionInput => _gameplayResultActive || _hardGaugeGameOverActive;
    public bool HandlesDifficultyConfirmationInput =>
        _editorCreateDifficultyConfirmOpen || _editorMetaDeleteConfirmOpen;
    // The destination can leave the opaque PREPARING transition only after the
    // hidden renderer/audio warm-up and the skin's first gameplay render are ready.
    // _playbackStartPending remains true until the skin intro finishes, even when
    // the chart/audio clock is already running underneath the loading transition.
    private bool GameplayStartupGraphicsReady =>
        _textures.PendingHitAnimationFrames == 0 &&
        _feedbackRenderWarmupDone &&
        _skinRuntime.IsGameplayIntroWarmupReady &&
        _gameplayStartupHiddenDrawFrames >= GameplayStartupHiddenDrawFramesRequired;

    public bool StartupWarmupComplete =>
        _startupWarmupRemainingSeconds <= 0.0 && GameplayStartupGraphicsReady && !_audio.IsLoading;
    public AresChart? Chart => _chart;
    public bool ChartEditorMode => _chartEditorMode;
    public bool EditorTextInputActive => _chartEditorMode &&
        (_editorMetaEditingField is not null || _editorBpmInputFocused ||
         _editorDurationInputFocused || _editorStutterInputField != EditorStutterInputField.None ||
         _editorPreviewFocusedField >= 0 || _editorVisualizerEditingField is not null);
    internal long EditorRecoveryRevision => _editorRecoveryRevision;
    public bool HasUnsavedEditorChanges
    {
        get
        {
            if (!_chartEditorMode || _chart is null)
                return false;
            if (_editorHasUnsavedChanges)
                return true;
            if (_editorMetaEditingField is not null)
            {
                if (IsEditorLanTestAdbTextField(_editorMetaEditingField))
                    return false;
                var currentValue = GetEditorMetaFieldValue(_editorMetaEditingField, string.Empty);
                return !string.Equals(_editorMetaInputText.Trim(), currentValue.Trim(), StringComparison.Ordinal);
            }
            return false;
        }
    }
    public ChartBundleTemplate CurrentEditorBundleTemplate => _editorBundleTemplate;
    public string? CurrentEditorSourcePath
    {
        get
        {
            var code = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName);
            return _editorCommittedDeletedDifficultyCodes.Contains(code) ? null : _loadedSourcePath;
        }
    }
    public string CurrentEditorDifficultyCode => GetEditorDifficultyCode(_chart?.Difficulty, _sourceName);

    public static string GetEditorDifficultyCode(string? difficulty, string? sourceName = null)
    {
        var value = (difficulty ?? string.Empty).Trim().ToLowerInvariant();
        if (value.StartsWith("pattern_", StringComparison.Ordinal))
            value = value[8..];
        var mapped = value switch
        {
            "ez" or "easy" => "ez",
            "nm" or "normal" => "nm",
            "hd" or "hard" => "hd",
            "ex" or "expert" => "ex",
            "xt" or "extra" or "sc" or "secret" => "xt",
            _ => string.Empty
        };
        if (mapped.Length > 0)
            return mapped;

        var stem = Path.GetFileNameWithoutExtension(StripEditorDisabledSuffix(sourceName ?? string.Empty)).Trim().ToLowerInvariant();
        if (stem.StartsWith("pattern_", StringComparison.Ordinal))
            stem = stem[8..];
        return stem switch
        {
            "ez" or "easy" => "ez",
            "nm" or "normal" => "nm",
            "hd" or "hard" => "hd",
            "ex" or "expert" => "ex",
            "xt" or "extra" or "sc" or "secret" => "xt",
            _ => "ex"
        };
    }

    private double? GetEditorEstimatedLevel(AresChart chart)
    {
        ArgumentNullException.ThrowIfNull(chart);
        if (_editorLevelEstimateCache.TryGetValue(chart, out var cached))
            return cached;

        double? estimate = null;
        try
        {
            estimate = ChartLevelEstimator.Estimate(ChartRadarAnalyzer.Analyze(chart));
        }
        catch (Exception ex)
        {
            var logChartName = chart.Name ?? "Untitled";
            Program.LogRuntime(
                $"EDITOR_LEVEL_ESTIMATE_FAILED chart={logChartName} " +
                $"error={ex.GetType().Name}: {ex.Message}");
        }

        _editorLevelEstimateCache[chart] = estimate;
        return estimate;
    }

    private static string GetEditorSongJsonDifficultyKey(string? difficultyCode)
        => GetEditorDifficultyCode(difficultyCode) switch
        {
            "ez" => "easy",
            "nm" => "normal",
            "hd" => "hard",
            "ex" => "expert",
            "xt" => "sc",
            _ => string.Empty
        };

    /// <summary>
    /// Writes the explicit level, or the estimated fallback, into song.json only.
    /// The chart passed to TscLoader/AresWriter is never modified, so legacy
    /// in-chart TSC level metadata is not populated by an estimate.
    /// </summary>
    private void ApplyEditorSongJsonLevel(JsonObject root, AresChart chart, string? difficultyCode = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(chart);

        var code = GetEditorDifficultyCode(difficultyCode ?? chart.Difficulty, _sourceName);
        var key = GetEditorSongJsonDifficultyKey(code);
        if (key.Length == 0)
            return;

        JsonObject levels;
        if (root["difficulty_levels"] is JsonObject currentLevels)
        {
            levels = currentLevels;
        }
        else if (root["level"] is JsonObject legacyLevels)
        {
            levels = (JsonObject)legacyLevels.DeepClone();
            root.Remove("level");
            root["difficulty_levels"] = levels;
        }
        else
        {
            levels = new JsonObject();
            root["difficulty_levels"] = levels;
        }

        if (chart.Level.HasValue)
        {
            levels[key] = chart.Level.Value;
            return;
        }

        if (levels[key] is JsonValue existingLevel && existingLevel.TryGetValue<int>(out _))
            return;

        var estimate = GetEditorEstimatedLevel(chart);
        if (estimate.HasValue)
        {
            // song.json difficulty levels are integer metadata. Keep the full
            // fractional estimate for display, but retain the existing integer
            // export contract for this metadata fallback.
            levels[key] = (int)Math.Round(estimate.Value, MidpointRounding.AwayFromZero);
        }
    }

    private static string? FindExistingEditorSongJson(string chartPath)
    {
        var current = Path.GetDirectoryName(Path.GetFullPath(chartPath));
        for (var depth = 0; current is not null && depth < 10; depth++)
        {
            var candidate = Path.Combine(current, "song.json");
            if (File.Exists(candidate))
                return candidate;
            current = Directory.GetParent(current)?.FullName;
        }
        return null;
    }

    private void UpdateExistingEditorSongJsonLevel(string chartPath, AresChart chart, string? difficultyCode = null)
    {
        var sidecarPath = FindExistingEditorSongJson(chartPath);
        if (sidecarPath is null)
            return;

        JsonObject root;
        try
        {
            root = JsonNode.Parse(File.ReadAllText(sidecarPath)) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            Program.LogRuntime($"EDITOR_LEVEL_SONG_JSON_READ_FAILED path={sidecarPath} error={ex.GetType().Name}: {ex.Message}");
            return;
        }

        ApplyEditorSongJsonLevel(root, chart, difficultyCode);
        File.WriteAllText(sidecarPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static string GetEditorDifficultyName(string? code)
        => (code ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "ez" or "easy" => "Easy",
            "nm" or "normal" => "Normal",
            "hd" or "hard" => "Hard",
            "xt" or "extra" or "sc" or "secret" => "Extra",
            _ => "Expert"
        };

    private bool IsEditorDifficultyEnabled(string? difficultyCode)
    {
        var code = GetEditorDifficultyCode(difficultyCode);
        // A deletion is staged while the editor is open. Treat it as disabled
        // for exports and metadata, but do not remove the file until a save
        // successfully commits the change.
        if (_editorDeletedDifficultyCodes.Contains(code) || _editorCommittedDeletedDifficultyCodes.Contains(code))
            return false;
        return code == "xt"
            ? _editorExtraDifficultyEnabled
            : !_editorDisabledDifficultyCodes.Contains(code);
    }

    private bool HasEditorDifficultyChart(string? difficultyCode)
    {
        var code = GetEditorDifficultyCode(difficultyCode);
        if (_editorDeletedDifficultyCodes.Contains(code) || _editorCommittedDeletedDifficultyCodes.Contains(code)) return false;
        var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName);
        if (_editorDifficultyStates.TryGetValue(code, out var state))
        {
            // Cached chart data can outlive its file (or point at a planned path
            // for a new blank chart). The enable button reflects a file on disk,
            // not merely the presence of an in-memory difficulty state.
            if (!state.HasSourceChart || string.IsNullOrWhiteSpace(state.SourcePath))
                return false;
            if (File.Exists(state.SourcePath))
                return true;

            // A save or external rename may have changed the enabled suffix
            // while this in-memory state still holds the old path.
            if (state.FpkChartName is null)
            {
                var logicalPath = StripEditorDisabledSuffix(state.SourcePath);
                if (File.Exists(logicalPath))
                    return true;
                var disabledPath = logicalPath + ".disabled";
                if (File.Exists(disabledPath))
                {
                    // Re-anchor stale cached paths to the actual file. Once the
                    // user toggles this .disabled chart back on, the path still
                    // exists and we won't re-apply the on-disk state every frame.
                    state.SourcePath = disabledPath;
                    state.SourceName = Path.GetFileName(disabledPath);
                    if (string.Equals(code, activeCode, StringComparison.OrdinalIgnoreCase))
                    {
                        _loadedSourcePath = disabledPath;
                        _sourceName = state.SourceName;
                    }
                    if (code == "xt")
                        _editorExtraDifficultyEnabled = false;
                    else
                        _editorDisabledDifficultyCodes.Add(code);
                    return true;
                }
            }
            return false;
        }
        if (string.Equals(code, activeCode, StringComparison.OrdinalIgnoreCase))
            return !string.IsNullOrWhiteSpace(_loadedSourcePath) && File.Exists(_loadedSourcePath);
        try
        {
            var loaded = TryLoadSiblingEditorDifficulty(code, _editorSharedMusicBytes ?? _loadedMusicBytes);
            if (loaded is null) return false;
            loaded.HasSourceChart = true;
            _editorDifficultyStates[code] = loaded;
            if (IsEditorDifficultySourceDisabled(loaded.SourcePath, loaded.FpkChartName, loaded.SourceName))
            {
                if (code == "xt")
                    _editorExtraDifficultyEnabled = false;
                else
                    _editorDisabledDifficultyCodes.Add(code);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    // Read-only UI status: never probe the filesystem or parse another difficulty
    // while building the Info overlay. The action path may still call
    // HasEditorDifficultyChart when it actually needs to load a sibling chart.
    private bool HasEditorDifficultyChartKnown(string? difficultyCode)
    {
        var code = GetEditorDifficultyCode(difficultyCode);
        if (_editorDeletedDifficultyCodes.Contains(code) ||
            _editorCommittedDeletedDifficultyCodes.Contains(code))
            return false;

        if (_editorDifficultyStates.TryGetValue(code, out var state))
            return state.HasSourceChart && !string.IsNullOrWhiteSpace(state.SourcePath);

        var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName);
        return string.Equals(code, activeCode, StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(_loadedSourcePath);
    }

    private bool ShouldIncludeEditorDifficultyInBundleExport(string? difficultyCode, EditorDifficultyState state)
    {
        var code = GetEditorDifficultyCode(difficultyCode, state.SourceName);
        if (!IsEditorDifficultyEnabled(code))
            return false;

        // A confirmed new difficulty has a real, valid empty chart file, so it is
        // retained even before notes are authored. Omit only unsaved placeholders
        // with neither a backing file nor authored chart content.
        // Re-check loose chart paths in case a save or external file change made
        // the cached HasSourceChart flag stale; an FPK path alone is not a chart.
        var hasSourceChart = state.HasSourceChart;
        if (!hasSourceChart && state.FpkChartName is null && !string.IsNullOrWhiteSpace(state.SourcePath))
        {
            var logicalPath = StripEditorDisabledSuffix(state.SourcePath);
            var extension = Path.GetExtension(logicalPath);
            if ((extension.Equals(".tsc", StringComparison.OrdinalIgnoreCase) ||
                 extension.Equals(".ares", StringComparison.OrdinalIgnoreCase)) &&
                (File.Exists(state.SourcePath) || File.Exists(logicalPath)))
                hasSourceChart = true;
        }
        return hasSourceChart || HasEditorDifficultyAuthoredContent(state.Chart);
    }

    private static bool HasEditorDifficultyAuthoredContent(AresChart chart)
    {
        foreach (var ev in chart.Events)
        {
            if (ev.LoopReconstructed)
                continue;

            // Main notes and editor panel events are user-authored chart content.
            if (ev.RawType == 1 && ev.Kind == "Note" && ev.NoteType != NoteType.End &&
                ((ev.Track >= 0 && ev.Track <= 15) || (ev.Track >= 17 && ev.Track <= 20)))
                return true;

            // Additional tempo changes and authored tempo-ramp/stutter metadata
            // distinguish a deliberately edited chart from a blank placeholder.
            if (ev.RawType == 3 && ev.Tick > 0 && float.IsFinite(ev.Value) && ev.Value > 0f)
                return true;
            if (ev.Track == 30 && ev.RawType == 1 && (ev.Attr is 1 or 2 or 3 or 20) && ev.Duration > 0)
                return true;
        }

        return false;
    }

    private void DeleteEditorDifficultyFromSession()
    {
        var code = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart?.Difficulty, _sourceName);
        _editorDifficultyStates.Remove(code);
        _editorDeletedDifficultyCodes.Add(code);
        _editorMetaDeleteConfirmOpen = false;
        _editorMetaScroll.Reset();
        _editorMetaScrollOffset = 0;
        MarkEditorDirty(auxiliaryChange: true);
        _statusMessage = $"{GetEditorDifficultyName(code)} difficulty marked for deletion. The file will be deleted when you save.";
    }

    private void ToggleEditorDifficultyEnabled(string? difficultyCode)
    {
        var code = GetEditorDifficultyCode(difficultyCode);
        // The enable control only applies to chart files that already exist.
        // A missing difficulty remains selectable so the user can create it,
        // but cannot be toggled on until it has been saved once.
        if (!HasEditorDifficultyChart(code))
            return;
        if (code == "xt")
        {
            _editorExtraDifficultyEnabled = !_editorExtraDifficultyEnabled;
            return;
        }

        if (!_editorDisabledDifficultyCodes.Add(code))
            _editorDisabledDifficultyCodes.Remove(code);
    }

    private static string GetTscDifficultyStem(string? code)
    {
        var normalized = GetEditorDifficultyCode(code);
        return normalized == "xt" ? "sc" : normalized;
    }

    public event Action? SaveTscOnlyRequested;
    public event Action? SaveJsonRequested;
    public event Action? SaveTscZipRequested;
    public event Action? SaveAresRequested;
#if !TSC_PUBLISH
    public event Action? SaveFpkRequested;
#endif
    public event Action? SaveTstsRequested;
    public event Action? QuickSaveRequested;

    public void ConfigureChartEditor(bool enabled, bool deferChartDependentWork = false)
    {
        if (!enabled)
            CloseEditorPanelAnimationBankCopyModal();
        if (!enabled && _editorPreviewMode)
            SetEditorPreviewMode(false);
        var enteringEditor = enabled && !_chartEditorMode;
        _chartEditorMode = enabled;
        if (enteringEditor)
        {
            _tempoLines = true;
            _constantScroll = false;
        }
        SyncEditorConstantScrollMode();
        if (enteringEditor)
        {
            _editorHasUnsavedChanges = false;
            _editorHasAuxiliaryUnsavedChanges = false;
            _editorSavedChartBaselines.Clear();
            // Always open the editor in its dedicated top-down 2D view. The
            // editor starts expanded and remembers this preference while 3D
            // temporarily forces the actual layout to collapsed.
            _editorPreferredCompact = _compact;
            _topDownViewEnabled = true;
            _compact = _editorPreferredCompact;
            ApplyActiveViewPlayfieldConfig(rebuildChartMotionPaths: !deferChartDependentWork);
        }
        var gameplaySkinEditorMode = enabled && !_editorPreviewMode;
        _skinRuntime.SetEditorMode(gameplaySkinEditorMode);
        _pauseSkinRuntime.SetEditorMode(gameplaySkinEditorMode);
        _resultSkinRuntime.SetEditorMode(gameplaySkinEditorMode);
        _chartEditorInterfaceRuntime.SetEditorMode(enabled);
        if (enabled)
        {
            CloseEditorMetaPanel();
            _editorMetaBbCodeStripOpen = false;
            _editorMetaBbCodeStripField = null;
            _lockMenuPlayMode = false;
            _hideDebugHud = false;
            _gameplayMode = false;
            _playing = false;
            _playbackStartPending = false;
            _gameplayPaused = false;
            _gameplayResultActive = false;
            _gameplayResultTransitionPending = false;
            _audio.Stop();
            _editorPlacementEnabled = false;
            _editorConnectorMode = false;
            _editorPreviewLeftBank = null;
            _editorPreviewRightBank = null;
            _editorPreviewStartLeftBank = null;
            _editorPreviewStartRightBank = null;
            _editorPreviewLeftBankLocked = false;
            _editorPreviewRightBankLocked = false;
            _editorPreviewGearState = null;
            _editorMenuSection = EditorMenuSection.None;
            _editorBpmInputFocused = false;
            _editorBpmInputReplaceOnNextKey = false;
            _editorBpmPlacementPending = false;
            _editorSelectedTempoEvent = null;
            _editorSnapDivisor = 4;
            _beatLines = true;
            // ConfigureChartEditor is called before the selected chart is loaded.
            // Use a safe default during that early call; LoadChartObject replaces
            // it with the loaded chart's initial BPM as soon as TempoMap exists.
            _editorBpmInputText = (_tempo?.BpmAt(0) ?? _chart?.InitialTempo ?? 120.0)
                .ToString("0.##", CultureInfo.InvariantCulture);
            _editorSelectedLinkRoot = null;
            _selectedEventKey = null;
            _selectedBeatTick = null;
            _selectedBeatTrack = null;
            _hoverBeatTick = null;
            _hoverTrack = null;
            _editorHoverCacheValid = false;
            _statusMessage = "Chart Editor | select a note tool, then tap any lane to place notes";
        }

        if (enteringEditor)
        {
            // Opening the editor may happen after the window has been resized.
            // Refresh both render configs and the Lua skin against the current
            // viewport instead of relying on whatever dimensions were cached
            // when this Playfield instance was first created.
            // The editor interface script is intentionally deferred during
            // gameplay startup; load it before refreshing editor layout/config.
            using (new LoadTimingScope("skin_runtime_editor_activation"))
                _chartEditorInterfaceRuntime.EnsureLoaded();
            RefreshChartEditorInterfaceLayoutForActiveScript();
            var editorStatus = _statusMessage;
            ReloadSkinForCurrentViewport();
            _statusMessage = editorStatus;
        }

        // ConfigureChartEditor is called once before the chart is loaded and once
        // after chart preparation. The latter call is the first point where the
        // gameplay skin can be prewarmed against the editor's final viewport/state.
        if (enabled && _chart is not null && _tempo is not null)
        {
            // The chart may have been prepared while this Playfield was hidden,
            // before its regular Update loop refreshed the skin's game-state view.
            RefreshSkinGameState();
            PrewarmEditorGameplayPreviewSkin();
        }
    }

    private void SetEditorPreviewMode(bool enabled)
    {
        if (!_chartEditorMode || _editorPreviewMode == enabled)
            return;

        if (enabled)
        {
            _editorPreviewPreviousBeatLines = _beatLines;
            _editorPreviewPreviousTempoLines = _tempoLines;
            _editorPreviewPreviousTopDownViewEnabled = _topDownViewEnabled;
            _beatLines = false;
            _tempoLines = false;
            CloseEditorMetaPanel();
            _editorMetaBbCodeStripOpen = false;
            _editorMetaBbCodeStripField = null;
            _editorElementDropdownOpen = false;
            _editorMenuSection = EditorMenuSection.None;
            _editorPlacementEnabled = false;
            _editorConnectorMode = false;
            _editorBpmInputFocused = false;
            _editorBpmInputReplaceOnNextKey = false;
            _editorBpmPlacementPending = false;
            _editorDurationInputFocused = false;
            _editorStutterInputField = EditorStutterInputField.None;
            _editorStutterInputReplaceOnNextKey = false;
            _editorSelectLineDragging = false;
            _editorRectSelecting = false;
            _editorRectSelectionArmed = false;
            CancelEditorMetaField();
            _editorPreviewMode = true;

            // Gameplay preview always uses the 3D playfield, with all banks
            // collapsed to the active route. Keep the editor's 2D/3D preference
            // and expanded/collapsed preference so leaving preview restores them.
            if (_topDownViewEnabled)
            {
                ToggleTopDownView();
            }
            else if (!_compact)
            {
                _compact = true;
                _projection.Compact = true;
                _projection.InvalidateGeometryCaches();
                InvalidateLaneMeshCache();
            }

            _skinRuntime.SetEditorMode(false);
            _pauseSkinRuntime.SetEditorMode(false);
            _resultSkinRuntime.SetEditorMode(false);
            _statusMessage = "In-game preview. Use the configured preview and gameplay keybinds.";
        }
        else
        {
            _editorPreviewMode = false;
            if (_editorPreviewPreviousTopDownViewEnabled && !_topDownViewEnabled)
                ToggleTopDownView();
            _beatLines = _editorPreviewPreviousBeatLines;
            _tempoLines = _editorPreviewPreviousTempoLines;
            _skinRuntime.SetEditorMode(true);
            _pauseSkinRuntime.SetEditorMode(true);
            _resultSkinRuntime.SetEditorMode(true);
            _statusMessage = "Chart editor view.";
        }

        _skinRuntime.SetEditorPreviewMode(_editorPreviewMode);
        _editorHoverCacheValid = false;
        RefreshSkinGameState();
        if (enabled)
            PrewarmGameplayAnimationFontsIfActive();
    }

    public void SetStatusMessage(string? message) => _statusMessage = message;

    private void CloseEditorMetaPanel()
    {
        // Media-tab audio previews belong to the INFO panel. Stop and dispose
        // them whenever it closes, regardless of how the panel was dismissed.
        if (_editorMetaPanelOpen)
            StopEditorPreviewPlayback();
        if (_editorVisualizerSettingsOpen)
            CloseEditorVisualizerSettings();
        if (_editorBackgroundVideoImportSettingsOpen)
            CloseEditorBackgroundVideoImportSettings();
        _editorMetaPanelOpen = false;
        InvalidateEditorMediaAssetCaches();
    }

    public void ToggleEditorInfoMenu()
    {
        if (!_chartEditorMode)
            return;
        // The INFO command cancels an active preview tick pick before changing
        // panels, matching the toolbar action and Escape behavior.
        if (CancelEditorPreviewChartTickPick())
            return;
        // Let Escape close the modal preview editor and discard only an uncommitted
        // metadata text edit; otherwise it toggles INFO instead of leaving the editor.
        if (_editorPreviewEditorOpen)
        {
            CloseEditorPreviewEditor();
            return;
        }
        if (_editorMetaEditingField is not null)
            CancelEditorMetaField();

        if (_editorMetaPanelOpen)
        {
            CloseEditorMetaPanel();
            return;
        }

        _editorMetaPanelOpen = true;
        _editorMetaScroll.Reset();
        _editorMetaScrollOffset = 0;
        _editorElementDropdownOpen = false;
    }

    private void MarkEditorDirty(bool auxiliaryChange = false, bool recomputeSavedBaseline = true)
    {
        InvalidateEditorMetaStatsCache();
        _editorLevelEstimateCache.Clear();
        if (_chartEditorMode)
        {
            _editorRecoveryRevision++;
            if (auxiliaryChange)
                _editorHasAuxiliaryUnsavedChanges = true;
            // Forward edits can mark the chart dirty immediately. Deep baseline
            // comparison is only needed after Undo/Redo, when the user may have
            // returned the chart exactly to its saved state. Avoid an O(chart size)
            // comparison after every placement, move, or deletion.
            if (recomputeSavedBaseline)
                RefreshEditorDirtyState();
            else
                _editorHasUnsavedChanges = true;
            _editorDiagnosticsDirty = true;
            lock (_editorLanTestSync)
            {
                _editorLanTestChangeRevision++;
                if (_editorLanTestRunning || _editorLanTestBusy)
                    _editorLanTestDataStale = true;
            }
        }
    }

    private void SyncEditorConstantScrollMode()
    {
        // Constant scroll is an editor-only view option. Gameplay MMOD uses a
        // base-BPM-normalized tick distance in ChartProjection, so tempo changes
        // continue to change note velocity instead of forcing constant px/sec.
        var shouldUseConstantScroll = _chartEditorMode && _constantScroll;
        // The editor shares the user's XMOD/MMOD preference with gameplay;
        // constant-scroll remains a separate editor-only toggle.
        var desiredScrollMode = GameConfig.NormalizeScrollMode(_skin.GameConfig.ScrollMode);
        var constantScrollChanged = _projection.ConstantScroll != shouldUseConstantScroll;
        var scrollModeChanged = !string.Equals(
            GameConfig.NormalizeScrollMode(_projection.ScrollMode),
            desiredScrollMode,
            StringComparison.Ordinal);
        if (!constantScrollChanged && !scrollModeChanged)
            return;

        _projection.ConstantScroll = shouldUseConstantScroll;
        _projection.ScrollMode = desiredScrollMode;
        if (_chart is not null && _tempo is not null)
            RebuildRenderEventCache();
    }

    private void MarkEditorSaved(bool clearRecovery = true)
    {
        EditorChartBaselineSaved();
        if (clearRecovery)
            EditorRecoveryStorage.Clear();
    }

    public void PausePlaybackForEditorSettings()
    {
        if (!_chartEditorMode)
            return;

        // Opening Settings should never leave the editor preview playing behind
        // the menu. Keep the playhead where it is and require the user to resume
        // it explicitly when returning to the editor.
        _playing = false;
        _playbackStartPending = false;
        _audio.Stop();
        _audioResyncPending = false;
        _editorWheelScrollPauseActive = false;
        _editorWheelResumeAfterScroll = false;
        _editorWheelScrollIdleRemaining = 0.0;
        _editorSeekPauseActive = false;
        _editorSeekResumePlayback = false;
    }

    public void StopPlaybackForEditorExit(bool preserveEditorModeForTransition = false)
    {
        CloseEditorPanelAnimationBankCopyModal();
        _holdGameplayIntroUntilTransitionComplete = false;
        _gameplayStartupHiddenDrawFrames = 0;
        StopEditorPreviewPlayback();
        CloseEditorVisualizerSettings();
        CloseEditorBackgroundVideoImportSettings();
        _editorPreviewEditorOpen = false;
        _playing = false;
        _playbackStartPending = false;
        _audio.Stop();

        // During the fade-out, DrawTransitionFrame still draws the editor as its
        // outgoing screen. Keep both the built-in editor view and the Lua
        // editor-mode flag until the transition commits and disposes this object.
        // The editor session is ending. Release the pristine source audio now;
        // saved/exported copies have already been written separately.
        _editorOriginalMusicSourceBytes = null;
        _editorOriginalMusicOpusBytes = null;
        _editorOriginalMusicSourceExtension = ".opus";
        _editorMusicVolumePercent = 100;
        _editorMusicVolumePendingPercent = 100;
        _editorMusicVolumeSliderDragging = false;

        if (!preserveEditorModeForTransition)
        {
            ReleaseTstsWorkingDirectory();
            _loadedTstsBundlePath = null;
            _skinRuntime.SetEditorMode(false);
            _pauseSkinRuntime.SetEditorMode(false);
            _resultSkinRuntime.SetEditorMode(false);
            _chartEditorMode = false;
            SyncEditorConstantScrollMode();
        }

        // The editor-only attenuation must not leak into the next gameplay
        // session. The pending percentage was reset above, so this restores the
        // user's normal Music Volume setting even when this Playfield is reused.
        ApplyEditorMusicPlaybackVolume();
    }

    private void PrewarmGameplayAnimationFontsIfActive()
    {
        // The editor's gameplay preview uses the same rank-up and clear
        // animations as normal gameplay. Prepare their atlases when the editor
        // first loads, rather than waiting for the user to enter preview mode.
        if (!_lockMenuPlayMode && !_editorPreviewMode && !_chartEditorMode)
            return;

        var timingStage = _editorPreviewMode
            ? "skin_gameplay_animation_font_prepare_editor_preview"
            : _chartEditorMode
                ? "skin_gameplay_animation_font_prepare_editor_startup"
                : "skin_gameplay_animation_font_prepare";
        using (new LoadTimingScope(timingStage))
            _skinRuntime.PrepareGameplayAnimationFonts();
    }

    /// <summary>Notifies the skin that gameplay is preparing.</summary>
    public void OnGameplayPreparing()
    {
        _holdGameplayIntroUntilTransitionComplete = true;
        _gameplayStartupHiddenDrawFrames = 0;
        PrewarmGameplayAnimationFontsIfActive();
        _skinRuntime.OnGameplayPreparing();
        // The first intro frame has slightly different panel geometry from the
        // later representative prewarm frame. Prepare its real initial state now,
        // but keep all panel components transparent until the transition ends.
        _skinRuntime.PrepareGameplayIntroFrame();
    }

    /// <summary>Releases the hidden intro after the global gameplay transition has completely faded out.</summary>
    public void ReleaseGameplayIntroTransitionHold()
    {
        _holdGameplayIntroUntilTransitionComplete = false;
    }

    public void SetScoreRecordPath(string? chartPath)
    {
        _scoreRecordPath = string.IsNullOrWhiteSpace(chartPath) ? null : Path.GetFullPath(chartPath);
        _scoreSavedForCurrentRun = false;
    }

    /// <summary>Sets the result-screen artwork selected in Song Select.</summary>
    public void SetResultArtworkPaths(string? albumPath, string? albumBigPath)
    {
        _resultArtworkAlbumPathOverride = albumPath;
        _resultArtworkAlbumBigPathOverride = albumBigPath;
        // Song Select supplies artwork for the next chart before gameplay starts.
        // Resolve/convert and upload it only when the result screen is actually
        // opened; replacing the selection must not launch FFmpeg during startup.
        if (_gameplayResultActive)
            RefreshResultSongInfo();
    }

    public string? SourceName => _sourceName;
    public string? StatusMessage => _statusMessage;
#if !TSC_PUBLISH
    public string SuggestedFpkExportFileName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_loadedSourcePath) &&
                string.Equals(Path.GetExtension(_loadedSourcePath), ".fpk", StringComparison.OrdinalIgnoreCase))
                return Path.GetFileName(_loadedSourcePath);
            var stem = Path.GetFileNameWithoutExtension(_loadedSourcePath ?? _sourceName ?? "chart");
            return (string.IsNullOrWhiteSpace(stem) ? "chart" : stem) + ".fpk";
        }
    }
#endif



    public sealed record PreparedFpkLoad(
        string SourcePath,
        string ChartName,
        byte[] ChartBytes,
        byte[]? MusicBytes,
        FpkPackage Package);
























































































































































































































































































































































































































































































    public void SetSongBaseBpm(double bpm)
    {
        if (!double.IsFinite(bpm) || bpm <= 0)
            return;
        _projection.SongBaseBpm = bpm;
    }

    public void ConfigureMenuPlayMode(bool enabled, bool autoplay = false)
    {
        _lockMenuPlayMode = enabled;
        _hideDebugHud = enabled;
        if (!enabled)
            return;

        // Menu gameplay can either accept manual input or use the existing automatic
        // judgement path. Keep the locked result/pause flow in both modes.
        _gameplayMode = !autoplay;
        _compact = true;
        _projection.Compact = true;
        _scoreDebugEnabled = false;
        _showAuxTrackDebug = false;
        // Keep the performance/memory overlay available in locked menu-play mode.
        _superFlickDebugEnabled = false;
        _disableOrbitLaneTransition = false;
        _disableTransitionFlash = false;
        _beatLines = false;
        _statusMessage = null;
        _gameplayPaused = false;
        _pauseSelection = 0;
        _pauseBackRequested = false;
        _gameplayResultActive = false;
        _hardGaugeGameOverActive = false;
        _projection.InvalidateGeometryCaches();
        InvalidateLaneMeshCache();
    }

    public Playfield(GraphicsDevice graphics, SpriteFont font, SkinContext skin, Effect laneLineEffect, Effect? skinSparklesEffect = null, Effect? skinQuad3DEffect = null)
    {
        using var loadTiming = new LoadTimingScope("playfield_constructor");
        _graphics = graphics;
        _skin = skin;
        _skinSparklesEffect = skinSparklesEffect;
        _skinQuad3DEffect = skinQuad3DEffect;
        _laneLineEffect = laneLineEffect ?? throw new ArgumentNullException(nameof(laneLineEffect));
        var gameConfigPath = UserDataPaths.GameConfigPath;
        var (initialVirtualWidth, initialVirtualHeight) = GetVirtualResolution(graphics.Viewport.Width, graphics.Viewport.Height);
        _lastSkinScriptVirtualWidth = initialVirtualWidth;
        _lastSkinScriptVirtualHeight = initialVirtualHeight;
        using (new LoadTimingScope("skin_runtime_gameplay"))
            _skinRuntime = new SkinRuntime(
                skin.SkinDirectory,
                graphics,
                "skin.lua",
                skin.GameConfig,
                gameConfigPath,
                initialVirtualWidth,
                initialVirtualHeight,
                skinSparklesEffect: skinSparklesEffect,
                skinQuad3DEffect: skinQuad3DEffect);
        _pauseSkinRuntime = new SkinRuntime(
            skin.SkinDirectory,
            graphics,
            "gameplayPause.lua",
            skin.GameConfig,
            gameConfigPath,
            initialVirtualWidth,
            initialVirtualHeight,
            skinSparklesEffect: skinSparklesEffect,
            skinQuad3DEffect: skinQuad3DEffect,
            deferInitialLoad: true);
        _resultSkinRuntime = new SkinRuntime(
            skin.SkinDirectory,
            graphics,
            "gameplayResult.lua",
            skin.GameConfig,
            gameConfigPath,
            initialVirtualWidth,
            initialVirtualHeight,
            skinSparklesEffect: skinSparklesEffect,
            skinQuad3DEffect: skinQuad3DEffect,
            deferInitialLoad: true);
        _chartEditorInterfaceRuntime = CreateSkinRuntime(
            skin, "chartEditorInterface.lua", initialVirtualWidth, initialVirtualHeight);
        RefreshChartEditorInterfaceLayoutForActiveScript(force: true);
        _skin.UIConfig = _skinRuntime.UIConfig;
        var defaultSkinDirectory = SkinScriptPathResolver.DefaultSkinDirectory(skin.RootDirectory);
        var defaultAudioDirectory = Path.Combine(defaultSkinDirectory, "audio");
        using (new LoadTimingScope("skin_resource_initialization"))
        {
            _hitSounds = new HitSoundPlayer(skin.AudioDirectory, defaultAudioDirectory);
            _textures = new NoteTextures(
                graphics,
                skin.TextureDirectory,
                Path.Combine(defaultSkinDirectory, "textures"));
        }
        using (new LoadTimingScope("playfield_graphics_resource_initialization"))
        {
            _spriteBatch = new SpriteBatch(graphics);
            _primitiveEffect = new BasicEffect(graphics)
            {
                VertexColorEnabled = true,
                TextureEnabled = false,
                LightingEnabled = false
            };
            _textureEffect = new BasicEffect(graphics)
            {
                VertexColorEnabled = true,
                TextureEnabled = true,
                LightingEnabled = false
            };
            _pixel = NativeResourceDiagnostics.TrackTexture(new Texture2D(graphics, 1, 1), NativeResourceCategory.Gameplay);
            _pixel.SetData(new[] { Color.White });
            _circle = CreateCircleTexture(graphics, 64);
        }
        _font = font;
        using (new LoadTimingScope("playfield_skin_config_apply"))
        {
            if (_skinRuntime.TryGetPlayfieldConfig("gameplay", out var gameplayConfig, out var gameplayConfigError))
                _skin.RenderConfig = gameplayConfig;
            else
                _statusMessage = $"Gameplay playfield config failed: {gameplayConfigError}";

            if (!ReloadEditorPlayfieldConfig(out var editorConfigError))
                _statusMessage = $"Editor playfield config failed: {editorConfigError}";

            QueueLegacyHitAnimationPreload(skin.RenderConfig);
            _projection.LoadRenderConfig(skin.RenderConfig);
        }
        // The editor view uses the same playfield configuration API with the "editor" view key.
        // If the selected skin has no provider/module, SkinRuntime inherits the bundled Default module.
        _activeGaugeType = GameConfig.NormalizeGaugeType(skin.GameConfig.Gauge);
        _projection.ScrollSpeedScale = skin.GameConfig.ScrollSpeedScale;
        SyncEditorConstantScrollMode();
        var (virtualWidth, virtualHeight) = GetVirtualResolution(graphics.Viewport.Width, graphics.Viewport.Height);
        _projection.Resize(virtualWidth, virtualHeight);
        // SkinContext.RenderConfig starts with an in-memory emergency configuration.
        // Apply the selected skin's gameplay/editor configuration before rendering begins.
    }
    public void CreateEmptyEditorChart(
        string difficulty = "Expert",
        ChartBundleTemplate template = ChartBundleTemplate.Tsc,
        string songName = "Untitled Song")
    {
        if (!_chartEditorMode)
            throw new InvalidOperationException("Enable Chart Editor mode before creating an empty chart.");

        _editorBundleTemplate = template;
        _bundleJudgementWindows.Clear();
        _bundleSeries = null;
        _editorCustomJudgementWindowEnabledDifficulties.Clear();
        _editorSharedAlbumBytes = null;
        _editorSharedAlbumBigBytes = null;
        _editorSharedVideoBytes = null;
        _editorSharedVideoExtension = ".webm";
        _editorSharedVideoRemoved = false;
        InvalidateSongBackgroundVideoPathCache();
        StopEditorPreviewPlayback();
        _editorSharedPreviewBytes = null;
        InvalidateEditorSavedPreviewDuration();
        _editorPreviewEditorOpen = false;
        _editorPreviewRangeInitialized = false;
        _editorMetaCategory = "SONG";
        _editorMetaScroll.Reset();
        _editorMetaScrollOffset = 0;
        var difficultyCode = GetEditorDifficultyCode(difficulty);
        var normalizedSongName = string.IsNullOrWhiteSpace(songName) ? "Untitled Song" : songName.Trim();
        _loadedSourcePath = null;
        _loadedTstsBundlePath = null;
        ReleaseTstsWorkingDirectory();
        _loadedFpkChartName = null;
        _loadedAresHeaderTemplate = null;
        _loadedMusicBytes = null;
        _editorOriginalMusicSourceBytes = null;
        _editorOriginalMusicOpusBytes = null;
        _editorOriginalMusicSourceExtension = ".opus";
        _editorMusicVolumePercent = 100;
        _editorMusicVolumePendingPercent = 100;
        _editorMusicVolumeSliderDragging = false;
        _editorImportedSongAudio = false;
        _editorSharedMusicBytes = null;
        _editorSharedSongImportedAudio = false;
        _editorDifficultyStates.Clear();
        _editorDeletedDifficultyCodes.Clear();
        _editorCommittedDeletedDifficultyCodes.Clear();
        _editorDifficultySessionActive = false;
        _editorActiveDifficultyCode = null;
        _editorDifficultyDiscoverySourcePath = null;
        var chart = new AresChart
        {
            Name = normalizedSongName,
            Element = "DANCER",
            Difficulty = GetEditorDifficultyName(difficultyCode),
            Level = 1,
            TicksPerMeasure = 192,
            InitialTempo = 120.0,
            // Give a new chart sixteen measures of immediately editable space.
            PlayTick = 192 * 16,
            PlayTime = 0,
            InitialGearAttr = 6,
            AudioOriginTick = 0
        };
        EnsureEditorTickZeroTempoEvent(chart, 120.0);
        ApplyFixedMediaPaths(chart, template);
        var initialSourceName = template switch
        {
            ChartBundleTemplate.Tsc => $"{GetTscDifficultyStem(difficultyCode)}.tsc",
            ChartBundleTemplate.Bold => GetAresFileNameForTemplate(difficultyCode, ChartBundleTemplate.Bold),
            ChartBundleTemplate.Tsts => GetAresFileNameForTemplate(difficultyCode, ChartBundleTemplate.Tsts),
            _ => $"{difficultyCode}.tsc"
        };
        LoadChartObject(chart, initialSourceName, null);
        if (template == ChartBundleTemplate.Tsts)
            _chart!.Series = null;
        _loadedSourcePath = null;
        _editorDifficultySessionActive = true;
        _editorActiveDifficultyCode = difficultyCode;
        _editorDifficultyDiscoverySourcePath = null;
        StoreActiveEditorDifficulty();
        _editorMetaPanelOpen = true;
        MarkEditorDirty(auxiliaryChange: true);
        _statusMessage = $"Empty {GetEditorDifficultyName(difficultyCode)} chart created. Use META → MEDIA → MUSIC to choose audio.";
    }

    private static string? NormalizeEditorMetaValue(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Infer a missing Play End marker from the source music duration and playable
    /// content. An existing positive PlayTick is authored state and must remain
    /// authoritative, even when it intentionally ends before the music or before
    /// other chart events.
    /// </summary>
    private bool ReconcilePlayTickAndPlayTime()
    {
        var chart = _chart;
        var tempo = _tempo;
        if (chart is null || tempo is null || chart.PlayTick > 0 ||
            !double.IsFinite(chart.PlayTime) || chart.PlayTime <= 0.0)
            return false;

        var originTick = Math.Max(0, chart.AudioOriginTick);
        var originSeconds = tempo.TickToSeconds(originTick);
        var timeBasedTick = CalculatePlayTickForPlayTime(tempo, chart.PlayTime, originTick);
        var lastContentTick = CalculateLastPlayableTick(respectPlayTick: false);

        var contentExtendsPastPlayTime = lastContentTick > timeBasedTick;
        var targetTick = contentExtendsPastPlayTime ? lastContentTick : timeBasedTick;
        if (targetTick < 0)
            targetTick = timeBasedTick;

        var targetPlayTime = chart.PlayTime;
        if (contentExtendsPastPlayTime)
        {
            targetPlayTime = Math.Max(0.0, tempo.TickToSeconds(targetTick) - originSeconds);
        }

        var changed = chart.PlayTick != targetTick || Math.Abs(chart.PlayTime - targetPlayTime) > 0.001;
        if (!changed)
            return false;

        chart.PlayTick = Math.Clamp(targetTick, 0, int.MaxValue);
        chart.PlayTime = targetPlayTime;
        _lastPlayableTick = CalculateLastPlayableTick();
        _lastPlayableTickReached = false;
        return true;
    }

    private static int CalculatePlayTickForPlayTime(TempoMap tempo, double playTimeSeconds, int audioOriginTick = 0)
    {
        if (!double.IsFinite(playTimeSeconds) || playTimeSeconds <= 0.0)
            return 0;

        // PlayTime is the length of the music from its audio origin, not the
        // chart's absolute time from tick zero. Convert the actual end time back
        // through the tempo map so tempo changes between origin and end are used.
        var originSeconds = tempo.TickToSeconds(Math.Max(0, audioOriginTick));
        var tick = tempo.SecondsToTick(originSeconds + playTimeSeconds);
        if (!double.IsFinite(tick) || tick <= 0.0)
            return 0;
        // ARES stores play_time as a 32-bit float. Converting an exact tick back
        // from that rounded time can yield values such as 11712.000035; blindly
        // applying Ceiling changes the source play_tick by one and can alter loop
        // reconstruction. Snap tiny float-rounding error to the nearest tick,
        // while still rounding genuinely fractional durations upward.
        var nearestTick = Math.Round(tick, MidpointRounding.ToEven);
        var rounded = Math.Abs(tick - nearestTick) <= 1e-4
            ? nearestTick
            : Math.Ceiling(tick - 1e-9);
        return (int)Math.Clamp(rounded, 0.0, int.MaxValue);
    }

    public bool SwitchEditorDifficulty(string difficultyCode)
    {
        if (!_chartEditorMode || _chart is null)
            return false;

        var nextCode = GetEditorDifficultyCode(difficultyCode);
        var currentCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
        var preserveSeconds = Math.Max(0.0, _playSeconds);
        // Difficulty switching is an explicit action outside the input box, so any
        // unconfirmed metadata edit is discarded rather than applied to either chart.
        CancelEditorMetaField();
        if (string.Equals(nextCode, currentCode, StringComparison.OrdinalIgnoreCase))
        {
            _editorMetaPanelOpen = true;
            return true;
        }

        // Missing difficulties need explicit approval before a file is created.
        // HasEditorDifficultyChart also discovers and caches sibling charts that
        // were not loaded when the editor session started.
        if (!HasEditorDifficultyChart(nextCode))
        {
            _editorPendingCreateDifficultyCode = nextCode;
            _editorCreateDifficultyConfirmOpen = true;
            _editorMetaPanelOpen = true;
            _editorMetaExportExpanded = false;
            _editorElementDropdownOpen = false;
            _editorMetaScroll.Reset();
            _editorMetaScrollOffset = 0;
            return true;
        }

        // Selecting a committed-deleted difficulty again starts a fresh chart.
        // Simply remaining on the deleted tab does not silently recreate its file.
        if (_editorCommittedDeletedDifficultyCodes.Remove(nextCode))
            _editorDifficultyStates.Remove(nextCode);

        try
        {
            if (!_editorDifficultySessionActive)
            {
                _editorDifficultyStates.Clear();
                _editorDeletedDifficultyCodes.Clear();
                _editorCommittedDeletedDifficultyCodes.Clear();
                _editorDifficultySessionActive = true;
                _editorActiveDifficultyCode = currentCode;
                _editorSharedMusicBytes = _loadedMusicBytes;
                _editorSharedSongImportedAudio = _editorImportedSongAudio;
                _editorDifficultyDiscoverySourcePath = _loadedSourcePath;
                StoreActiveEditorDifficulty();
            }

            SyncSharedEditorMetadataToDifficultyStates();
            StoreActiveEditorDifficulty();
            var sharedMusic = _editorSharedMusicBytes ?? _loadedMusicBytes;

            if (!_editorDifficultyStates.TryGetValue(nextCode, out var nextState))
            {
                nextState = TryLoadSiblingEditorDifficulty(nextCode, sharedMusic)
                    ?? CreateBlankEditorDifficultyState(nextCode, _chart, sharedMusic);
                if (!_chart.HasPreviewRange && nextState.Chart.HasPreviewRange)
                {
                    _chart.PreviewStartMilliseconds = nextState.Chart.PreviewStartMilliseconds;
                    _chart.PreviewEndMilliseconds = nextState.Chart.PreviewEndMilliseconds;
                }
                CopySharedEditorMetadata(_chart, nextState.Chart);
                SyncSharedEditorMetadataToDifficultyStates();
                nextState.Chart.Difficulty = GetEditorDifficultyName(nextCode);
                if (sharedMusic is { Length: > 0 })
                    nextState.MusicBytes = sharedMusic;
                if (_editorSharedSongImportedAudio)
                    nextState.ImportedSongAudio = true;
                _editorDifficultyStates[nextCode] = nextState;
            }
            else
            {
                if (!_chart.HasPreviewRange && nextState.Chart.HasPreviewRange)
                {
                    _chart.PreviewStartMilliseconds = nextState.Chart.PreviewStartMilliseconds;
                    _chart.PreviewEndMilliseconds = nextState.Chart.PreviewEndMilliseconds;
                }
                CopySharedEditorMetadata(_chart, nextState.Chart);
                SyncSharedEditorMetadataToDifficultyStates();
                nextState.Chart.Difficulty = GetEditorDifficultyName(nextCode);
                if (sharedMusic is { Length: > 0 } && (nextState.MusicBytes is null || _editorSharedSongImportedAudio))
                    nextState.MusicBytes = sharedMusic;
                if (_editorSharedSongImportedAudio)
                    nextState.ImportedSongAudio = true;
            }

            _loadedSourcePath = nextState.SourcePath;
            _loadedFpkChartName = nextState.FpkChartName;
            _loadedAresHeaderTemplate = nextState.AresHeaderTemplate?.ToArray();
            // The preview-bank click is an override for the current chart only.
            // On difficulty changes, start from the incoming chart's own InitialGearAttr
            // and authored route instead of carrying the previous difficulty's bank.
            _editorPreviewStartLeftBank = null;
            _editorPreviewStartRightBank = null;
            _switchingEditorDifficulty = true;
            try
            {
                LoadChartObject(nextState.Chart, nextState.SourceName, sharedMusic ?? nextState.MusicBytes, preservePlayback: true);
            }
            finally
            {
                _switchingEditorDifficulty = false;
            }

            _loadedSourcePath = nextState.SourcePath;
            _loadedFpkChartName = nextState.FpkChartName;
            _loadedAresHeaderTemplate = nextState.AresHeaderTemplate?.ToArray();
            // Preserve absolute song time, not tick: every difficulty shares the
            // same audio timeline even when its tempo map differs. LoadChartObject
            // keeps the current audio instance running when the audio is unchanged.
            _playSeconds = preserveSeconds;
            _autoSoundSeconds = _playSeconds;
            // The incoming chart may have a different tempo map and different
            // SuperFlick route. Seed the editor preview from that chart's intended
            // gear state at the preserved song timestamp, rather than from either
            // the previous difficulty's manual override or the new chart's start gear.
            if (_chartEditorMode && _gear is not null && _tempo is not null)
            {
                var intendedTick = (int)Math.Clamp(
                    Math.Floor(_tempo.SecondsToTick(_playSeconds)), 0.0, int.MaxValue);
                var intendedState = _gear.AtTick(intendedTick, includeTickChanges: true);
                _editorPreviewGearState = intendedState.Copy();
                _gameplayState = intendedState.Copy();
                SyncEditorPreviewBankIndicators(intendedState);
                ResetEditorTimelineRouteHistory(_gear.Initial);
                RecordEditorTimelineRouteState(_playSeconds, intendedState);
            }
            _editorImportedSongAudio = nextState.ImportedSongAudio || _editorSharedSongImportedAudio;
            _editorSharedMusicBytes = nextState.MusicBytes ?? sharedMusic;
            _editorActiveDifficultyCode = nextCode;
            _editorDifficultySessionActive = true;
            _editorMetaPanelOpen = true;
            StoreActiveEditorDifficulty();
            _statusMessage = $"Switched to {GetEditorDifficultyName(nextCode)} difficulty.";
            return true;
        }
        catch (Exception ex)
        {
            _statusMessage = $"Could not switch difficulty: {ex.Message}";
            return false;
        }
    }

    private void CancelCreateEditorDifficulty()
    {
        _editorCreateDifficultyConfirmOpen = false;
        _editorPendingCreateDifficultyCode = null;
    }

    private void ConfirmCreateEditorDifficulty()
    {
        var code = _editorPendingCreateDifficultyCode;
        CancelCreateEditorDifficulty();
        if (_chart is null || string.IsNullOrWhiteSpace(code))
            return;

        code = GetEditorDifficultyCode(code);
        try
        {
            var sharedMusic = _editorSharedMusicBytes ?? _loadedMusicBytes;

            // The file may have been created by another tool while the popup was
            // open. Reuse it rather than overwrite it. This also restores a
            // difficulty whose deletion was only staged in the current session.
            EditorDifficultyState? existing = null;
            try
            {
                existing = TryLoadSiblingEditorDifficulty(code, sharedMusic);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                _statusMessage = $"Could not load {GetEditorDifficultyName(code)} difficulty: {ex.Message}";
                return;
            }

            if (existing is not null)
            {
                _editorDeletedDifficultyCodes.Remove(code);
                _editorCommittedDeletedDifficultyCodes.Remove(code);
                existing.HasSourceChart = true;
                _editorDifficultyStates[code] = existing;
                SwitchEditorDifficulty(code);
                return;
            }

            if (!_editorDifficultySessionActive)
            {
                _editorDifficultyStates.Clear();
                _editorDeletedDifficultyCodes.Clear();
                _editorCommittedDeletedDifficultyCodes.Clear();
                _editorDifficultySessionActive = true;
                _editorActiveDifficultyCode = GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
                _editorSharedMusicBytes = _loadedMusicBytes;
                _editorSharedSongImportedAudio = _editorImportedSongAudio;
                _editorDifficultyDiscoverySourcePath = _loadedSourcePath;
                StoreActiveEditorDifficulty();
                sharedMusic = _editorSharedMusicBytes ?? _loadedMusicBytes;
            }

            SyncSharedEditorMetadataToDifficultyStates();
            StoreActiveEditorDifficulty();
            var newState = CreateBlankEditorDifficultyState(code, _chart, sharedMusic);
            CopySharedEditorMetadata(_chart, newState.Chart);
            newState.Chart.Difficulty = GetEditorDifficultyName(code);
            if (sharedMusic is { Length: > 0 })
                newState.MusicBytes = sharedMusic;
            if (_editorSharedSongImportedAudio)
                newState.ImportedSongAudio = true;

            var target = newState.SourcePath;
            if (string.IsNullOrWhiteSpace(target))
                throw new InvalidOperationException("The new difficulty file path could not be determined. Save or export this chart first.");

            target = Path.GetFullPath(target);
            var sourceExtension = Path.GetExtension(StripEditorDisabledSuffix(_editorDifficultyDiscoverySourcePath ?? _loadedSourcePath ?? string.Empty));
            if (sourceExtension.Equals(".fpk", StringComparison.OrdinalIgnoreCase))
            {
                CreateBlankEditorDifficultyInFpk(target, code, newState);
            }
            else
            {
                // Do not replace a file that appeared after the initial existence
                // check. The sibling-load attempt above handles normal valid files;
                // this protects an unexpected/unreadable file from being lost.
                if (File.Exists(target) || File.Exists(target + ".disabled"))
                    throw new IOException($"A file for {GetEditorDifficultyName(code)} difficulty already exists.");

                var explicitlyDisabled = code == "xt"
                    ? !_editorExtraDifficultyEnabled
                    : _editorDisabledDifficultyCodes.Contains(code);
                var outputPath = explicitlyDisabled ? target + ".disabled" : target;
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? Directory.GetCurrentDirectory());
                if (Path.GetExtension(target).Equals(".tsc", StringComparison.OrdinalIgnoreCase))
                {
                    TscLoader.Save(outputPath, newState.Chart, newState.Chart.MusicPath,
                        includeJudgementWindows: _editorCustomJudgementWindowsEnabled,
                        writeSongJsonSidecar: false);
                }
                else if (Path.GetExtension(target).Equals(".ares", StringComparison.OrdinalIgnoreCase))
                {
                    AresWriter.Save(outputPath, newState.Chart, newState.AresHeaderTemplate);
                }
                else
                {
                    throw new InvalidOperationException($"Cannot create a chart file with extension '{Path.GetExtension(target)}'.");
                }

                newState.SourcePath = outputPath;
                newState.SourceName = Path.GetFileName(outputPath);
                newState.FpkChartName = null;
                newState.HasSourceChart = true;
            }

            _editorDeletedDifficultyCodes.Remove(code);
            _editorCommittedDeletedDifficultyCodes.Remove(code);
            _editorDifficultyStates[code] = newState;
            _statusMessage = $"Created empty {GetEditorDifficultyName(code)} difficulty file.";
            SwitchEditorDifficulty(code);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            _statusMessage = $"Could not create {GetEditorDifficultyName(code)} difficulty: {ex.Message}";
        }
    }

    private void CreateBlankEditorDifficultyInFpk(string packagePath, string code, EditorDifficultyState state)
    {
        var fullPackagePath = Path.GetFullPath(packagePath);
        if (!File.Exists(fullPackagePath))
            throw new FileNotFoundException("The source FPK bundle could not be found.", fullPackagePath);

        var package = GetOrLoadFpkPackage(fullPackagePath);
        var explicitlyDisabled = code == "xt"
            ? !_editorExtraDifficultyEnabled
            : _editorDisabledDifficultyCodes.Contains(code);
        var logicalName = $"pattern_{code}.ares" + (explicitlyDisabled ? ".disabled" : string.Empty);
        var existingNames = package.Entries.Select(entry => entry.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (existingNames.Contains(logicalName) || existingNames.Contains(StripEditorDisabledSuffix(logicalName)) ||
            existingNames.Contains(StripEditorDisabledSuffix(logicalName) + ".disabled"))
            throw new IOException($"A file for {GetEditorDifficultyName(code)} difficulty already exists in the FPK.");

        var entries = package.Entries
            .Select(entry => new FpkWriteEntry(entry.Name, package.Extract(entry)))
            .ToList();
        entries.Add(new FpkWriteEntry(logicalName, AresWriter.BuildBytes(state.Chart, state.AresHeaderTemplate)));

        var directory = Path.GetDirectoryName(fullPackagePath) ?? Directory.GetCurrentDirectory();
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(fullPackagePath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            FpkWriter.Save(temporaryPath, entries, package);
            File.Move(temporaryPath, fullPackagePath, overwrite: true);
            InvalidateFpkPackageCache(fullPackagePath);
            _loadedFpkPackage = null;
            _loadedFpkSongJsonBytes = null;
            _loadedFpkSongJsonLoaded = false;
            state.SourcePath = fullPackagePath;
            state.SourceName = logicalName;
            state.FpkChartName = logicalName;
            state.HasSourceChart = true;
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
            catch { /* best-effort cleanup of the temporary package */ }
        }
    }

    private EditorDifficultyState CaptureEditorDifficultyState(string code)
    {
        // Do not infer a source file from an in-memory chart alone; the state is
        // considered supplied only when it already knows it has a backing file.
        var hasSourceChart = !_editorDeletedDifficultyCodes.Contains(code) &&
            !_editorCommittedDeletedDifficultyCodes.Contains(code) &&
            (_editorDifficultyStates.TryGetValue(code, out var existing)
                ? existing.HasSourceChart
                : !string.IsNullOrWhiteSpace(_loadedSourcePath) && File.Exists(_loadedSourcePath));
        return new EditorDifficultyState
        {
            Chart = _chart ?? throw new InvalidOperationException("No active chart."),
            SourcePath = _loadedSourcePath,
            SourceName = _sourceName ?? $"{code}.tsc",
            FpkChartName = _loadedFpkChartName,
            MusicBytes = _loadedMusicBytes ?? _editorSharedMusicBytes,
            ImportedSongAudio = _editorImportedSongAudio || _editorSharedSongImportedAudio,
            HasSourceChart = hasSourceChart,
            AresHeaderTemplate = _loadedAresHeaderTemplate?.ToArray()
        };
    }

    private void StoreActiveEditorDifficulty()
    {
        if (!_editorDifficultySessionActive || _chart is null)
            return;
        var code = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
        if (_editorCommittedDeletedDifficultyCodes.Contains(code))
            return;
        _editorActiveDifficultyCode = code;
        _editorDifficultyStates[code] = CaptureEditorDifficultyState(code);
    }

    private void SyncSharedEditorMetadataToDifficultyStates()
    {
        if (_chart is null || !_editorDifficultySessionActive)
            return;
        foreach (var state in _editorDifficultyStates.Values)
        {
            CopySharedEditorMetadata(_chart, state.Chart);
            if (_editorSharedMusicBytes is { Length: > 0 })
                state.MusicBytes = _editorSharedMusicBytes;
            if (_editorSharedSongImportedAudio)
                state.ImportedSongAudio = true;
        }
    }

    private static void CopySharedEditorMetadata(AresChart from, AresChart to)
    {
        to.Name = from.Name;
        to.Artist = from.Artist;
        to.Series = from.Series;
        to.Mapper = from.Mapper;
        to.Description = from.Description;
        to.Element = from.Element;
        to.Version = from.Version;
        to.ScPasscode = from.ScPasscode;
        to.MetadataBpm = from.MetadataBpm;
        to.MusicPath = from.MusicPath;
        to.PreviewPath = from.PreviewPath;
        // Preview timing is song-wide. Copy nulls as well so undoing or clearing
        // the range cannot leave stale values on another difficulty. When loading
        // a session, an existing sibling range is adopted before this copy runs.
        to.PreviewStartMilliseconds = from.PreviewStartMilliseconds;
        to.PreviewEndMilliseconds = from.PreviewEndMilliseconds;
        to.AlbumPath = from.AlbumPath;
        to.AlbumBigPath = from.AlbumBigPath;
        // Tempo, measure layout, play range, starting gear, and audio-origin tick
        // belong to an individual difficulty. Do not overwrite them while copying
        // song-wide metadata between cached difficulty charts.
    }

    private static void EnsureEditorTickZeroTempoEvent(AresChart chart, double? bpm = null)
    {
        var existing = chart.Tracks.SelectMany(track => track.Events)
            .FirstOrDefault(ev => ev.RawType == 3 && ev.Tick == 0);
        if (existing is not null)
        {
            if (!chart.Events.Contains(existing)) chart.Events.Add(existing);
            if (!chart.TempoEvents.Any(ev => ev.Tick == 0)) chart.TempoEvents.Add((0, existing.Value));
            return;
        }

        var tempo = bpm is > 0 && double.IsFinite(bpm.Value) && bpm.Value <= float.MaxValue
            ? bpm.Value
            : chart.InitialTempo;
        var track = chart.Tracks.FirstOrDefault(t => t.TrackIndex == 0);
        if (track is null)
        {
            track = new ChartTrack { TrackIndex = 0 };
            chart.Tracks.Add(track);
        }
        var eventIndex = track.Events.Count == 0 ? 0 : track.Events.Max(ev => ev.EventIndex) + 1;
        var tempoEvent = new ChartEvent
        {
            Tick = 0, Track = track.TrackIndex, RawType = 3, TypeIndex = -1,
            EventIndex = eventIndex, Kind = "Tempo", Value = (float)tempo
        };
        track.Events.Add(tempoEvent);
        chart.Events.Add(tempoEvent);
        chart.TempoEvents.Add((0, tempo));
    }

    private string? GetNewEditorDifficultySourcePath(string code)
    {
        var sourcePath = _editorDifficultyDiscoverySourcePath ?? _loadedSourcePath;
        if (string.IsNullOrWhiteSpace(sourcePath))
            return null;

        var logicalPath = StripEditorDisabledSuffix(sourcePath);
        var extension = Path.GetExtension(logicalPath);
        if (extension.Equals(".fpk", StringComparison.OrdinalIgnoreCase))
            return Path.GetFullPath(sourcePath);

        var directory = Path.GetDirectoryName(logicalPath);
        if (string.IsNullOrWhiteSpace(directory))
            return null;

        if (extension.Equals(".tsc", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(directory, GetTscDifficultyStem(code) + ".tsc");

        if (extension.Equals(".ares", StringComparison.OrdinalIgnoreCase))
        {
            var fileName = _editorBundleTemplate == ChartBundleTemplate.Tsts &&
                           string.Equals(Path.GetFileName(directory), "charts", StringComparison.OrdinalIgnoreCase)
                ? GetTstsBundleChartFileName(code)
                : GetAresFileNameForTemplate(code, _editorBundleTemplate);
            return Path.Combine(directory, fileName);
        }

        return null;
    }

    private EditorDifficultyState CreateBlankEditorDifficultyState(string code, AresChart basis, byte[]? sharedMusic)
    {
        var chart = new AresChart
        {
            Name = basis.Name ?? "Untitled Song",
            Artist = basis.Artist,
            Series = basis.Series,
            Difficulty = GetEditorDifficultyName(code),
            Level = null,
            MusicPath = basis.MusicPath,
            PreviewPath = basis.PreviewPath,
            PreviewStartMilliseconds = basis.PreviewStartMilliseconds,
            PreviewEndMilliseconds = basis.PreviewEndMilliseconds,
            AlbumPath = basis.AlbumPath,
            AlbumBigPath = basis.AlbumBigPath,
            TicksPerMeasure = basis.TicksPerMeasure,
            MetadataBpm = basis.MetadataBpm,
            InitialTempo = basis.InitialTempo,
            RawMagic = basis.RawMagic,
            AresTrackCount = basis.AresTrackCount,
            AresHeaderTemplate = basis.AresHeaderTemplate?.ToArray(),
            PlayTick = basis.PlayTick,
            PlayTime = basis.PlayTime,
            InitialGearAttr = basis.InitialGearAttr,
            AudioOriginTick = basis.AudioOriginTick
        };
        chart.InstrumentNames.AddRange(basis.InstrumentNames);
        chart.InstrumentNameHuffmanFrequencies.AddRange(basis.InstrumentNameHuffmanFrequencies);
        chart.InstrumentNameReferences.AddRange(basis.InstrumentNameReferences);
        chart.Instruments.AddRange(basis.Instruments);
        ApplyBundleMetadataToChart(chart, code);
        EnsureEditorTickZeroTempoEvent(chart, _tempo?.BpmAt(0) ?? basis.InitialTempo);
        return new EditorDifficultyState
        {
            Chart = chart,
            SourcePath = GetNewEditorDifficultySourcePath(code),
            SourceName = _editorBundleTemplate switch
            {
                ChartBundleTemplate.Bold => GetAresFileNameForTemplate(code, ChartBundleTemplate.Bold),
                ChartBundleTemplate.Tsts => GetAresFileNameForTemplate(code, ChartBundleTemplate.Tsts),
                _ => $"{GetTscDifficultyStem(code)}.tsc"
            },
            FpkChartName = null,
            MusicBytes = sharedMusic,
            ImportedSongAudio = _editorSharedSongImportedAudio
        };
    }

    private EditorDifficultyState? TryLoadSiblingEditorDifficulty(string code, byte[]? sharedMusic)
    {
        var sourcePath = _editorDifficultyDiscoverySourcePath;
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            return null;

        var logicalSourcePath = StripEditorDisabledSuffix(sourcePath);
        var extension = Path.GetExtension(logicalSourcePath);
        if (string.Equals(extension, ".fpk", StringComparison.OrdinalIgnoreCase))
        {
            using var loadTiming = new LoadTimingScope($"editor_sibling_fpk_{code}");
            var package = _loadedFpkPackage ?? GetOrLoadFpkPackage(sourcePath);
            var targetNames = code == "xt"
                ? new[] { "pattern_xt.ares", "pattern_sc.ares", "pattern_xt.ares.disabled", "pattern_sc.ares.disabled" }
                : new[] { $"pattern_{code}.ares", $"pattern_{code}.ares.disabled" };
            var entry = package.Entries.FirstOrDefault(e =>
                targetNames.Contains(Path.GetFileName(e.Name), StringComparer.OrdinalIgnoreCase));
            if (entry is null)
                return null;
            var bytes = package.Extract(entry);
            var music = package.FindMusic();
            AresChart chart;
            using (new LoadTimingScope($"ares_sibling_parse_{code}"))
                chart = AresLoader.LoadBytes(bytes);
            ApplyBundleMetadataToChart(chart, code);
            var songJsonBytes = ReferenceEquals(package, _loadedFpkPackage) && _loadedFpkSongJsonLoaded
                ? _loadedFpkSongJsonBytes
                : GetFpkSongJsonBytes(package);
            ApplyBundleJsonMetadataToChart(chart, bytes, code, songJsonBytes);
            return new EditorDifficultyState
            {
                Chart = chart,
                SourcePath = sourcePath,
                SourceName = entry.Name,
                HasSourceChart = true,
                FpkChartName = entry.Name,
                MusicBytes = sharedMusic is { Length: > 0 }
                    ? sharedMusic
                    : music is null ? null : package.Extract(music),
                ImportedSongAudio = _editorSharedSongImportedAudio,
                AresHeaderTemplate = bytes.Length >= 28 && bytes.AsSpan(0, 4).SequenceEqual("ARES"u8) ? bytes.AsSpan(0, 28).ToArray() : null
            };
        }

        if (string.Equals(extension, ".tsc", StringComparison.OrdinalIgnoreCase))
        {
            var siblingPath = FindRelatedEditorChartFile(logicalSourcePath, GetTscSiblingFileNames(code));
            if (siblingPath is null)
                return null;
            var chart = TscLoader.Load(siblingPath);
            ApplyFixedMediaPaths(chart, ChartBundleTemplate.Tsc);
            var assetDirectory = GetSongAssetDirectoryForChartPath(siblingPath);
            byte[]? musicBytes = sharedMusic is { Length: > 0 } ? sharedMusic : null;
            var candidate = Path.Combine(assetDirectory, "music.opus");
            if (musicBytes is null && File.Exists(candidate)) musicBytes = File.ReadAllBytes(candidate);
            return new EditorDifficultyState
            {
                Chart = chart, SourcePath = siblingPath, SourceName = Path.GetFileName(siblingPath), HasSourceChart = true,
                MusicBytes = musicBytes, ImportedSongAudio = _editorSharedSongImportedAudio
            };
        }

        if (string.Equals(extension, ".ares", StringComparison.OrdinalIgnoreCase))
        {
            var candidateNames = GetAresSiblingFileNames(code, logicalSourcePath, _editorBundleTemplate);
            var siblingPath = FindRelatedEditorChartFile(logicalSourcePath, candidateNames);
            if (siblingPath is null)
                return null;
            var bytes = File.ReadAllBytes(siblingPath);
            var chart = AresLoader.LoadBytes(bytes);
            var assetDirectory = GetSongAssetDirectoryForChartPath(siblingPath);
            var hasSongJson = File.Exists(Path.Combine(assetDirectory, "song.json"));
            if (hasSongJson)
                TscLoader.ApplySongJsonMetadata(chart, siblingPath);
            ApplyFixedMediaPaths(chart, _editorBundleTemplate);
            byte[]? musicBytes = sharedMusic is { Length: > 0 } ? sharedMusic : null;
            var musicName = _editorBundleTemplate == ChartBundleTemplate.Tsts ? "song.opus" : "music.opus";
            var musicPath = Path.Combine(assetDirectory, musicName);
            if (musicBytes is null && File.Exists(musicPath)) musicBytes = File.ReadAllBytes(musicPath);
            return new EditorDifficultyState
            {
                Chart = chart, SourcePath = siblingPath, SourceName = Path.GetFileName(siblingPath), HasSourceChart = true,
                MusicBytes = musicBytes, ImportedSongAudio = _editorSharedSongImportedAudio,
                AresHeaderTemplate = bytes.Length >= 28 && bytes.AsSpan(0, 4).SequenceEqual("ARES"u8) ? bytes.AsSpan(0, 28).ToArray() : null
            };
        }

        return null;
    }

    private void InitializeEditorDifficultySession()
    {
        var initializedChart = _chart;
        if (!_chartEditorMode || initializedChart is null)
            return;

        using var loadTiming = new LoadTimingScope("editor_difficulty_session_total");
        var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(initializedChart.Difficulty, _sourceName);
        var extraDifficultyHasDisabledFile = HasDisabledExtraDifficultySibling(
            _loadedSourcePath ?? _editorDifficultyDiscoverySourcePath, _editorBundleTemplate, _loadedFpkPackage);
        // A .disabled chart file is authoritative over stale enabled metadata.
        // The user can still re-enable it explicitly from the Info button.
        _editorExtraDifficultyEnabled = extraDifficultyHasDisabledFile
            ? false
            : _editorExtraDifficultyEnabledFromMetadata ?? true;
        _editorExtraDifficultyEnabledFromMetadata = null;
        _editorElementDropdownOpen = false;
        _editorProblemsScroll.Reset();
        _editorProblemsScrollOffset = 0;
        _editorDiagnosticsDirty = true;
        _editorDifficultyStates.Clear();
        _editorDeletedDifficultyCodes.Clear();
        _editorCommittedDeletedDifficultyCodes.Clear();
        _editorDisabledDifficultyCodes.Clear();
        _editorDifficultySessionActive = true;
        _editorActiveDifficultyCode = activeCode;
        _editorSharedMusicBytes = _loadedMusicBytes;
        _editorSharedSongImportedAudio = _editorImportedSongAudio;
        _editorDifficultyDiscoverySourcePath = _loadedSourcePath;
        StoreActiveEditorDifficulty();
        if (activeCode != "xt" && IsEditorDifficultySourceDisabled(_loadedSourcePath, _loadedFpkChartName, _sourceName))
            _editorDisabledDifficultyCodes.Add(activeCode);

        // Parse every sibling chart now while opening the source. Difficulty
        // buttons then switch only the in-memory chart state rather than doing
        // disk/FPK reads at the moment the user clicks a different difficulty.
        var sharedMusic = _editorSharedMusicBytes;
        foreach (var code in EditorDifficultyCodes)
        {
            if (string.Equals(code, activeCode, StringComparison.OrdinalIgnoreCase))
                continue;

            EditorDifficultyState? state;
            try
            {
                using var siblingTiming = new LoadTimingScope($"editor_difficulty_prepare_{code}");
                state = TryLoadSiblingEditorDifficulty(code, sharedMusic);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                state = null;
                _statusMessage = $"Could not preload {GetEditorDifficultyName(code)}: {ex.Message}";
            }
            if (state is null)
                continue;

            if (code != "xt" && IsEditorDifficultySourceDisabled(state.SourcePath, state.FpkChartName, state.SourceName))
                _editorDisabledDifficultyCodes.Add(code);

            // If the selected difficulty predates preview-range metadata, adopt
            // the first valid range found in a sibling before treating it as the
            // song-wide value shared by every loaded difficulty.
            if (!initializedChart.HasPreviewRange && state.Chart.HasPreviewRange)
            {
                initializedChart.PreviewStartMilliseconds = state.Chart.PreviewStartMilliseconds;
                initializedChart.PreviewEndMilliseconds = state.Chart.PreviewEndMilliseconds;
            }
            CopySharedEditorMetadata(initializedChart, state.Chart);
            state.Chart.Difficulty = GetEditorDifficultyName(code);
            // PlayTick is authored independently of PlayTime; preserve each
            // difficulty's stored endpoint while keeping its track-16 marker aligned.
            AresLoader.SynchronizePlayTickMarker(state.Chart);
            EnsureEditorTickZeroTempoEvent(state.Chart, state.Chart.InitialTempo);
            MaterializeReconstructedEditorNotes(state.Chart);
            if (sharedMusic is { Length: > 0 })
                state.MusicBytes = sharedMusic;
            state.ImportedSongAudio = _editorSharedSongImportedAudio || state.ImportedSongAudio;
            _editorDifficultyStates[code] = state;
        }

        // A range may have been discovered in a later sibling. Propagate the
        // adopted value back to every earlier state as well.
        SyncSharedEditorMetadataToDifficultyStates();
        StoreActiveEditorDifficulty();

        // LoadChartObject establishes the initial chart baseline before sibling
        // discovery. Session initialization can subsequently adopt shared
        // song-wide metadata (for example, a preview range) from a sibling.
        // Treat that load-time reconciliation as part of the opened state, not
        // as a user edit that becomes dirty on the first difficulty switch.
        if (CaptureEditorChartSnapshot() is { } initializedBaseline)
            _editorSavedChartBaselines[initializedChart] = initializedBaseline;
        RefreshEditorDirtyState();
    }

    private static bool IsEditorDifficultySourceDisabled(params string?[] paths)
        => paths.Any(path => !string.IsNullOrWhiteSpace(path) &&
            path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase));

    public void SetEditorAlbumArt(string field, byte[] assetBytes, string importedFilePath)
    {
        ArgumentNullException.ThrowIfNull(assetBytes);
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("Open Chart Editor before choosing album art.");
        if (assetBytes.Length == 0)
            throw new InvalidDataException("The selected album asset is empty.");

        InvalidateEditorMediaAssetCaches();
        if (string.Equals(field, "album_big", StringComparison.OrdinalIgnoreCase))
        {
            if (_editorBundleTemplate == ChartBundleTemplate.Tsts)
                throw new InvalidOperationException("TSTS supports only one cover image.");
            _editorSharedAlbumBigBytes = assetBytes.ToArray();
        }
        else if (string.Equals(field, "album", StringComparison.OrdinalIgnoreCase))
        {
            _editorSharedAlbumBytes = assetBytes.ToArray();
            if (_editorBundleTemplate == ChartBundleTemplate.Tsc)
                _chart.AlbumPath = GetTscAlbumAssetFileName(assetBytes);
        }
        else
        {
            throw new ArgumentOutOfRangeException(nameof(field), field, "Expected album or album_big.");
        }

        ApplyFixedMediaPaths(_chart, _editorBundleTemplate);
        SyncSharedEditorMetadataToDifficultyStates();
        StoreActiveEditorDifficulty();
        MarkEditorDirty(auxiliaryChange: true);
        _statusMessage = $"Set {field.Replace('_', ' ')} from {Path.GetFileName(importedFilePath)}.";
    }

    public void SetEditorSongVideo(byte[] videoBytes, string importedFilePath, string outputExtension)
    {
        ArgumentNullException.ThrowIfNull(videoBytes);
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("Open Chart Editor before importing a background video.");

        var normalizedExtension = NormalizeSongBackgroundVideoExtension(outputExtension);
        var isValidContainer = normalizedExtension == ".webm"
            ? videoBytes.Length >= 4 && videoBytes.AsSpan(0, 4).SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 })
            : videoBytes.Length >= 12 && Encoding.ASCII.GetString(videoBytes, 4, 4) == "ftyp";
        if (!isValidContainer)
            throw new InvalidDataException($"The converted background video is not a valid {normalizedExtension.TrimStart('.').ToUpperInvariant()} container.");

        _editorSharedVideoBytes = videoBytes.ToArray();
        _editorSharedVideoExtension = normalizedExtension;
        _editorSharedVideoRemoved = false;
        CloseEditorBackgroundVideoImportSettings();
        InvalidateSongBackgroundVideoPathCache();
        InvalidateEditorMediaAssetCaches();
        SyncSharedEditorMetadataToDifficultyStates();
        StoreActiveEditorDifficulty();
        MarkEditorDirty(auxiliaryChange: true);
        _statusMessage = $"Set background video from {Path.GetFileName(importedFilePath)}.";
    }

    public void RemoveEditorSongVideo()
    {
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("Open Chart Editor before removing a background video.");
        if (!HasEditorMediaResource("video"))
        {
            _statusMessage = "No background video is attached to this song.";
            return;
        }

        StopEditorVisualizerPreviewPlayback();
        _editorSharedVideoBytes = null;
        _editorSharedVideoExtension = ".webm";
        _editorSharedVideoRemoved = true;
        _skin.GameConfig.PreviewVideoVisualizerUseBackgroundVideo = false;
        SaveEditorPreviewVideoVisualizerSettings();
        DeleteSongBackgroundVideoTemporaryFile();
        InvalidateSongBackgroundVideoPathCache();
        InvalidateEditorMediaAssetCaches();
        SyncSharedEditorMetadataToDifficultyStates();
        StoreActiveEditorDifficulty();
        MarkEditorDirty(auxiliaryChange: true);
        _statusMessage = "Removed the song background video. Save the chart to keep this change.";
    }

    private void WriteImportedSongVideo(string directory)
    {
        if (_editorSharedVideoRemoved)
        {
            foreach (var oldName in SongBackgroundVideoAssetNames)
            {
                var oldPath = Path.Combine(directory, oldName);
                if (File.Exists(oldPath)) File.Delete(oldPath);
            }
            return;
        }
        if (_editorSharedVideoBytes is not { Length: > 0 } videoBytes)
            return;
        Directory.CreateDirectory(directory);
        var targetName = GetEditorSharedVideoAssetName();
        foreach (var oldName in SongBackgroundVideoAssetNames)
        {
            if (string.Equals(oldName, targetName, StringComparison.OrdinalIgnoreCase))
                continue;
            var oldPath = Path.Combine(directory, oldName);
            if (File.Exists(oldPath)) File.Delete(oldPath);
        }
        File.WriteAllBytes(Path.Combine(directory, targetName), videoBytes);
    }

    private static string NormalizeSongBackgroundVideoExtension(string? extension)
        => string.Equals(extension, ".mp4", StringComparison.OrdinalIgnoreCase) ? ".mp4" : ".webm";

    private string GetEditorSharedVideoAssetName()
        => "video" + NormalizeSongBackgroundVideoExtension(_editorSharedVideoExtension);

    private static string? FindSongBackgroundVideoAssetPath(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return null;
        foreach (var assetName in SongBackgroundVideoAssetNames)
        {
            var candidate = Path.Combine(directory, assetName);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        return null;
    }

    private void InvalidateSongBackgroundVideoPathCache()
    {
        _songBackgroundVideoPathCacheValid = false;
        _songBackgroundVideoPathCacheSource = null;
        _songBackgroundVideoPathCacheResult = null;
    }

    private string GetSongBackgroundVideoTemporaryPath(byte[] bytes, string? extension = null)
    {
        var normalizedExtension = NormalizeSongBackgroundVideoExtension(extension);
        if (ReferenceEquals(_songBackgroundVideoTemporaryBytes, bytes) &&
            string.Equals(_songBackgroundVideoTemporaryExtension, normalizedExtension, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(_songBackgroundVideoTemporaryPath) &&
            File.Exists(_songBackgroundVideoTemporaryPath))
            return _songBackgroundVideoTemporaryPath;

        DeleteSongBackgroundVideoTemporaryFile();
        var path = Path.Combine(Path.GetTempPath(), $"TSC-song-background-{Guid.NewGuid():N}{normalizedExtension}");
        File.WriteAllBytes(path, bytes);
        _songBackgroundVideoTemporaryPath = path;
        _songBackgroundVideoTemporaryBytes = bytes;
        _songBackgroundVideoTemporaryExtension = normalizedExtension;
        _songBackgroundVideoTemporaryPaths.Add(path);
        return path;
    }

    private void DeleteSongBackgroundVideoTemporaryFile()
    {
        var path = _songBackgroundVideoTemporaryPath;
        _songBackgroundVideoTemporaryPath = null;
        _songBackgroundVideoTemporaryBytes = null;
        _songBackgroundVideoTemporaryExtension = null;
        if (!string.IsNullOrWhiteSpace(path))
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
                _songBackgroundVideoTemporaryPaths.Remove(path);
            }
            catch { /* best-effort cleanup after decoder release */ }
        }
    }

    private string? ResolveSongBackgroundVideoPath()
    {
        if (_editorSharedVideoRemoved)
            return null;
        if (_editorSharedVideoBytes is { Length: > 0 } importedBytes)
            return GetSongBackgroundVideoTemporaryPath(importedBytes, _editorSharedVideoExtension);

        var sourceKey = $"{_loadedSourcePath ?? string.Empty}\n{_tstsWorkingDirectory ?? string.Empty}";
        if (_songBackgroundVideoPathCacheValid &&
            string.Equals(_songBackgroundVideoPathCacheSource, sourceKey, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(_songBackgroundVideoPathCacheResult) &&
            File.Exists(_songBackgroundVideoPathCacheResult))
            return _songBackgroundVideoPathCacheResult;

        string? result = FindSongBackgroundVideoAssetPath(_tstsWorkingDirectory);

        if (result is null && _loadedFpkPackage is not null)
        {
            var videoEntry = _loadedFpkPackage.Entries.FirstOrDefault(entry =>
                SongBackgroundVideoAssetNames.Contains(Path.GetFileName(entry.Name), StringComparer.OrdinalIgnoreCase));
            if (videoEntry is not null)
            {
                try { result = GetSongBackgroundVideoTemporaryPath(_loadedFpkPackage.Extract(videoEntry), Path.GetExtension(videoEntry.Name)); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    TSC.Program.LogRuntime("SONG_BACKGROUND_VIDEO_FPK_EXTRACT_FAILED error=" + ex.Message);
                }
            }
        }

        if (result is null && !string.IsNullOrWhiteSpace(_loadedSourcePath))
        {
            var extension = Path.GetExtension(_loadedSourcePath);
            if (string.Equals(extension, ".fpk", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var package = _loadedFpkPackage ?? GetOrLoadFpkPackage(_loadedSourcePath);
                    var videoEntry = package.Entries.FirstOrDefault(entry =>
                        SongBackgroundVideoAssetNames.Contains(Path.GetFileName(entry.Name), StringComparer.OrdinalIgnoreCase));
                    if (videoEntry is not null)
                        result = GetSongBackgroundVideoTemporaryPath(package.Extract(videoEntry), Path.GetExtension(videoEntry.Name));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    TSC.Program.LogRuntime("SONG_BACKGROUND_VIDEO_FPK_LOAD_FAILED error=" + ex.Message);
                }
            }
            else
            {
                try
                {
                    var sourceDirectory = GetSongAssetDirectoryForChartPath(_loadedSourcePath);
                    result = FindSongBackgroundVideoAssetPath(sourceDirectory);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    // A chart without a conventional media directory simply has no song video.
                }
            }
        }

        _songBackgroundVideoPathCacheSource = sourceKey;
        _songBackgroundVideoPathCacheResult = result;
        _songBackgroundVideoPathCacheValid = true;
        return result;
    }

    private static void WriteImportedTstsCover(byte[] imageBytes, string outputPath)
    {
        var sourceExtension = Path.GetExtension(GetTscAlbumAssetFileName(imageBytes));
        var temporaryPath = Path.Combine(Path.GetTempPath(), $"tsc_cover_{Guid.NewGuid():N}{sourceExtension}");
        try
        {
            File.WriteAllBytes(temporaryPath, imageBytes);
            CopyOrConvertTstsCover(temporaryPath, outputPath);
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch { /* best-effort temporary cleanup */ }
        }
    }

    private void WriteImportedArtworkForTemplate(string directory, ChartBundleTemplate template)
    {
        if (_editorSharedAlbumBytes is { Length: > 0 })
        {
            var fileName = template switch
            {
                ChartBundleTemplate.Tsts => "cover.webp",
                ChartBundleTemplate.Tsc => GetTscAlbumAssetFileName(_editorSharedAlbumBytes),
                _ => "album"
            };
            var destination = Path.Combine(directory, fileName);
            if (template == ChartBundleTemplate.Tsts)
                WriteImportedTstsCover(_editorSharedAlbumBytes, destination);
            else
                File.WriteAllBytes(destination, _editorSharedAlbumBytes);

            if (template == ChartBundleTemplate.Tsc)
            {
                // Do not leave a previous-format cover beside the new one. The
                // loader searches the conventional names and could otherwise pick
                // a stale album.png before the newly imported album.jpg.
                foreach (var oldName in TscRegularAlbumAssetNames)
                {
                    if (string.Equals(oldName, fileName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var oldPath = Path.Combine(directory, oldName);
                    if (File.Exists(oldPath))
                        File.Delete(oldPath);
                }
            }
        }
        if (_editorSharedAlbumBigBytes is { Length: > 0 } && template != ChartBundleTemplate.Tsts)
        {
            var fileName = template == ChartBundleTemplate.Tsc ? "album_big.png" : "album_big";
            File.WriteAllBytes(Path.Combine(directory, fileName), _editorSharedAlbumBigBytes);
        }
        WriteImportedSongVideo(directory);
    }

    public void SetEditorSongAudio(byte[] opusBytes, string importedFilePath, byte[]? originalSourceBytes = null)
    {
        ArgumentNullException.ThrowIfNull(opusBytes);
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("Open Chart Editor before importing song audio.");
        if (opusBytes.Length == 0)
            throw new InvalidDataException("The converted Opus file is empty.");

        // Decode first so invalid output does not replace the current chart audio.
        InvalidateEditorMediaAssetCaches();
        DisposeEditorPreviewSelectionPlayer();
        _audio.LoadOpus(opusBytes);
        _audio.PrepareInitialPlayback(retainPcmForSeeking: true);
        _audioLoadFailed = false;
        _loadedMusicBytes = opusBytes.ToArray();
        _editorOriginalMusicOpusBytes = opusBytes.ToArray();
        var hasOriginalSourceFileBytes = originalSourceBytes is { Length: > 0 };
        _editorOriginalMusicSourceBytes = hasOriginalSourceFileBytes
            ? originalSourceBytes!.ToArray()
            : opusBytes.ToArray();
        _editorOriginalMusicSourceExtension = hasOriginalSourceFileBytes
            ? NormalizeEditorAudioSourceExtension(importedFilePath)
            : ".opus";
        _editorMusicVolumePercent = 100;
        _editorMusicVolumePendingPercent = 100;
        _editorMusicVolumeSliderDragging = false;
        ApplyEditorMusicPlaybackVolume();
        _editorImportedSongAudio = true;
        ApplyFixedMediaPaths(_chart, _editorBundleTemplate);
        _editorSharedMusicBytes = opusBytes.ToArray();
        _editorSharedSongImportedAudio = true;

        // Importing a replacement song establishes its real duration. Calculate
        // the chart endpoint from that duration and this difficulty's tempo map,
        // including the offset where playback actually starts.
        var audioDurationSeconds = double.IsFinite(_audio.DurationSeconds)
            ? Math.Max(0.0, _audio.DurationSeconds)
            : 0.0;
        _chart.PlayTime = audioDurationSeconds;
        _tempo = new TempoMap(_chart);
        _chart.PlayTick = CalculatePlayTickForPlayTime(_tempo, _chart.PlayTime, _chart.AudioOriginTick);
        ReconcilePlayTickAndPlayTime();
        AresLoader.SynchronizePlayTickMarker(_chart);

        // Music is shared across difficulties, but each difficulty has its own
        // tempo map and audio-origin tick, so calculate each endpoint separately.
        foreach (var state in _editorDifficultyStates.Values)
        {
            if (ReferenceEquals(state.Chart, _chart))
                continue;
            state.Chart.PlayTime = audioDurationSeconds;
            var stateTempo = new TempoMap(state.Chart);
            state.Chart.PlayTick = CalculatePlayTickForPlayTime(
                stateTempo, state.Chart.PlayTime, state.Chart.AudioOriginTick);
            AresLoader.SynchronizePlayTickMarker(state.Chart);
        }

        _lastPlayableTick = CalculateLastPlayableTick();
        _lastPlayableTickReached = false;
        SyncSharedEditorMetadataToDifficultyStates();
        foreach (var state in _editorDifficultyStates.Values)
        {
            state.MusicBytes = _editorSharedMusicBytes.ToArray();
            state.ImportedSongAudio = true;
        }
        StoreActiveEditorDifficulty();
        MarkEditorDirty(auxiliaryChange: true);
        _playSeconds = 0;
        _playing = false;
        _playbackStartPending = false;
        _audioResyncPending = true;
        _audioStartedForCurrentRun = false;
        _statusMessage = $"Imported {Path.GetFileName(importedFilePath)} and converted it to Opus ({_chart.PlayTime:0.###} s; Play End tick {_chart.PlayTick}).";
    }

    private bool IsEditorCustomJudgementWindowsEnabled(string? difficultyCode)
        => _editorCustomJudgementWindowEnabledDifficulties.Contains(GetEditorDifficultyCode(difficultyCode));

    private void LoadEditorJudgementWindowEnablementFromSongJson(string songJsonPath, string? activeDifficultyCode)
    {
        _editorCustomJudgementWindowEnabledDifficulties.Clear();
        if (!File.Exists(songJsonPath)) return;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(songJsonPath));
            ApplyEditorJudgementWindowEnablementFromJson(document.RootElement, activeDifficultyCode);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _editorCustomJudgementWindowEnabledDifficulties.Clear();
        }
    }

    private void ApplyEditorJudgementWindowEnablementFromJson(JsonElement root, string? activeDifficultyCode)
    {
        _editorCustomJudgementWindowEnabledDifficulties.Clear();
        if (root.ValueKind != JsonValueKind.Object) return;
        if (!root.TryGetProperty("judgment_windows_ms", out var windows) || windows.ValueKind != JsonValueKind.Object)
        {
            if (!root.TryGetProperty("judgement_windows_ms", out windows) || windows.ValueKind != JsonValueKind.Object)
                return;
        }

        var foundDifficultyKeys = false;
        foreach (var property in windows.EnumerateObject())
        {
            if (!TryParseBundleDifficultyCode(property.Name, out var code))
                continue;
            foundDifficultyKeys = true;
            if (property.Value.ValueKind == JsonValueKind.Object)
                _editorCustomJudgementWindowEnabledDifficulties.Add(code);
        }

        // Older song.json files stored one flat object. Treat it as enabled only
        // for the difficulty currently being opened; never fan it out to all five.
        if (!foundDifficultyKeys && activeDifficultyCode is not null &&
            (windows.TryGetProperty("perfect_plus", out _) || windows.TryGetProperty("perfect", out _) || windows.TryGetProperty("good", out _)))
            _editorCustomJudgementWindowEnabledDifficulties.Add(GetEditorDifficultyCode(activeDifficultyCode));
    }

    private void LoadEditorExtraDifficultyStateFromSongJson(string songJsonPath)
    {
        _editorExtraDifficultyEnabledFromMetadata = null;
        if (!File.Exists(songJsonPath)) return;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(songJsonPath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            if (root.TryGetProperty("extra_difficulty_enabled", out var explicitValue) &&
                (explicitValue.ValueKind == JsonValueKind.True || explicitValue.ValueKind == JsonValueKind.False))
            {
                _editorExtraDifficultyEnabledFromMetadata = explicitValue.GetBoolean();
                return;
            }
            // A .disabled chart filename is the strongest on-disk signal. Check it
            // before difficulty_levels because older bundles can still carry a stale
            // numeric SC level even though the chart itself was saved as disabled.
            var codePath = StripEditorDisabledSuffix(_loadedSourcePath ?? string.Empty);
            if (!string.IsNullOrWhiteSpace(codePath) && HasDisabledExtraDifficultySibling(codePath, _editorBundleTemplate))
            {
                _editorExtraDifficultyEnabledFromMetadata = false;
                return;
            }

            if (root.TryGetProperty("difficulty_levels", out var levels) && levels.ValueKind == JsonValueKind.Object &&
                (levels.TryGetProperty("sc", out var sc) || levels.TryGetProperty("secret", out sc)))
            {
                if (sc.ValueKind == JsonValueKind.Number)
                    _editorExtraDifficultyEnabledFromMetadata = true;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _editorExtraDifficultyEnabledFromMetadata = null;
        }
    }

    private void ReleaseTstsWorkingDirectory()
    {
        var previous = _tstsWorkingDirectory;
        _tstsWorkingDirectory = null;
        if (!string.IsNullOrWhiteSpace(previous))
            TscTemporaryStorage.DeleteOwnedDirectory(previous);
    }

    private bool IsInsideTstsWorkingDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(_tstsWorkingDirectory))
            return false;
        try
        {
            var root = Path.GetFullPath(_tstsWorkingDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    public void LoadChart(string path)
    {
        using var loadTiming = new LoadTimingScope("chart_file_load_total");
        StopEditorLanTest();
        var fullInputPath = Path.GetFullPath(path);
        // Reopening a chart file from the current extracted TSTS workspace must
        // not delete the directory before that file is read.
        var keepExistingWorkspace = Path.GetExtension(fullInputPath).Equals(".ares", StringComparison.OrdinalIgnoreCase) &&
                                    IsInsideTstsWorkingDirectory(fullInputPath);
        StopEditorPreviewPlayback();
        if (!keepExistingWorkspace)
        {
            ReleaseTstsWorkingDirectory();
            _loadedTstsBundlePath = null;
        }
        _editorSharedPreviewBytes = null;
        InvalidateEditorSavedPreviewDuration();
        _editorPreviewEditorOpen = false;
        _editorPreviewRangeInitialized = false;
        if (string.Equals(Path.GetExtension(fullInputPath), ".tsts", StringComparison.OrdinalIgnoreCase))
        {
            var extractDirectory = TscTemporaryStorage.CreateOwnedDirectory("TSC-TSTS-");
            try
            {
                using (var archive = ZipFile.OpenRead(fullInputPath))
                {
                    foreach (var entry in archive.Entries)
                    {
                        var destination = Path.GetFullPath(Path.Combine(extractDirectory, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                        var root = Path.GetFullPath(extractDirectory) + Path.DirectorySeparatorChar;
                        if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("The TSTS bundle contains an invalid path.");
                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            Directory.CreateDirectory(destination);
                            continue;
                        }
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        entry.ExtractToFile(destination, overwrite: true);
                    }
                }
                if (!File.Exists(Path.Combine(extractDirectory, "song.json")))
                    throw new InvalidDataException("The TSTS bundle is missing song.json metadata.");
                var firstChart = new[]
                    {
                        Path.Combine("charts", "expert.ares"), Path.Combine("charts", "hard.ares"),
                        Path.Combine("charts", "normal.ares"), Path.Combine("charts", "easy.ares"),
                        Path.Combine("charts", "sc.ares"),
                        "ex.ares", "hd.ares", "nm.ares", "ez.ares", "sc.ares",
                        "pattern_ex.ares", "pattern_hd.ares", "pattern_nm.ares", "pattern_ez.ares", "pattern_xt.ares", "pattern_sc.ares"
                    }
                    .Select(name => Path.Combine(extractDirectory, name)).FirstOrDefault(File.Exists)
                    ?? Directory.GetFiles(extractDirectory, "*.ares", SearchOption.AllDirectories).FirstOrDefault()
                    ?? throw new InvalidDataException("The TSTS bundle does not contain an ARES chart.");
                _loadingTstsBundleChart = true;
                try
                {
                    LoadChart(firstChart);
                }
                finally
                {
                    _loadingTstsBundleChart = false;
                }
                _loadedTstsBundlePath = fullInputPath;
                _tstsWorkingDirectory = extractDirectory;
                _editorBundleTemplate = ChartBundleTemplate.Tsts;
                if (_chart is not null)
                    _chart.Series = null;
                _statusMessage = $"TSTS bundle opened: {Path.GetFileName(fullInputPath)}";
                return;
            }
            catch
            {
                if (string.Equals(_tstsWorkingDirectory, extractDirectory, StringComparison.OrdinalIgnoreCase))
                    _tstsWorkingDirectory = null;
                TscTemporaryStorage.DeleteOwnedDirectory(extractDirectory);
                throw;
            }
        }
        _loadedSourcePath = fullInputPath;
        _loadedFpkPackage = null;
        _loadedFpkSongJsonBytes = null;
        _loadedFpkSongJsonLoaded = false;
        InvalidateFpkPackageCache();
        if (string.Equals(Path.GetExtension(path), ".tsc", StringComparison.OrdinalIgnoreCase))
        {
            LoadTsc(path);
            return;
        }

        var fullPath = Path.GetFullPath(path);
        var assetDirectory = GetSongAssetDirectoryForChartPath(fullPath);
        var songJsonPath = Path.Combine(assetDirectory, "song.json");
        var hasSongJson = File.Exists(songJsonPath);
        _editorBundleTemplate = _loadingTstsBundleChart || IsTstsBundleChartPath(fullPath)
            ? ChartBundleTemplate.Tsts
            : ChartBundleTemplate.Bold;
        _bundleJudgementWindows.Clear();
        _bundleSeries = null;
        _editorCustomJudgementWindowEnabledDifficulties.Clear();
        _editorExtraDifficultyEnabledFromMetadata = null;
        _editorSharedAlbumBytes = null;
        _editorSharedAlbumBigBytes = null;
        _editorSharedVideoBytes = null;
        _editorSharedVideoExtension = ".webm";
        _editorSharedVideoRemoved = false;
        InvalidateSongBackgroundVideoPathCache();
        _editorMetaCategory = "SONG";
        _editorMetaScroll.Reset();
        _editorMetaScrollOffset = 0;

        var bytes = File.ReadAllBytes(fullPath);
        AresChart chart;
        using (new LoadTimingScope("ares_chart_parse"))
            chart = AresLoader.LoadBytes(bytes);
        if (hasSongJson)
            TscLoader.ApplySongJsonMetadata(chart, fullPath);
        LoadEditorJudgementWindowEnablementFromSongJson(songJsonPath, GetEditorDifficultyCode(chart.Difficulty, fullPath));
        LoadEditorExtraDifficultyStateFromSongJson(songJsonPath);
        ApplyFixedMediaPaths(chart, _editorBundleTemplate);
        byte[]? musicBytes = null;
        var fixedMusicName = _editorBundleTemplate == ChartBundleTemplate.Tsts ? "song.opus" : "music.opus";
        var fixedMusicPath = Path.Combine(assetDirectory, fixedMusicName);
        if (File.Exists(fixedMusicPath)) musicBytes = File.ReadAllBytes(fixedMusicPath);
        LoadChartObject(chart, Path.GetFileName(fullPath), musicBytes, bytes);
        InitializeEditorDifficultySession();
        _statusMessage = _editorBundleTemplate == ChartBundleTemplate.Tsts
            ? $"TSTS: {Path.GetFileName(fullPath)}"
            : $"ARES: {Path.GetFileName(fullPath)}";

        // Main-menu gameplay also loads loose ARES charts extracted from TSTS
        // bundles. Unlike LoadTsc() and LoadPreparedFpk(), this path previously
        // left _playbackStartPending false, so the chart stayed frozen at 0 s
        // after the transition finished. Editor/direct chart loads must remain
        // manual, so only schedule playback in the locked main-menu play mode.
        if (_lockMenuPlayMode)
        {
            _playing = false;
            _playbackStartPending = true;
            _audioResyncPending = true;
            BeginGameplayStartupWarmup();
            RefreshSkinGameState();
        }
    }

    private static string GetSongAssetDirectoryForChartPath(string chartPath)
    {
        var chartDirectory = Path.GetDirectoryName(Path.GetFullPath(chartPath)) ?? Directory.GetCurrentDirectory();
        var ancestors = new List<string>();
        string? current = chartDirectory;
        for (var depth = 0; current is not null && depth < 10; depth++)
        {
            ancestors.Add(current);
            current = Directory.GetParent(current)?.FullName;
        }

        // A song.json is the strongest bundle-root signal. Searching ancestors
        // lets charts live in subfolders such as charts/ or difficulties/ while
        // keeping their audio/artwork and metadata rooted beside song.json.
        var metadataRoot = ancestors.FirstOrDefault(directory => File.Exists(Path.Combine(directory, "song.json")));
        if (metadataRoot is not null)
            return metadataRoot;

        // Older loose-file projects may have shared audio but no song.json.
        // Prefer the actual music file across the ancestor chain before falling
        // back to preview/artwork, which might live beside an individual chart.
        var musicRoot = ancestors.FirstOrDefault(directory =>
            File.Exists(Path.Combine(directory, "music.opus")) || File.Exists(Path.Combine(directory, "song.opus")));
        if (musicRoot is not null)
            return musicRoot;
        static bool HasOtherSongAssets(string directory)
            => new[]
            {
                "preview.opus", "cover.webp", "album.png", "album.jpg", "album.jpeg", "album.webp", "album.gif", "album.bmp",
                "album_big.png", "album", "album_big", "video.webm", "video.mp4"
            }.Any(name => File.Exists(Path.Combine(directory, name)));
        return ancestors.FirstOrDefault(HasOtherSongAssets) ?? chartDirectory;
    }

    private static bool IsTstsBundleChartPath(string chartPath)
    {
        if (!string.Equals(Path.GetExtension(chartPath), ".ares", StringComparison.OrdinalIgnoreCase))
            return false;
        var chartDirectory = Path.GetDirectoryName(Path.GetFullPath(chartPath));
        if (string.IsNullOrWhiteSpace(chartDirectory))
            return false;

        var stem = Path.GetFileNameWithoutExtension(chartPath).ToLowerInvariant();
        if (stem.StartsWith("pattern_", StringComparison.OrdinalIgnoreCase))
            stem = stem[8..];
        var isKnownDifficulty = stem is "ez" or "easy" or "nm" or "normal" or "hd" or "hard" or
            "ex" or "expert" or "xt" or "extra" or "secret" or "sc";
        if (!isKnownDifficulty)
            return false;

        // The standard TSTS layout uses charts/<full-name>.ares and a root
        // song.json. Some converted bundles place the same charts at the root;
        // song.opus/cover.webp distinguishes those from BOLD's music.opus assets.
        if (Path.GetFileName(chartDirectory).Equals("charts", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Directory.GetParent(chartDirectory)?.FullName;
            if (!string.IsNullOrWhiteSpace(parent) && File.Exists(Path.Combine(parent, "song.json")))
                return true;
        }

        var assetDirectory = GetSongAssetDirectoryForChartPath(chartPath);
        return File.Exists(Path.Combine(assetDirectory, "song.json")) &&
            (File.Exists(Path.Combine(assetDirectory, "song.opus")) || File.Exists(Path.Combine(assetDirectory, "cover.webp"))) &&
            !File.Exists(Path.Combine(assetDirectory, "music.opus"));
    }

    private static string StripEditorDisabledSuffix(string path)
        => path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? path[..^9] : path;

    private string PrepareEditorDifficultyExportPath(string path, string difficultyCode)
    {
        var fullPath = Path.GetFullPath(path);
        var normalPath = StripEditorDisabledSuffix(fullPath);
        var disabledPath = normalPath + ".disabled";
        if (!IsEditorDifficultyEnabled(difficultyCode))
        {
            if (File.Exists(normalPath))
                File.Move(normalPath, disabledPath, overwrite: true);
            return disabledPath;
        }

        if (File.Exists(disabledPath))
        {
            if (!File.Exists(normalPath)) File.Move(disabledPath, normalPath);
            else File.Delete(disabledPath);
        }
        return normalPath;
    }

    private static bool IsExtraDifficultyFileName(string pathOrName)
    {
        var logicalName = Path.GetFileName(StripEditorDisabledSuffix(pathOrName)).ToLowerInvariant();
        return logicalName is "sc.tsc" or "xt.tsc" or "extra.tsc" or "secret.tsc" or
            "sc.ares" or "xt.ares" or "extra.ares" or "secret.ares" or
            "pattern_xt.ares" or "pattern_sc.ares" or "pattern_extra.ares" or "pattern_secret.ares";
    }

    private void ApplyDifficultyFilePolicyInDirectory(string directory, bool useAresFileNames)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        foreach (var file in files)
        {
            var code = GetEditorDifficultyCodeFromChartFileName(file);
            if (code is null)
                continue;
            var logicalPath = StripEditorDisabledSuffix(file);
            var extension = Path.GetExtension(logicalPath);
            if (useAresFileNames != extension.Equals(".ares", StringComparison.OrdinalIgnoreCase))
                continue;
            var isDisabled = file.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            var enabled = IsEditorDifficultyEnabled(code);
            if (!enabled && !isDisabled)
            {
                try { File.Move(file, file + ".disabled", overwrite: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            else if (enabled && isDisabled)
            {
                var normal = StripEditorDisabledSuffix(file);
                try
                {
                    if (File.Exists(normal)) File.Delete(file);
                    else File.Move(file, normal);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private void CommitEditorDifficultyDeletionsInDirectory(string directory, bool useAresFileNames)
    {
        if (_editorDeletedDifficultyCodes.Count == 0 || string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return;

        // Deletions are only staged by the Info menu. Removing the file here,
        // after the save has written its other outputs, makes Save the commit
        // point and keeps canceling/reloading the editor non-destructive.
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly).ToArray())
        {
            var code = GetEditorDifficultyCodeFromChartFileName(file);
            if (code is null || !_editorDeletedDifficultyCodes.Contains(code))
                continue;

            var logicalPath = StripEditorDisabledSuffix(file);
            var isAres = Path.GetExtension(logicalPath).Equals(".ares", StringComparison.OrdinalIgnoreCase);
            if (isAres != useAresFileNames)
                continue;

            // Let a failed delete abort the save commit instead of silently
            // clearing the staged deletion while leaving the chart on disk.
            File.Delete(file);
        }

        FinalizeEditorDifficultyDeletions();

        // If the active difficulty was deleted, keep sibling discovery anchored
        // to another chart that still exists in the folder instead of the now-
        // missing file. The deleted active chart itself remains marked as absent.
        var extension = useAresFileNames ? ".ares" : ".tsc";
        var discoveryPath = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Where(file => Path.GetExtension(StripEditorDisabledSuffix(file)).Equals(extension, StringComparison.OrdinalIgnoreCase))
            .Where(file => GetEditorDifficultyCodeFromChartFileName(file) is not null)
            .OrderBy(file => Array.IndexOf(EditorDifficultyCodes, GetEditorDifficultyCodeFromChartFileName(file)))
            .FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(discoveryPath))
            _editorDifficultyDiscoverySourcePath = Path.GetFullPath(discoveryPath);
        else if (!string.IsNullOrWhiteSpace(_loadedSourcePath) && !File.Exists(_loadedSourcePath))
            _editorDifficultyDiscoverySourcePath = null;
    }

    private void FinalizeEditorDifficultyDeletions()
    {
        foreach (var code in _editorDeletedDifficultyCodes)
        {
            _editorCommittedDeletedDifficultyCodes.Add(code);
            _editorDifficultyStates.Remove(code);
        }
        _editorDeletedDifficultyCodes.Clear();
    }

    private void MarkActiveEditorDifficultySourceFile(string difficultyCode, string path)
    {
        var code = GetEditorDifficultyCode(difficultyCode);
        if (_editorDeletedDifficultyCodes.Contains(code) || _editorCommittedDeletedDifficultyCodes.Contains(code) ||
            !_editorDifficultyStates.TryGetValue(code, out var state))
            return;

        state.SourcePath = Path.GetFullPath(path);
        state.SourceName = Path.GetFileName(path);
        state.HasSourceChart = File.Exists(path);
        state.FpkChartName = null;
    }

    private static string? GetEditorDifficultyCodeFromChartFileName(string pathOrName)
    {
        var logicalName = Path.GetFileName(StripEditorDisabledSuffix(pathOrName));
        var extension = Path.GetExtension(logicalName);
        if (!extension.Equals(".tsc", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".ares", StringComparison.OrdinalIgnoreCase))
            return null;

        var stem = Path.GetFileNameWithoutExtension(logicalName).ToLowerInvariant();
        if (stem.StartsWith("pattern_", StringComparison.Ordinal))
            stem = stem[8..];
        return stem switch
        {
            "ez" or "easy" => "ez",
            "nm" or "normal" => "nm",
            "hd" or "hard" => "hd",
            "ex" or "expert" => "ex",
            "xt" or "extra" or "sc" or "secret" => "xt",
            _ => null
        };
    }

    private bool HasDisabledExtraDifficultySibling(
        string? sourcePath,
        ChartBundleTemplate template,
        FpkPackage? loadedPackage = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;
        var full = Path.GetFullPath(sourcePath);
        if (string.Equals(Path.GetExtension(StripEditorDisabledSuffix(full)), ".fpk", StringComparison.OrdinalIgnoreCase) && File.Exists(full))
        {
            try
            {
                var package = loadedPackage ?? GetOrLoadFpkPackage(full);
                return package.Entries.Any(entry => IsExtraDifficultyFileName(entry.Name) &&
                    entry.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }

        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddDirectory(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !Directory.Exists(candidate)) return;
            directories.Add(Path.GetFullPath(candidate));
            if (string.Equals(Path.GetFileName(candidate), "charts", StringComparison.OrdinalIgnoreCase))
            {
                var parent = Directory.GetParent(candidate)?.FullName;
                if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent)) directories.Add(parent);
            }
        }
        var logical = StripEditorDisabledSuffix(full);
        AddDirectory(Path.GetDirectoryName(logical));
        try { AddDirectory(GetSongAssetDirectoryForChartPath(logical)); } catch { }
        var disabledNames = new[]
        {
            "sc.tsc.disabled", "xt.tsc.disabled", "extra.tsc.disabled", "secret.tsc.disabled",
            "sc.ares.disabled", "xt.ares.disabled", "extra.ares.disabled", "secret.ares.disabled",
            "pattern_xt.ares.disabled", "pattern_sc.ares.disabled", "pattern_extra.ares.disabled", "pattern_secret.ares.disabled"
        };
        return directories.Any(directory => disabledNames.Any(name => File.Exists(Path.Combine(directory, name))));
    }

    private static void RemoveMissingDifficultyLevels(JsonObject root)
    {
        if (root["difficulty_levels"] is not JsonObject levels)
            return;

        // A difficulty absent from the bundle must be absent from song.json too;
        // serializing a null entry can make consumers treat it as a supplied chart.
        foreach (var key in levels.Where(pair => pair.Value is null).Select(pair => pair.Key).ToArray())
            levels.Remove(key);
    }

    private static void ApplyExtraDifficultyDisabledMetadata(JsonObject root)
    {
        RemoveMissingDifficultyLevels(root);
        if (root["difficulty_levels"] is JsonObject levels)
        {
            foreach (var key in levels.Select(pair => pair.Key)
                         .Where(key => string.Equals(key, "sc", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(key, "secret", StringComparison.OrdinalIgnoreCase))
                         .ToArray())
                levels.Remove(key);
        }
        if (root["judgment_windows_ms"] is JsonObject windows)
            windows.Remove("sc");
        if (root["judgement_windows_ms"] is JsonObject britishWindows)
            britishWindows.Remove("sc");
        root.Remove("sc_passcode");
    }

    private void ApplyDisabledDifficultyMetadata(JsonObject root)
    {
        RemoveMissingDifficultyLevels(root);
        foreach (var code in EditorDifficultyCodes.Where(code => !IsEditorDifficultyEnabled(code)))
        {
            var aliases = code switch
            {
                "ez" => new[] { "ez", "easy" },
                "nm" => new[] { "nm", "normal" },
                "hd" => new[] { "hd", "hard" },
                "ex" => new[] { "ex", "expert" },
                _ => new[] { "sc", "xt", "extra", "secret" }
            };
            foreach (var sectionName in new[] { "difficulty_levels", "judgment_windows_ms", "judgement_windows_ms" })
            {
                if (root[sectionName] is not JsonObject values)
                    continue;
                foreach (var alias in aliases)
                    values.Remove(alias);
            }
        }
    }

    private void ApplyExtraDifficultyEnabledMetadata(JsonObject root, AresChart? savedExtraChart, AresChart? activeExtraChart = null)
    {
        RemoveMissingDifficultyLevels(root);
        var extraChart = activeExtraChart ?? savedExtraChart;
        if (extraChart is null)
            return;
        ApplyEditorSongJsonLevel(root, extraChart, "xt");
        RemoveMissingDifficultyLevels(root);
    }

    private void UpdateEditorExtraDifficultySongJson(string chartPath, bool createIfMissing = false)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(chartPath));
        string? sidecar = null;
        var current = directory;
        for (var depth = 0; current is not null && depth < 10; depth++)
        {
            var candidate = Path.Combine(current, "song.json");
            if (File.Exists(candidate)) { sidecar = candidate; break; }
            current = Directory.GetParent(current)?.FullName;
        }
        if (sidecar is null && createIfMissing && directory is not null)
            sidecar = Path.Combine(directory, "song.json");
        if (sidecar is null || (!createIfMissing && !File.Exists(sidecar)))
            return;

        JsonObject root;
        try { root = File.Exists(sidecar) ? JsonNode.Parse(File.ReadAllText(sidecar)) as JsonObject ?? new JsonObject() : new JsonObject(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return; }

        if (!_editorExtraDifficultyEnabled)
            ApplyExtraDifficultyDisabledMetadata(root);
        else
            ApplyExtraDifficultyEnabledMetadata(root, _editorDifficultyStates.TryGetValue("xt", out var extraState) ? extraState.Chart : null,
                _chart is not null && GetEditorDifficultyCode(_chart.Difficulty, _sourceName) == "xt" ? _chart : null);
        ApplyDisabledDifficultyMetadata(root);
        File.WriteAllText(sidecar, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string[] GetTscSiblingFileNames(string? difficulty)
    {
        var code = GetEditorDifficultyCode(difficulty);
        return code switch
        {
            "ez" => new[] { "ez.tsc", "easy.tsc", "ez.tsc.disabled", "easy.tsc.disabled" },
            "nm" => new[] { "nm.tsc", "normal.tsc", "nm.tsc.disabled", "normal.tsc.disabled" },
            "hd" => new[] { "hd.tsc", "hard.tsc", "hd.tsc.disabled", "hard.tsc.disabled" },
            "xt" => new[] { "sc.tsc", "xt.tsc", "extra.tsc", "secret.tsc", "sc.tsc.disabled", "xt.tsc.disabled", "extra.tsc.disabled", "secret.tsc.disabled" },
            _ => new[] { "ex.tsc", "expert.tsc", "ex.tsc.disabled", "expert.tsc.disabled" }
        };
    }

    private static string[] GetAresSiblingFileNames(string? difficulty, string sourcePath, ChartBundleTemplate template)
    {
        var code = GetEditorDifficultyCode(difficulty);
        var shortStem = code == "xt" ? "sc" : code;
        var fullStem = code switch
        {
            "ez" => "easy", "nm" => "normal", "hd" => "hard", "xt" => "sc", _ => "expert"
        };
        var patternName = $"pattern_{code}.ares";
        var shortName = shortStem + ".ares";
        var fullName = fullStem + ".ares";
        var sourceStem = Path.GetFileNameWithoutExtension(sourcePath).ToLowerInvariant();
        var preferPattern = sourceStem.StartsWith("pattern_", StringComparison.OrdinalIgnoreCase);
        var preferFull = sourceStem is "easy" or "normal" or "hard" or "expert";
        var preferred = template == ChartBundleTemplate.Tsts
            ? new[] { fullName, shortName, patternName }
            : preferPattern
                ? new[] { patternName, shortName, fullName }
                : preferFull
                    ? new[] { fullName, shortName, patternName }
                    : new[] { shortName, fullName, patternName };
        var aliases = code switch
        {
            "ez" => new[] { "ez.ares", "easy.ares", "pattern_ez.ares", "ez.ares.disabled", "easy.ares.disabled", "pattern_ez.ares.disabled" },
            "nm" => new[] { "nm.ares", "normal.ares", "pattern_nm.ares", "nm.ares.disabled", "normal.ares.disabled", "pattern_nm.ares.disabled" },
            "hd" => new[] { "hd.ares", "hard.ares", "pattern_hd.ares", "hd.ares.disabled", "hard.ares.disabled", "pattern_hd.ares.disabled" },
            "xt" => new[] { "sc.ares", "xt.ares", "extra.ares", "secret.ares", "pattern_xt.ares", "pattern_sc.ares", "sc.ares.disabled", "xt.ares.disabled", "extra.ares.disabled", "secret.ares.disabled", "pattern_xt.ares.disabled", "pattern_sc.ares.disabled" },
            _ => new[] { "ex.ares", "expert.ares", "pattern_ex.ares", "ex.ares.disabled", "expert.ares.disabled", "pattern_ex.ares.disabled" }
        };
        return preferred.Concat(aliases).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string? FindRelatedEditorChartFile(string sourcePath, IEnumerable<string> candidateNames)
    {
        var sourceFullPath = Path.GetFullPath(sourcePath);
        var sourceDirectory = Path.GetDirectoryName(sourceFullPath) ?? Directory.GetCurrentDirectory();
        var assetDirectory = GetSongAssetDirectoryForChartPath(sourceFullPath);
        var names = candidateNames.Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var directories = new[] { sourceDirectory, assetDirectory }
            .Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        foreach (var directory in directories)
        foreach (var name in names)
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate) && !string.Equals(Path.GetFullPath(candidate), sourceFullPath, StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(candidate);
        }

        if (!Directory.Exists(assetDirectory) || names.Length == 0)
            return null;

        try
        {
            var namePriority = names.Select((name, index) => (name, index))
                .ToDictionary(item => item.name, item => item.index, StringComparer.OrdinalIgnoreCase);
            return Directory.EnumerateFiles(assetDirectory, "*", SearchOption.AllDirectories)
                .Where(file => !string.Equals(Path.GetFullPath(file), sourceFullPath, StringComparison.OrdinalIgnoreCase))
                .Where(file => !Path.GetFullPath(file).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase) || part.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                                 part.Equals("obj", StringComparison.OrdinalIgnoreCase) || part.Equals("node_modules", StringComparison.OrdinalIgnoreCase) || part.Equals(".vs", StringComparison.OrdinalIgnoreCase)))
                .Where(file => namePriority.ContainsKey(Path.GetFileName(file)))
                .OrderBy(file => namePriority[Path.GetFileName(file)])
                .ThenBy(file => Path.GetRelativePath(assetDirectory, file).Count(ch => ch == Path.DirectorySeparatorChar || ch == Path.AltDirectorySeparatorChar))
                .ThenBy(file => file, StringComparer.OrdinalIgnoreCase)
                .Select(Path.GetFullPath)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private List<string> SynchronizePreviewRangeToSiblingChartFiles(string activeChartPath, string activeDifficultyCode)
    {
        var failures = new List<string>();
        if (_chart is null || string.IsNullOrWhiteSpace(activeChartPath))
            return failures;

        var logicalPath = StripEditorDisabledSuffix(activeChartPath);
        var extension = Path.GetExtension(logicalPath);
        var isTsc = extension.Equals(".tsc", StringComparison.OrdinalIgnoreCase);
        var isAres = extension.Equals(".ares", StringComparison.OrdinalIgnoreCase);
        if (!isTsc && !isAres)
            return failures;

        // A missing range is also meaningful: undoing the first preview-range
        // edit restores the no-metadata state across every sibling difficulty.
        var startMilliseconds = _chart.HasPreviewRange ? _chart.PreviewStartMilliseconds : null;
        var endMilliseconds = _chart.HasPreviewRange ? _chart.PreviewEndMilliseconds : null;
        var activeCode = GetEditorDifficultyCode(activeDifficultyCode);
        var updatedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var difficultyCode in EditorDifficultyCodes)
        {
            if (string.Equals(difficultyCode, activeCode, StringComparison.OrdinalIgnoreCase))
                continue;

            var candidateNames = isTsc
                ? GetTscSiblingFileNames(difficultyCode)
                : GetAresSiblingFileNames(difficultyCode, logicalPath, _editorBundleTemplate);
            var siblingPath = FindRelatedEditorChartFile(logicalPath, candidateNames);
            if (siblingPath is null || !updatedPaths.Add(siblingPath))
                continue;

            var temporaryPath = Path.Combine(
                Path.GetDirectoryName(siblingPath) ?? Directory.GetCurrentDirectory(),
                $".{Path.GetFileName(siblingPath)}.{Guid.NewGuid():N}.previewtmp");
            try
            {
                if (isTsc)
                {
                    var siblingChart = TscLoader.Load(siblingPath);
                    siblingChart.PreviewStartMilliseconds = startMilliseconds;
                    siblingChart.PreviewEndMilliseconds = endMilliseconds;
                    // Preview timing belongs to the embedded chart metadata, never song.json.
                    TscLoader.Save(temporaryPath, siblingChart, writeSongJsonSidecar: false);
                }
                else
                {
                    var siblingBytes = File.ReadAllBytes(siblingPath);
                    var siblingChart = AresLoader.LoadBytes(siblingBytes);
                    siblingChart.PreviewStartMilliseconds = startMilliseconds;
                    siblingChart.PreviewEndMilliseconds = endMilliseconds;
                    AresWriter.Save(temporaryPath, siblingChart);
                }

                // Write beside the original and replace only after serialization
                // succeeds, so a failed metadata update cannot truncate a sibling chart.
                File.Move(temporaryPath, siblingPath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                ArgumentException or FormatException or System.Text.Json.JsonException or NotSupportedException or OverflowException)
            {
                failures.Add($"{Path.GetFileName(siblingPath)} ({ex.Message})");
            }
            finally
            {
                try
                {
                    if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
                }
                catch { }
            }
        }

        return failures;
    }

    private readonly record struct EditorChartMediaState(
        string? Series,
        string? MusicPath,
        string? PreviewPath,
        string? AlbumPath,
        string? AlbumBigPath);

    private static EditorChartMediaState CaptureEditorChartMediaState(AresChart chart)
        => new(chart.Series, chart.MusicPath, chart.PreviewPath, chart.AlbumPath, chart.AlbumBigPath);

    private static void RestoreEditorChartMediaState(AresChart chart, EditorChartMediaState state)
    {
        chart.Series = state.Series;
        chart.MusicPath = state.MusicPath;
        chart.PreviewPath = state.PreviewPath;
        chart.AlbumPath = state.AlbumPath;
        chart.AlbumBigPath = state.AlbumBigPath;
    }

    private static readonly string[] TscRegularAlbumAssetNames =
    {
        "album.png", "album.jpg", "album.jpeg", "album.webp", "album.gif", "album.bmp"
    };

    private static string GetTscAlbumAssetFileName(byte[] imageBytes)
    {
        // Detect the actual encoded format rather than trusting the source filename;
        // resized non-JPEG images are normalized to PNG by the import path.
        if (imageBytes.Length >= 3 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8 && imageBytes[2] == 0xFF)
            return "album.jpg";
        if (imageBytes.Length >= 8 && imageBytes[0] == 0x89 && imageBytes[1] == 0x50 &&
            imageBytes[2] == 0x4E && imageBytes[3] == 0x47 && imageBytes[4] == 0x0D &&
            imageBytes[5] == 0x0A && imageBytes[6] == 0x1A && imageBytes[7] == 0x0A)
            return "album.png";
        if (imageBytes.Length >= 12 && imageBytes[0] == (byte)'R' && imageBytes[1] == (byte)'I' &&
            imageBytes[2] == (byte)'F' && imageBytes[3] == (byte)'F' && imageBytes[8] == (byte)'W' &&
            imageBytes[9] == (byte)'E' && imageBytes[10] == (byte)'B' && imageBytes[11] == (byte)'P')
            return "album.webp";
        if (imageBytes.Length >= 6 && imageBytes[0] == (byte)'G' && imageBytes[1] == (byte)'I' &&
            imageBytes[2] == (byte)'F' && imageBytes[3] == (byte)'8')
            return "album.gif";
        if (imageBytes.Length >= 2 && imageBytes[0] == (byte)'B' && imageBytes[1] == (byte)'M')
            return "album.bmp";
        return "album.png";
    }

    private static string GetTscAlbumAssetFileName(string? preferredPath)
    {
        var candidate = Path.GetFileName(preferredPath ?? string.Empty);
        return TscRegularAlbumAssetNames.FirstOrDefault(name =>
            string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase)) ?? "album.png";
    }

    private static void ApplyFixedMediaPaths(AresChart chart, ChartBundleTemplate template)
    {
        chart.MusicPath = template == ChartBundleTemplate.Tsts ? "song.opus" : "music.opus";
        chart.PreviewPath = "preview.opus";
        chart.AlbumPath = template switch
        {
            ChartBundleTemplate.Tsts => "cover.webp",
            ChartBundleTemplate.Tsc => GetTscAlbumAssetFileName(chart.AlbumPath),
            _ => "album"
        };
        chart.AlbumBigPath = template switch
        {
            ChartBundleTemplate.Tsts => null,
            ChartBundleTemplate.Tsc => "album_big.png",
            _ => "album_big"
        };
        if (template == ChartBundleTemplate.Tsts) chart.Series = null;
    }

    public void LoadTsc(string path)
    {
        using var loadTiming = new LoadTimingScope("tsc_load_total");
        _loadedFpkPackage = null;
        _loadedFpkSongJsonBytes = null;
        _loadedFpkSongJsonLoaded = false;
        InvalidateFpkPackageCache();
        StopEditorPreviewPlayback();
        _editorSharedPreviewBytes = null;
        InvalidateEditorSavedPreviewDuration();
        _editorPreviewEditorOpen = false;
        _editorPreviewRangeInitialized = false;
        ReleaseTstsWorkingDirectory();
        _loadedTstsBundlePath = null;
        _loadedSourcePath = Path.GetFullPath(path);
        _editorBundleTemplate = ChartBundleTemplate.Tsc;
        var assetDirectory = GetSongAssetDirectoryForChartPath(_loadedSourcePath);
        _bundleJudgementWindows.Clear();
        _bundleSeries = null;
        _editorCustomJudgementWindowEnabledDifficulties.Clear();
        _editorExtraDifficultyEnabledFromMetadata = null;
        _editorSharedAlbumBytes = null;
        _editorSharedAlbumBigBytes = null;
        _editorSharedVideoBytes = null;
        _editorSharedVideoExtension = ".webm";
        _editorSharedVideoRemoved = false;
        InvalidateSongBackgroundVideoPathCache();
        _editorMetaCategory = "SONG";
        _editorMetaScroll.Reset();
        _editorMetaScrollOffset = 0;
        AresChart chart;
        using (new LoadTimingScope("tsc_chart_parse"))
            chart = TscLoader.Load(path);
        var songJsonPath = Path.Combine(assetDirectory, "song.json");
        LoadEditorJudgementWindowEnablementFromSongJson(songJsonPath, GetEditorDifficultyCode(chart.Difficulty, path));
        LoadEditorExtraDifficultyStateFromSongJson(songJsonPath);
        ApplyFixedMediaPaths(chart, ChartBundleTemplate.Tsc);
        byte[]? musicBytes = null;
        var musicPath = Path.Combine(assetDirectory, "music.opus");
        if (File.Exists(musicPath)) musicBytes = File.ReadAllBytes(musicPath);

        LoadChartObject(chart, Path.GetFileName(path), musicBytes);
        InitializeEditorDifficultySession();
        _statusMessage = chart.Name is null
            ? $"TSC: {Path.GetFileName(path)}"
            : $"TSC: {chart.Name}";

        // The main-menu song selector enters real gameplay directly. Keep the
        // startup timing path identical to menu-play FPK loads so audio is
        // prepared before the chart clock begins moving.
        if (_lockMenuPlayMode)
        {
            _playing = false;
            _playbackStartPending = true;
            _audioResyncPending = true;
            BeginGameplayStartupWarmup();
            RefreshSkinGameState();
        }
    }
    private FpkPackage GetOrLoadFpkPackage(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var file = new FileInfo(fullPath);
        if (!file.Exists)
            throw new FileNotFoundException("The FPK package could not be found.", fullPath);

        var length = file.Length;
        var lastWriteTicks = file.LastWriteTimeUtc.Ticks;
        if (_cachedFpkPackage is not null &&
            string.Equals(_cachedFpkPackagePath, fullPath, StringComparison.OrdinalIgnoreCase) &&
            _cachedFpkPackageLength == length &&
            _cachedFpkPackageLastWriteUtcTicks == lastWriteTicks)
        {
            Program.LogRuntime($"FPK_PACKAGE_CACHE_HIT path={Path.GetFileName(fullPath)} bytes={length}");
            return _cachedFpkPackage;
        }

        using var loadTiming = new LoadTimingScope("fpk_package_read_parse");
        var package = FpkPackage.Load(fullPath);
        _cachedFpkPackage = package;
        _cachedFpkPackagePath = fullPath;
        _cachedFpkPackageLength = length;
        _cachedFpkPackageLastWriteUtcTicks = lastWriteTicks;
        _cachedFpkSongJsonBytes = null;
        _cachedFpkSongJsonLoaded = false;
        return package;
    }

    private void InvalidateFpkPackageCache(string? path = null)
    {
        if (path is not null && !string.Equals(
                _cachedFpkPackagePath,
                Path.GetFullPath(path),
                StringComparison.OrdinalIgnoreCase))
            return;

        _cachedFpkPackage = null;
        _cachedFpkPackagePath = null;
        _cachedFpkPackageLength = -1;
        _cachedFpkPackageLastWriteUtcTicks = -1;
        _cachedFpkSongJsonBytes = null;
        _cachedFpkSongJsonLoaded = false;
    }

    private byte[]? GetFpkSongJsonBytes(FpkPackage package)
    {
        if (!ReferenceEquals(package, _cachedFpkPackage))
        {
            var entry = package.Entries.FirstOrDefault(item =>
                string.Equals(Path.GetFileName(item.Name), "song.json", StringComparison.OrdinalIgnoreCase));
            return entry is null ? null : package.Extract(entry);
        }

        if (_cachedFpkSongJsonLoaded)
            return _cachedFpkSongJsonBytes;

        var songJsonEntry = package.Entries.FirstOrDefault(item =>
            string.Equals(Path.GetFileName(item.Name), "song.json", StringComparison.OrdinalIgnoreCase));
        _cachedFpkSongJsonBytes = songJsonEntry is null ? null : package.Extract(songJsonEntry);
        _cachedFpkSongJsonLoaded = true;
        return _cachedFpkSongJsonBytes;
    }

    public IReadOnlyList<string> GetFpkChartNames(string path)
    {
        using var loadTiming = new LoadTimingScope("fpk_chart_discovery");
        var package = GetOrLoadFpkPackage(path);
        return package.FindAresCharts().Select(e => e.Name).ToList();
    }
    public PreparedFpkLoad PrepareFpk(string path, string chartName)
    {
        using var loadTiming = new LoadTimingScope("fpk_chart_prepare");
        var package = GetOrLoadFpkPackage(path);
        var charts = package.FindAresCharts();
        if (charts.Count == 0)
            throw new InvalidDataException("The FPK contains no .ares charts.");

        var chartEntry = charts.FirstOrDefault(e => string.Equals(e.Name, chartName, StringComparison.OrdinalIgnoreCase));
        if (chartEntry is null)
            throw new InvalidDataException($"The selected chart was not found in the FPK: {chartName}");

        var musicEntry = package.FindMusic();
        var chartBytes = package.Extract(chartEntry);
        var musicBytes = musicEntry is null ? null : package.Extract(musicEntry);
        return new PreparedFpkLoad(path, chartEntry.Name, chartBytes, musicBytes, package);
    }
    public void LoadPreparedFpk(PreparedFpkLoad prepared)
    {
        using var loadTiming = new LoadTimingScope("fpk_load_prepared_total");
        StopEditorPreviewPlayback();
        _editorSharedPreviewBytes = null;
        InvalidateEditorSavedPreviewDuration();
        _editorPreviewEditorOpen = false;
        _editorPreviewRangeInitialized = false;
        ReleaseTstsWorkingDirectory();
        _loadedTstsBundlePath = null;
        _loadedSourcePath = Path.GetFullPath(prepared.SourcePath);
        _loadedFpkPackage = prepared.Package;
        _loadedFpkSongJsonBytes = GetFpkSongJsonBytes(prepared.Package);
        _loadedFpkSongJsonLoaded = true;
        var songJsonBytes = _loadedFpkSongJsonBytes;
        _editorBundleTemplate = ChartBundleTemplate.Bold;
        LoadBundleMetadataFromFpk(prepared.Package, prepared.ChartName, songJsonBytes);
        LoadChartBytes(prepared.ChartBytes, prepared.ChartName, prepared.MusicBytes);
        _loadedFpkChartName = prepared.ChartName;
        if (_chart is not null)
        {
            ApplyBundleMetadataToChart(_chart, GetEditorDifficultyCode(prepared.ChartName, prepared.ChartName));
            ApplyBundleJsonMetadataToChart(_chart, prepared.ChartBytes,
                GetEditorDifficultyCode(prepared.ChartName, prepared.ChartName), songJsonBytes);
            ApplyFixedMediaPaths(_chart, ChartBundleTemplate.Bold);
            if (_chartEditorMode)
                _projection.SongBaseBpm = _chart.MetadataBpm;
        }
        InitializeEditorDifficultySession();
        // FPK metadata is merged after LoadChartObject creates the chart runtime view.
        // Publish again after difficulty-session initialization so song.json/FPK
        // title, artist, level, and difficulty are never left at the raw ARES values.
        RefreshGameplaySkinSongMetadata();
        // Keep the parsed package only through chart preparation and sibling
        // difficulty discovery. The editor states retain the decoded chart data;
        // keeping the full compressed FPK buffer for the whole session would only
        // increase steady-state memory usage.
        _loadedFpkPackage = null;
        _loadedFpkSongJsonBytes = null;
        _loadedFpkSongJsonLoaded = false;
        InvalidateFpkPackageCache(prepared.SourcePath);
        // FPK metadata is applied after the ARES payload is decoded. Refresh the
        // saved baseline only after those bundle-level fields and media paths have
        // been applied, so they are treated as part of the opened file.
        if (_chartEditorMode)
            MarkEditorSaved(clearRecovery: false);
        _statusMessage = $"FPK: {Path.GetFileName(prepared.SourcePath)}";

        // Main-menu Play is an actual gameplay session, so start immediately
        // after the chart has finished loading. Debug/Open FPK remains manual.
        if (_lockMenuPlayMode)
        {
            // Defer the actual playback start until the first gameplay Update.
            // This lets the audio start before the chart clock advances, so the
            // first rendered gameplay frame and the song share the same origin.
            _playing = false;
            _playbackStartPending = true;
            _audioResyncPending = true;
            BeginGameplayStartupWarmup();
            RefreshSkinGameState();
        }
    }
    public void LoadFpk(string path)
    {
        var charts = GetFpkChartNames(path);
        if (charts.Count == 0)
            throw new InvalidDataException("The FPK contains no .ares charts.");
        LoadPreparedFpk(PrepareFpk(path, charts[0]));
    }
    private void LoadChartBytes(byte[] chartBytes, string sourceName, byte[]? musicBytes)
    {
        AresChart chart;
        using (new LoadTimingScope("ares_chart_parse"))
            chart = AresLoader.LoadBytes(chartBytes);
        LoadChartObject(chart, sourceName, musicBytes, chartBytes);
    }

    private static int MaterializeReconstructedEditorNotes(AresChart chart)
    {
        // Callback reconstruction creates editable copies outside the original
        // raw callback stream. Include character-panel animation tracks 17–20 as
        // well as gameplay tracks 0–15 so the panel cues become ordinary timeline
        // events and are preserved by editing/export.
        static bool IsEditableTimelineTrack(int trackIndex) =>
            trackIndex is >= 0 and < 16 || trackIndex is >= 17 and <= 20;

        var reconstructed = chart.Tracks
            .Where(track => IsEditableTimelineTrack(track.TrackIndex))
            .SelectMany(track => track.Events)
            .Where(ev => ev.LoopReconstructed && ev.Kind == "Note")
            .ToArray();
        if (reconstructed.Length == 0)
            return 0;

        // Keep the actual reconstructed objects while stripping their marker.
        // The old cleanup cleared LoopReconstructed first and then deleted every
        // future event with that marker now false, including the new copies.
        var reconstructedSet = reconstructed.ToHashSet();
        foreach (var ev in reconstructed)
        {
            ev.RawType = 1;
            ev.LoopReconstructed = false;
            ev.LoopPhase = null;
        }

        // Raw callback records beyond PlayTick are only reconstruction input. Drop
        // those originals, but never drop the copies we just materialized above.
        foreach (var track in chart.Tracks.Where(track => IsEditableTimelineTrack(track.TrackIndex)))
            track.Events.RemoveAll(ev => ev.Kind == "Note" && ev.Tick > chart.PlayTick && !reconstructedSet.Contains(ev));

        AresLoader.FinalizeChart(chart, reconstructAresCallbacks: false);
        return reconstructed.Length;
    }

    private static string? MakeResultArtworkPathUsable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(fullPath), ".webp", StringComparison.OrdinalIgnoreCase))
            return fullPath;

        // Reuse Song Select's cached PNG when it exists. A TSTS bundle opened
        // directly may not have gone through Song Select, though, so create the
        // same sidecar on demand instead of returning no artwork for WebP.
        var directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(fullPath);
        var outputName = string.Equals(stem, "cover", StringComparison.OrdinalIgnoreCase)
            ? "cover.songselect.png"
            : stem + ".songselect.png";
        var convertedNames = string.Equals(stem, "cover", StringComparison.OrdinalIgnoreCase)
            ? new[] { outputName, "cover.png", "cover.jpg", "cover.jpeg" }
            : new[] { outputName, stem + ".png", stem + ".jpg", stem + ".jpeg" };
        foreach (var name in convertedNames)
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        try
        {
            var ffmpeg = FindTstsFfmpegExecutable();
            if (ffmpeg is null)
                return fullPath;

            var outputPath = Path.Combine(directory, outputName);
            var start = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-y", "-i", fullPath, "-frames:v", "1", outputPath })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process is null)
                return null;
            _ = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
                return Path.GetFullPath(outputPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Missing converters or unsupported images should not prevent the
            // chart itself from opening; the remaining artwork candidates can be tried.
        }

        // Keep the original path as a last resort; SkinAssetStore has its own
        // byte-based conversion fallback for formats the texture loader rejects.
        return fullPath;
    }

    private string? ResolveResultArtworkPath(bool preferBig)
    {
        if (_chart is null)
            return null;

        var roots = new List<string>();
        void AddRoot(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return;
            try
            {
                var full = Path.GetFullPath(directory);
                if (!roots.Contains(full, StringComparer.OrdinalIgnoreCase))
                    roots.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Ignore unusable media roots and try the remaining candidates.
            }
        }

        AddRoot(_tstsWorkingDirectory);
        if (!string.IsNullOrWhiteSpace(_loadedSourcePath))
        {
            try
            {
                var fullSource = Path.GetFullPath(_loadedSourcePath);
                if (Directory.Exists(fullSource))
                    AddRoot(fullSource);
                else
                {
                    AddRoot(Path.GetDirectoryName(fullSource));
                    AddRoot(GetSongAssetDirectoryForChartPath(fullSource));
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Metadata can still resolve through a chart's own relative path.
            }
        }

        var references = preferBig
            ? new[] { _chart.AlbumBigPath, _chart.AlbumPath }
            : new[] { _chart.AlbumPath, _chart.AlbumBigPath };

        foreach (var reference in references)
        {
            if (string.IsNullOrWhiteSpace(reference))
                continue;

            try
            {
                if (Path.IsPathRooted(reference))
                {
                    var external = MakeResultArtworkPathUsable(reference);
                    if (external is not null)
                        return external;
                    continue;
                }

                foreach (var root in roots)
                {
                    var candidate = MakeResultArtworkPathUsable(Path.Combine(root, reference));
                    if (candidate is not null)
                        return candidate;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Try well-known names below if a stored reference is invalid.
            }
        }

        var names = preferBig
            ? new[] { "album_big.png", "album_big.songselect.png", "album_big.jpg", "album_big.jpeg", "album_big.webp", "album.png", "album.jpg", "album.jpeg", "album.webp", "album.gif", "album.bmp", "cover.songselect.png", "cover.webp" }
            : new[] { "cover.songselect.png", "album.png", "album.songselect.png", "album.jpg", "album.jpeg", "album.webp", "album.gif", "album.bmp", "cover.webp", "album_big.png", "album_big.songselect.png", "album_big.jpg", "album_big.jpeg", "album_big.webp" };
        foreach (var root in roots)
        {
            foreach (var name in names)
            {
                var candidate = MakeResultArtworkPathUsable(Path.Combine(root, name));
                if (candidate is not null)
                    return candidate;
            }
        }

        return null;
    }

    private void RefreshGameplaySkinSongMetadata()
    {
        if (_chart is null)
            return;

        var fallbackName = Path.GetFileNameWithoutExtension(_loadedSourcePath ?? _sourceName ?? "Unknown song");
        var songName = string.IsNullOrWhiteSpace(_chart.Name) ? fallbackName : _chart.Name;
        var difficulty = _chart.Difficulty;
        if (string.IsNullOrWhiteSpace(difficulty))
            difficulty = GetEditorDifficultyCode(_sourceName, _loadedSourcePath);
        var artist = _chart.Artist ?? string.Empty;

        _skinRuntime.SetGameplaySongMetadata(songName, artist, difficulty, _chart.Level);
        _pauseSkinRuntime.SetGameplaySongMetadata(songName, artist, difficulty, _chart.Level);
    }

    private void RefreshResultSongInfo()
    {
        using var loadTiming = new LoadTimingScope("result_song_artwork_prepare");
        if (_chart is null)
            return;

        var fallbackName = Path.GetFileNameWithoutExtension(_loadedSourcePath ?? _sourceName ?? "Unknown song");
        var songName = string.IsNullOrWhiteSpace(_chart.Name) ? fallbackName : _chart.Name;
        var difficulty = _chart.Difficulty;
        if (string.IsNullOrWhiteSpace(difficulty))
            difficulty = GetEditorDifficultyCode(_sourceName, _loadedSourcePath);
        var artist = _chart.Artist ?? string.Empty;
        RefreshGameplaySkinSongMetadata();

        var overrideAlbumPath = MakeResultArtworkPathUsable(_resultArtworkAlbumPathOverride);
        var overrideAlbumBigPath = MakeResultArtworkPathUsable(_resultArtworkAlbumBigPathOverride);
        var albumPath = overrideAlbumPath ?? ResolveResultArtworkPath(preferBig: false);
        // Match Song Select exactly: prefer album_big, otherwise use the regular album.
        // Only fall back to chart-based discovery when neither selected path was supplied.
        var albumBigPath = overrideAlbumBigPath
            ?? overrideAlbumPath
            ?? ResolveResultArtworkPath(preferBig: true)
            ?? albumPath;
        _resultSkinRuntime.SetResultSongInfo(
            songName,
            artist,
            difficulty ?? string.Empty,
            _chart.Level,
            albumPath,
            albumBigPath,
            _editorSharedAlbumBytes,
            _editorSharedAlbumBigBytes);
    }

    private void LoadChartObject(AresChart chart, string sourceName, byte[]? musicBytes, byte[]? chartBytes = null, bool preservePlayback = false)
    {
        using var loadTiming = new LoadTimingScope("chart_object_setup_total");
        if (!_switchingEditorDifficulty)
            CancelCreateEditorDifficulty();
        var preservedPlaySeconds = _playSeconds;
        var preservedPlaying = _playing;
        var preservedPlaybackStartPending = _playbackStartPending;
        var preservedAudioStartedForCurrentRun = _audioStartedForCurrentRun;
        var preservedAudioResyncPending = _audioResyncPending;
        var preservedAutoSoundSeconds = _autoSoundSeconds;
        var reuseCurrentAudio = preservePlayback && AudioBytesEqual(_loadedMusicBytes, musicBytes) &&
            ((musicBytes is null && !_audio.HasAudioData) || (musicBytes is { Length: > 0 } && _audio.HasAudioData));
        if (!reuseCurrentAudio)
        {
            DisposeEditorPreviewSelectionPlayer();
            _audio.Stop();
            if (musicBytes is not null)
            {
                _audioLoadFailed = false;
                // Ogg/Opus decoding is CPU-heavy and does not touch MonoGame
                // resources. Run it while chart reconstruction and editor-skin
                // preparation proceed; the loading transition completes the
                // native SoundEffect upload before revealing the editor.
                _audio.BeginLoadOpus(musicBytes);
            }
            else
            {
                _audio.Clear();
                _audioLoadFailed = false;
            }
        }
        else if (musicBytes is null)
        {
            _audioLoadFailed = false;
        }

        if (!_switchingEditorDifficulty)
        {
            ClearEditorLanTestSegmentState();
            _editorDifficultyStates.Clear();
            _editorDeletedDifficultyCodes.Clear();
            _editorCommittedDeletedDifficultyCodes.Clear();
            _editorDifficultySessionActive = false;
            _editorActiveDifficultyCode = null;
            // InitializeEditorDifficultySession assigns the shared bytes only
            // for editor sessions. Gameplay does not need a second full copy of
            // the compressed song just to support sibling-difficulty switching.
            _editorSharedMusicBytes = null;
            _editorSharedSongImportedAudio = false;
            _editorDifficultyDiscoverySourcePath = _loadedSourcePath;
            _editorOriginalMusicOpusBytes = _chartEditorMode && musicBytes is { Length: > 0 }
                ? musicBytes : null;
            _editorOriginalMusicSourceBytes = _editorOriginalMusicOpusBytes;
            _editorOriginalMusicSourceExtension = ".opus";
            _editorMusicVolumePercent = 100;
            _editorMusicVolumePendingPercent = 100;
            _editorMusicVolumeSliderDragging = false;
            // Loading a different chart resets the editor-only attenuation. Apply
            // it immediately because OpusAudioPlayer retains its Volume property
            // when a new stream is loaded into the same player instance.
            ApplyEditorMusicPlaybackVolume();
        }
        _loadedFpkChartName = null;
        _lastLoadedSourceName = sourceName;
        // These bytes came from a fresh file read or package extraction and are
        // treated as immutable for the lifetime of the loaded chart. Keep the
        // original buffer rather than duplicating the entire encoded song.
        _loadedMusicBytes = musicBytes;
        _editorImportedSongAudio = false;
        if (chartBytes is not null)
        {
            _loadedAresHeaderTemplate = chartBytes.Length >= 28 && chartBytes.AsSpan(0, 4).SequenceEqual("ARES"u8)
                ? chartBytes.AsSpan(0, 28).ToArray()
                : null;
        }
        else if (!_switchingEditorDifficulty)
        {
            _loadedAresHeaderTemplate = null;
        }
        _gameplayPaused = false;
        _pauseBackRequested = false;
        _pauseSelection = 0;
        _gameplayResultActive = false;
        _gameplayResultTransitionPending = false;
        _gameplayRetryTransitionRequested = false;
        _hardGaugeGameOverActive = false;
        _statusMessage = _textures.MissingFiles.Count == 0
            ? null
            : $"Missing note textures: {string.Join(", ", _textures.MissingFiles)}";
        _sourceName = sourceName;
        _editorUndoStack.Clear();
        _editorRedoStack.Clear();
        // Keep the note clipboard while switching between difficulties in the
        // same editor session. Opening another source/song still starts empty.
        if (!_switchingEditorDifficulty)
        {
            _editorClipboard.Clear();
            _editorClipboardGroupSources.Clear();
            _editorClipboardGroupSourceInstance = null;
            _editorClipboardIsNoteGroupInstance = false;
            _editorClipboardAnchorTickOffset = 0;
            _editorClipboardAnchorTrackOffset = 0;
        }
        CloseEditorMetaPanel();
        _editorMetaEditingField = null;
        _editorMetaBbCodeStripOpen = false;
        _editorMetaBbCodeStripField = null;
        _editorMetaInputText = string.Empty;
        _editorMetaInputCaretIndex = 0;
        ClearEditorMultiSelection();
        _editorDragUndoSnapshot = null;
        ClearEditorPendingRectangleUndoSnapshot();
        _editorSelectionPendingUndoSnapshot = null;
        _editorRectSelectionArmed = false;
        _editorRectSelecting = false;
        _editorSelectedHoldEnd = false;
        _chart = chart;
        _editorStartupViewWarmupFrames = 0;
        if (_chartEditorMode)
            _projection.SongBaseBpm = _chart.MetadataBpm;
        _scoreSavedForCurrentRun = false;
        if (_chartEditorMode)
        {
            int materializedCount;
            using (new LoadTimingScope("editor_note_materialization"))
                materializedCount = MaterializeReconstructedEditorNotes(_chart);
            if (materializedCount > 0)
            {
                MarkEditorDirty();
                _statusMessage = $"Converted {materializedCount:N0} reconstructed notes into editable timeline notes.";
            }
        }
        using (new LoadTimingScope("chart_link_root_cache"))
            RebuildLinkRootMap();
        using (new LoadTimingScope("chart_link_adjacency_cache"))
            RebuildLinkAdjacencyCache();
        using (new LoadTimingScope("chart_tempo_map"))
            _tempo = new TempoMap(_chart);
        // Reconcile the runtime endpoint for gameplay as well as the editor.
        // Older/external charts can carry a Play Time header that was calculated
        // without accounting for a later tempo change. The editor previously
        // extended that stale duration to include the last playable note, while
        // gameplay trusted the shorter header and could end around the tempo
        // change. Keep both modes on the same effective chart endpoint; only the
        // editor needs its native Play End marker and dirty-state updates.
        var playRangeAdjustedOnLoad = ReconcilePlayTickAndPlayTime();
        if (_chartEditorMode)
            AresLoader.SynchronizePlayTickMarker(_chart);
        if (_chartEditorMode && playRangeAdjustedOnLoad)
        {
            MarkEditorDirty();
            _statusMessage = "Play End adjusted to match Play Time and the chart notes.";
        }
        // Refresh the BPM editor from the newly loaded chart, rather than leaving
        // the placeholder (or the previous chart's BPM) in the input field.
        _editorBpmInputText = _tempo.BpmAt(0).ToString("0.##", CultureInfo.InvariantCulture);
        _editorBpmInputFocused = false;
        _editorBpmInputReplaceOnNextKey = false;
        _editorBpmPlacementPending = false;
        _editorSelectedTempoEvent = null;
        _skinRuntime.SetPanelTracks(_chart, _tempo);
        _pauseSkinRuntime.SetPanelTracks(_chart, _tempo);
        _resultSkinRuntime.SetPanelTracks(_chart, _tempo);
        RefreshGameplaySkinSongMetadata();
        // Result artwork discovery/conversion is deferred until the result screen
        // opens; it is not needed for chart parsing or the first gameplay frame.
        using (new LoadTimingScope("chart_render_event_cache"))
            RebuildRenderEventCache();
        _simultaneousCountsCache.Clear();
        InvalidateLaneMeshCache();
        ClearEditorMetaStatsCache();
        _editorLevelEstimateCache.Clear();
        using (new LoadTimingScope("chart_gear_timeline"))
            _gear = new GearTimeline(_chart);
        _editorPreviewGearState = null;
        _editorPreviewLeftBankLocked = false;
        _editorPreviewRightBankLocked = false;
        _gameplayState = _gear.Initial;
        if (_chartEditorMode)
        {
            _editorPreviewGearState = CreateEditorPreviewInitialState();
            _gameplayState = _editorPreviewGearState.Copy();
            SyncEditorPreviewBankIndicators(_editorPreviewGearState);
            ResetEditorTimelineRouteHistory(_editorPreviewGearState);
        }
        using (new LoadTimingScope("chart_score_model"))
            BuildScoreModel();
        _hitEvents.Clear();
        _hitAnimations.Clear();
        _combo = 0;
        _maxCombo = 0;
        ResetJudgementCounts();
        _lastJudgement = string.Empty;
        _lastJudgementColor = Text;
        // Feedback rendering is tied to this Playfield's skin/GPU resources, not
        // to an individual chart. Keep its warmup when replacing a chart inside
        // the same editor session; a skin switch explicitly invalidates it.
        _selectedEventKey = null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorSelectedLinkRoot = null;
        _editorConnectorMode = false;
        _hoverBeatTick = null;
        _hoverTrack = null;
        _editorHoverCacheValid = false;
        _projection.SetTempo(_tempo);
        using (new LoadTimingScope("chart_projection_motion_paths"))
            _projection.RebuildPrecomputedNoteMotionPaths();
        _playSeconds = preservePlayback ? preservedPlaySeconds : 0;
        _autoSoundSeconds = preservePlayback ? preservedAutoSoundSeconds : 0;
        _skinIntroRemainingSeconds = 0;
        _skinOutroRemainingSeconds = 0;
        _skinIntroStarted = false;
        _skinOutroStarted = false;
        _playing = preservePlayback && preservedPlaying;
        _lastPlayableTick = CalculateLastPlayableTick();
        _lastPlayableTickReached = false;
        _playbackStartPending = preservePlayback && preservedPlaybackStartPending;
        _audioResyncPending = preservePlayback ? (!reuseCurrentAudio || preservedAudioResyncPending) : true;
        _audioStartedForCurrentRun = preservePlayback && reuseCurrentAudio && preservedAudioStartedForCurrentRun;
        // ARES/TSC opening can materialize reconstructed notes, reconcile the play
        // endpoint, and synchronize the native Play End marker. Those are part of
        // the opened chart's starting state, not unsaved user edits.
        if (_chartEditorMode)
            EstablishEditorDirtyBaselineAfterChartLoad();
    }

    private static bool AudioBytesEqual(byte[]? left, byte[]? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null) return left is null && right is null;
        return left.AsSpan().SequenceEqual(right);
    }
    private static string GetUniqueCompanionFileName(string directory, string stem, string extension)
    {
        var candidate = stem + extension;
        var suffix = 2;
        while (File.Exists(Path.Combine(directory, candidate)))
        {
            candidate = $"{stem}_{suffix}{extension}";
            suffix++;
        }
        return candidate;
    }

    public void SaveEditorChartAsTsc(string path, bool adoptOutputAsSource = false, bool writeSongJsonSidecar = true)
    {
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("No chart is open in Chart Editor.");

        ReportEditorExportProgress(0.04, "PREPARING TSC", Path.GetFileName(path));
        AresLoader.SynchronizePlayTickMarker(_chart);
        var activeDifficultyCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
        var fullTarget = PrepareEditorDifficultyExportPath(path, activeDifficultyCode);
        var targetDirectory = Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(targetDirectory);
        string? musicPathOverride = _chart.MusicPath;

        // For a standalone TSC, preserve its relative music resource when saving
        // into another directory. For an FPK, export the already-extracted audio
        // beside the new TSC so the result is independently loadable.
        if (_loadedMusicBytes is { Length: > 0 } || _editorMusicVolumePercent < 100)
        {
            var musicBytesForExport = GetEditorMusicBytesForExport()
                ?? throw new InvalidOperationException("Song audio is unavailable for export.");
            const string musicFileName = "music.opus";
            var musicDestination = Path.Combine(targetDirectory, musicFileName);
            File.WriteAllBytes(musicDestination, musicBytesForExport);
            musicPathOverride = musicFileName;
        }
        else if (!string.IsNullOrWhiteSpace(_chart.MusicPath) && !string.IsNullOrWhiteSpace(_loadedSourcePath) &&
                 !string.Equals(Path.GetExtension(_loadedSourcePath), ".fpk", StringComparison.OrdinalIgnoreCase))
        {
            var sourceDirectory = Path.GetDirectoryName(_loadedSourcePath) ?? Directory.GetCurrentDirectory();
            var sourceMusicPath = Path.GetFullPath(Path.Combine(sourceDirectory, _chart.MusicPath));
            if (File.Exists(sourceMusicPath))
            {
                var relativeMusic = _chart.MusicPath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
                var targetMusicPath = Path.GetFullPath(Path.Combine(targetDirectory, relativeMusic));
                var targetRoot = Path.GetFullPath(targetDirectory) + Path.DirectorySeparatorChar;
                if (!targetMusicPath.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
                    targetMusicPath = Path.Combine(targetDirectory, Path.GetFileName(_chart.MusicPath));
                if (!string.Equals(sourceMusicPath, targetMusicPath, StringComparison.OrdinalIgnoreCase) && File.Exists(targetMusicPath))
                {
                    var safeName = Path.GetFileName(_chart.MusicPath);
                    var safeStem = Path.GetFileNameWithoutExtension(fullTarget) + "_" + Path.GetFileNameWithoutExtension(safeName);
                    targetMusicPath = Path.Combine(targetDirectory, GetUniqueCompanionFileName(targetDirectory, safeStem, Path.GetExtension(safeName)));
                }
                if (!string.Equals(sourceMusicPath, targetMusicPath, StringComparison.OrdinalIgnoreCase) && !File.Exists(targetMusicPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(targetMusicPath) ?? targetDirectory);
                    File.Copy(sourceMusicPath, targetMusicPath);
                }
                if (File.Exists(targetMusicPath))
                    musicPathOverride = Path.GetRelativePath(targetDirectory, targetMusicPath).Replace('\\', '/');
            }
        }

        if (!string.IsNullOrWhiteSpace(_loadedSourcePath))
        {
            var sourceDirectory = GetSongAssetDirectoryForChartPath(_loadedSourcePath);
            if (!string.IsNullOrWhiteSpace(sourceDirectory) && Directory.Exists(sourceDirectory) &&
                !string.Equals(Path.GetFullPath(sourceDirectory), Path.GetFullPath(targetDirectory), StringComparison.OrdinalIgnoreCase))
            {
                foreach (var assetName in new[]
                {
                    "preview.opus", "album.png", "album.jpg", "album.jpeg", "album.webp", "album.gif", "album.bmp", "album_big.png", "video.webm", "video.mp4"
                })
                {
                    var sourceAsset = Path.Combine(sourceDirectory, assetName);
                    var targetAsset = Path.Combine(targetDirectory, assetName);
                    if (File.Exists(sourceAsset) && !File.Exists(targetAsset)) File.Copy(sourceAsset, targetAsset);
                }
            }
        }
        ReportEditorExportProgress(0.30, "PREPARING MEDIA", Path.GetFileName(path));
        WriteEditorSharedPreviewAsset(targetDirectory);
        WriteImportedArtworkForTemplate(targetDirectory, ChartBundleTemplate.Tsc);
        var originalMediaState = CaptureEditorChartMediaState(_chart);
        try
        {
            ApplyFixedMediaPaths(_chart, ChartBundleTemplate.Tsc);
            ReportEditorExportProgress(0.52, "WRITING CHART", Path.GetFileName(fullTarget));
            TscLoader.Save(fullTarget, _chart, musicPathOverride ?? "music.opus",
                includeJudgementWindows: _editorCustomJudgementWindowsEnabled,
                writeSongJsonSidecar: writeSongJsonSidecar);
        }
        finally
        {
            if (!adoptOutputAsSource)
                RestoreEditorChartMediaState(_chart, originalMediaState);
        }
        ReportEditorExportProgress(0.72, "WRITING METADATA", Path.GetFileName(fullTarget));
        if (writeSongJsonSidecar)
            UpdateExistingEditorSongJsonLevel(fullTarget, _chart, activeDifficultyCode);
        ApplyDifficultyFilePolicyInDirectory(targetDirectory, useAresFileNames: false);
        UpdateEditorExtraDifficultySongJson(fullTarget, createIfMissing: writeSongJsonSidecar);
        ReportEditorExportProgress(0.84, "UPDATING DIFFICULTIES", Path.GetFileName(fullTarget));
        var previewRangeSyncFailures = SynchronizePreviewRangeToSiblingChartFiles(fullTarget, activeDifficultyCode);

        if (adoptOutputAsSource)
        {
            _chart.MusicPath = "music.opus";
            _editorImportedSongAudio = false;
            _loadedSourcePath = fullTarget;
            _sourceName = Path.GetFileName(fullTarget);
            _lastLoadedSourceName = _sourceName;
            _editorDifficultyDiscoverySourcePath = fullTarget;
            CommitEditorDifficultyDeletionsInDirectory(targetDirectory, useAresFileNames: false);
            MarkActiveEditorDifficultySourceFile(activeDifficultyCode, fullTarget);
        }
        StoreActiveEditorDifficulty();
        if (adoptOutputAsSource)
            MarkEditorSaved();
        if (previewRangeSyncFailures.Count > 0)
            _statusMessage = "Chart saved, but preview timing could not be synchronized to: " +
                string.Join(", ", previewRangeSyncFailures);
    }

    public void SaveEditorSongJson(string path)
    {
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("No chart is open in Chart Editor.");

        ReportEditorExportProgress(0.05, "PREPARING JSON", Path.GetFileName(path));
        AresLoader.SynchronizePlayTickMarker(_chart);
        var fullTarget = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory());
        var isTsts = _editorBundleTemplate == ChartBundleTemplate.Tsts;
        ReportEditorExportProgress(0.55, "BUILDING METADATA", Path.GetFileName(fullTarget));
        var bytes = BuildSongJsonBytes(_chart, schema: 3, supportsSeries: !isTsts,
            musicPathOverride: isTsts ? "song.opus" : "music.opus");
        var json = JsonNode.Parse(bytes) as JsonObject
            ?? throw new InvalidDataException("Could not create song.json metadata.");
        if (!_editorExtraDifficultyEnabled)
            ApplyExtraDifficultyDisabledMetadata(json);
        ApplyDisabledDifficultyMetadata(json);
        if (isTsts)
        {
            json["schema"] = 3;
            json.Remove("series");
            json.Remove("album_big");
            json.Remove("music");
            json.Remove("preview");
            json.Remove("album");
        }
        ReportEditorExportProgress(0.86, "WRITING JSON", Path.GetFileName(fullTarget));
        File.WriteAllText(fullTarget,
            json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public void SaveEditorChartAsTscZip(string path)
    {
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("No chart is open in Chart Editor.");

        ReportEditorExportProgress(0.03, "PREPARING TSC BUNDLE", Path.GetFileName(path));
        var fullTarget = Path.GetFullPath(path);
        var targetDirectory = Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(targetDirectory);
        var staging = Path.Combine(Path.GetTempPath(), "TSC-TSC-zip-" + Guid.NewGuid().ToString("N"));
        var temporaryZip = fullTarget + ".tmp";
        Directory.CreateDirectory(staging);
        try
        {
            SyncSharedEditorMetadataToDifficultyStates();
            StoreActiveEditorDifficulty();
            var difficulty = GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
            // A chart loaded directly (without entering multi-difficulty mode) has
            // no cached difficulty states. Treat the open chart as the sole state
            // in that case so ordinary single-chart TSC ZIP exports still work.
            var candidateStates = _editorDifficultyStates.Count > 0
                ? _editorDifficultyStates.ToList()
                : new List<KeyValuePair<string, EditorDifficultyState>>
                {
                    new(difficulty, CaptureEditorDifficultyState(difficulty))
                };
            var includedStates = candidateStates
                .OrderBy(pair => Array.IndexOf(EditorDifficultyCodes, pair.Key))
                .Where(pair => ShouldIncludeEditorDifficultyInBundleExport(pair.Key, pair.Value))
                .ToList();
            if (includedStates.Count == 0)
                throw new InvalidOperationException("There are no supplied or authored difficulty charts to export.");

            ReportEditorExportProgress(0.16, "COLLECTING DIFFICULTIES", $"{includedStates.Count} charts");
            var includedCodes = includedStates.Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var activeIsIncluded = includedCodes.Contains(difficulty);
            var chartPath = Path.Combine(staging, GetTscDifficultyStem(difficulty) + ".tsc");
            // Save through the normal path first so shared audio and artwork are
            // staged exactly as they are for a regular TSC export. If the active
            // tab is only an unsupplied blank placeholder, its chart file and its
            // temporary metadata are removed below before the bundle is finalized.
            SaveEditorChartAsTsc(chartPath, adoptOutputAsSource: false, writeSongJsonSidecar: true);
            ReportEditorExportProgress(0.78, "PACKAGING DIFFICULTIES", $"{includedStates.Count} charts");
            var bundleMusicPath = (_loadedMusicBytes is { Length: > 0 } || _editorMusicVolumePercent < 100)
                ? "music.opus"
                : (string.IsNullOrWhiteSpace(_chart.MusicPath) ? "music.opus" : _chart.MusicPath.Replace('\\', '/'));

            foreach (var pair in includedStates)
            {
                var code = GetEditorDifficultyCode(pair.Key);
                if (string.Equals(code, difficulty, StringComparison.OrdinalIgnoreCase))
                    continue;
                var stateChart = pair.Value.Chart;
                var stateMedia = CaptureEditorChartMediaState(stateChart);
                try
                {
                    AresLoader.SynchronizePlayTickMarker(stateChart);
                    ApplyFixedMediaPaths(stateChart, ChartBundleTemplate.Tsc);
                    var statePath = Path.Combine(staging, GetTscDifficultyStem(code) + ".tsc");
                    TscLoader.Save(statePath, stateChart, bundleMusicPath,
                        includeJudgementWindows: IsEditorCustomJudgementWindowsEnabled(code),
                        writeSongJsonSidecar: false);
                }
                finally
                {
                    RestoreEditorChartMediaState(stateChart, stateMedia);
                }
            }

            if (!activeIsIncluded && File.Exists(chartPath))
                File.Delete(chartPath);

            // Preserve an existing Extra chart only when it is a real supplied
            // chart. The helper's fallback can find a sibling that wasn't loaded
            // into the active session, so register that file before rebuilding metadata.
            IncludeExistingExtraDifficultyInTscZip(staging, activeIsIncluded ? difficulty : "ez");
            AresChart? extraChartOutsideSession = null;
            var stagedExtraPath = Path.Combine(staging, "sc.tsc");
            if (!includedCodes.Contains("xt") && File.Exists(stagedExtraPath))
            {
                extraChartOutsideSession = TscLoader.Load(stagedExtraPath);
                includedCodes.Add("xt");
            }

            // Rebuild song.json from only the chart files that will actually ship.
            // This prevents sidecar updates from leaving difficulty levels for a
            // removed placeholder chart behind.
            ReportEditorExportProgress(0.89, "BUILDING BUNDLE METADATA", "song.json");
            var songJsonPath = Path.Combine(staging, "song.json");
            if (File.Exists(songJsonPath)) File.Delete(songJsonPath);
            foreach (var pair in includedStates)
            {
                var code = GetEditorDifficultyCode(pair.Key);
                var statePath = Path.Combine(staging, GetTscDifficultyStem(code) + ".tsc");
                if (!File.Exists(statePath))
                    continue;
                TscLoader.SaveSongJsonSidecar(statePath, pair.Value.Chart, bundleMusicPath,
                    supportsSeries: true, schema: 3,
                    includeJudgementWindows: IsEditorCustomJudgementWindowsEnabled(code));
            }
            if (extraChartOutsideSession is not null)
            {
                TscLoader.SaveSongJsonSidecar(stagedExtraPath, extraChartOutsideSession, bundleMusicPath,
                    supportsSeries: true, schema: 3,
                    includeJudgementWindows: IsEditorCustomJudgementWindowsEnabled("xt"));
            }
            if (File.Exists(songJsonPath))
            {
                var json = JsonNode.Parse(File.ReadAllText(songJsonPath)) as JsonObject
                    ?? throw new InvalidDataException("Could not create TSC ZIP song.json metadata.");
                foreach (var pair in includedStates)
                    ApplyEditorSongJsonLevel(json, pair.Value.Chart, GetEditorDifficultyCode(pair.Key));
                if (extraChartOutsideSession is not null)
                    ApplyEditorSongJsonLevel(json, extraChartOutsideSession, "xt");
                if (!_editorExtraDifficultyEnabled)
                    ApplyExtraDifficultyDisabledMetadata(json);
                else
                    ApplyExtraDifficultyEnabledMetadata(json,
                        includedStates.FirstOrDefault(pair => string.Equals(pair.Key, "xt", StringComparison.OrdinalIgnoreCase)).Value?.Chart,
                        activeIsIncluded && string.Equals(difficulty, "xt", StringComparison.OrdinalIgnoreCase) ? _chart : null);
                ApplyDisabledDifficultyMetadata(json);
                RemoveMissingDifficultyLevels(json);
                File.WriteAllText(songJsonPath, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
                    new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            ReportEditorExportProgress(0.94, "COMPRESSING BUNDLE", Path.GetFileName(fullTarget));
            if (File.Exists(temporaryZip))
                File.Delete(temporaryZip);
            var filesToPackage = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                .Where(file =>
                {
                    var chartCode = GetEditorDifficultyCodeFromChartFileName(file);
                    return chartCode is null || includedCodes.Contains(chartCode);
                })
                .ToList();
            using (var archive = ZipFile.Open(temporaryZip, ZipArchiveMode.Create))
            {
                for (var fileIndex = 0; fileIndex < filesToPackage.Count; fileIndex++)
                {
                    var file = filesToPackage[fileIndex];
                    var relative = Path.GetRelativePath(staging, file).Replace('\\', '/');
                    archive.CreateEntryFromFile(file, relative, CompressionLevel.Optimal);
                    ReportEditorExportProgress(0.94 + 0.04 * ((fileIndex + 1) / (double)Math.Max(1, filesToPackage.Count)),
                        "COMPRESSING TSC ZIP", $"{fileIndex + 1:N0}/{filesToPackage.Count:N0}: {relative}");
                }
            }
            File.Move(temporaryZip, fullTarget, overwrite: true);
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
            try { if (File.Exists(temporaryZip)) File.Delete(temporaryZip); } catch { }
        }
    }

    private void IncludeExistingExtraDifficultyInTscZip(string stagingDirectory, string activeDifficultyCode)
    {
        // If the active Extra chart is already present, no sidecar export is needed.
        // For another selected difficulty, carry a genuinely existing Extra chart
        // into the ZIP in TSC format.
        if (string.Equals(GetEditorDifficultyCode(activeDifficultyCode), "xt", StringComparison.OrdinalIgnoreCase) ||
            !IsEditorDifficultyEnabled("xt"))
            return;

        var outputPath = Path.Combine(stagingDirectory, "sc.tsc");
        if (File.Exists(outputPath))
            return;
        AresChart? extraChart = null;
        if (_editorDifficultyStates.TryGetValue("xt", out var extraState) &&
            ShouldIncludeEditorDifficultyInBundleExport("xt", extraState))
        {
            extraChart = extraState.Chart;
        }
        else
        {
            var logicalSource = StripEditorDisabledSuffix(_editorDifficultyDiscoverySourcePath ?? _loadedSourcePath ?? string.Empty);
            var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(logicalSource))
            {
                var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(logicalSource));
                if (!string.IsNullOrWhiteSpace(sourceDirectory) && Directory.Exists(sourceDirectory))
                    directories.Add(sourceDirectory);
                try
                {
                    var assetDirectory = GetSongAssetDirectoryForChartPath(logicalSource);
                    if (Directory.Exists(assetDirectory)) directories.Add(assetDirectory);
                }
                catch { /* A non-file source path simply has no sibling chart. */ }
            }

            var names = new[] { "sc.tsc", "xt.tsc", "extra.tsc", "secret.tsc", "sc.tsc.disabled", "xt.tsc.disabled", "extra.tsc.disabled", "secret.tsc.disabled" };
            foreach (var directory in directories)
            {
                var found = names.Select(name => Path.Combine(directory, name)).FirstOrDefault(File.Exists);
                if (found is null) continue;
                try
                {
                    extraChart = TscLoader.Load(found);
                    break;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException)
                {
                    // Ignore malformed sibling files and continue checking aliases.
                }
            }
        }

        if (extraChart is null)
            return;

        var originalMediaState = CaptureEditorChartMediaState(extraChart);
        try
        {
            AresLoader.SynchronizePlayTickMarker(extraChart);
            ApplyFixedMediaPaths(extraChart, ChartBundleTemplate.Tsc);
            TscLoader.Save(outputPath, extraChart, "music.opus",
                includeJudgementWindows: IsEditorCustomJudgementWindowsEnabled("xt"),
                writeSongJsonSidecar: true);
        }
        finally
        {
            RestoreEditorChartMediaState(extraChart, originalMediaState);
        }
    }

    public void SaveEditorChartAsAres(string path, bool adoptOutputAsSource = false)
    {
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("No chart is open in Chart Editor.");

        ReportEditorExportProgress(0.04, "PREPARING ARES", Path.GetFileName(path));
        AresLoader.SynchronizePlayTickMarker(_chart);
        var originalMediaState = CaptureEditorChartMediaState(_chart);
        var activeDifficultyCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
        var fullTarget = PrepareEditorDifficultyExportPath(path, activeDifficultyCode);
        var targetDirectory = Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory();
        Directory.CreateDirectory(targetDirectory);
        string? musicPathOverride = _chart.MusicPath;
        if (_editorBundleTemplate == ChartBundleTemplate.Bold)
        {
            if (_loadedMusicBytes is { Length: > 0 } || _editorMusicVolumePercent < 100)
            {
                var musicBytesForExport = GetEditorMusicBytesForExport()
                    ?? throw new InvalidOperationException("Song audio is unavailable for export.");
                File.WriteAllBytes(Path.Combine(targetDirectory, "music.opus"), musicBytesForExport);
                musicPathOverride = "music.opus";
            }
            else if (!string.IsNullOrWhiteSpace(_loadedSourcePath))
            {
                var sourceDirectory = Path.GetDirectoryName(_loadedSourcePath) ?? Directory.GetCurrentDirectory();
                var sourceMusicPath = Path.Combine(sourceDirectory, "music.opus");
                if (File.Exists(sourceMusicPath))
                {
                    var targetMusicPath = Path.Combine(targetDirectory, "music.opus");
                    if (!string.Equals(sourceMusicPath, targetMusicPath, StringComparison.OrdinalIgnoreCase))
                        File.Copy(sourceMusicPath, targetMusicPath, overwrite: true);
                    musicPathOverride = "music.opus";
                }
            }

            // Keep the fixed BOLD companion assets when exporting a loaded chart
            // to a different directory. Imported artwork below intentionally
            // replaces these copied assets when the user picked a new file.
            if (!string.IsNullOrWhiteSpace(_loadedSourcePath))
            {
                var sourceDirectory = GetSongAssetDirectoryForChartPath(_loadedSourcePath);
                if (Directory.Exists(sourceDirectory) &&
                    !string.Equals(Path.GetFullPath(sourceDirectory), Path.GetFullPath(targetDirectory), StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var assetName in new[] { "preview.opus", "album", "album_big" }.Concat(SongBackgroundVideoAssetNames)
                                 .Where(name => !_editorSharedVideoRemoved ||
                                     !SongBackgroundVideoAssetNames.Contains(name, StringComparer.OrdinalIgnoreCase)))
                    {
                        var sourceAsset = Path.Combine(sourceDirectory, assetName);
                        var targetAsset = Path.Combine(targetDirectory, assetName);
                        if (File.Exists(sourceAsset) && !File.Exists(targetAsset))
                            File.Copy(sourceAsset, targetAsset);
                    }
                }
            }
        }
        else if (_editorBundleTemplate == ChartBundleTemplate.Tsts)
        {
            if (_loadedMusicBytes is { Length: > 0 } || _editorMusicVolumePercent < 100)
            {
                // song.json is shared by all difficulty charts, so its music path
                // must remain stable when the user saves a second difficulty.
                var musicBytesForExport = GetEditorMusicBytesForExport()
                    ?? throw new InvalidOperationException("Song audio is unavailable for export.");
                var musicName = "song.opus";
                var musicDirectory = string.Equals(Path.GetFileName(targetDirectory), "charts", StringComparison.OrdinalIgnoreCase)
                    ? (Directory.GetParent(targetDirectory)?.FullName ?? targetDirectory) : targetDirectory;
                var musicPath = Path.Combine(musicDirectory, musicName);
                File.WriteAllBytes(musicPath, musicBytesForExport);
                musicPathOverride = musicName;
            }
            else if (!string.IsNullOrWhiteSpace(_chart.MusicPath) && !string.IsNullOrWhiteSpace(_loadedSourcePath))
            {
                var sourceDirectory = Path.GetDirectoryName(_loadedSourcePath) ?? Directory.GetCurrentDirectory();
                if (string.Equals(Path.GetFileName(sourceDirectory), "charts", StringComparison.OrdinalIgnoreCase))
                    sourceDirectory = Directory.GetParent(sourceDirectory)?.FullName ?? sourceDirectory;
                var sourceMusicPath = Path.GetFullPath(Path.Combine(sourceDirectory, "song.opus"));
                if (File.Exists(sourceMusicPath))
                {
                    var musicDirectory = string.Equals(Path.GetFileName(targetDirectory), "charts", StringComparison.OrdinalIgnoreCase)
                        ? (Directory.GetParent(targetDirectory)?.FullName ?? targetDirectory) : targetDirectory;
                    var targetMusicPath = Path.Combine(musicDirectory, "song.opus");
                    if (!string.Equals(sourceMusicPath, targetMusicPath, StringComparison.OrdinalIgnoreCase))
                        File.Copy(sourceMusicPath, targetMusicPath, overwrite: true);
                    musicPathOverride = Path.GetFileName(targetMusicPath);
                }
            }
            var assetTargetDirectory = string.Equals(Path.GetFileName(targetDirectory), "charts", StringComparison.OrdinalIgnoreCase)
                ? (Directory.GetParent(targetDirectory)?.FullName ?? targetDirectory) : targetDirectory;
            var assetSourceDirectory = GetTstsAssetSourceDirectory();
            var previewSource = FindTstsSourceAsset("preview.opus", assetSourceDirectory, "preview.opus", "preview.ogg", "preview.mp3", "preview.wav");
            if (previewSource is not null)
            {
                var previewTarget = Path.Combine(assetTargetDirectory, "preview.opus");
                if (!string.Equals(Path.GetFullPath(previewSource), Path.GetFullPath(previewTarget), StringComparison.OrdinalIgnoreCase))
                    CopyOrConvertTstsPreview(previewSource, previewTarget);
            }
            var coverSource = FindTstsSourceAsset("cover.webp", assetSourceDirectory, "cover.webp", "album.png", "album.jpg", "album.jpeg");
            if (coverSource is not null)
            {
                var coverTarget = Path.Combine(assetTargetDirectory, "cover.webp");
                if (!string.Equals(Path.GetFullPath(coverSource), Path.GetFullPath(coverTarget), StringComparison.OrdinalIgnoreCase))
                    CopyOrConvertTstsCover(coverSource, coverTarget);
            }
            var videoSource = _editorSharedVideoRemoved
                ? null
                : FindTstsSourceAsset(null, assetSourceDirectory, SongBackgroundVideoAssetNames);
            if (videoSource is not null)
            {
                var videoTarget = Path.Combine(assetTargetDirectory, Path.GetFileName(videoSource));
                if (!string.Equals(Path.GetFullPath(videoSource), Path.GetFullPath(videoTarget), StringComparison.OrdinalIgnoreCase))
                    File.Copy(videoSource, videoTarget, overwrite: true);
            }
        }

        ReportEditorExportProgress(0.34, "PREPARING MEDIA", Path.GetFileName(path));
        var previewTargetDirectory = targetDirectory;
        if (_editorBundleTemplate == ChartBundleTemplate.Tsts &&
            string.Equals(Path.GetFileName(targetDirectory), "charts", StringComparison.OrdinalIgnoreCase))
            previewTargetDirectory = Directory.GetParent(targetDirectory)?.FullName ?? targetDirectory;
        WriteEditorSharedPreviewAsset(previewTargetDirectory);

        if (_editorBundleTemplate == ChartBundleTemplate.Bold)
            WriteImportedArtworkForTemplate(targetDirectory, ChartBundleTemplate.Bold);
        else if (_editorBundleTemplate == ChartBundleTemplate.Tsts)
        {
            var assetTargetDirectory = string.Equals(Path.GetFileName(targetDirectory), "charts", StringComparison.OrdinalIgnoreCase)
                ? (Directory.GetParent(targetDirectory)?.FullName ?? targetDirectory) : targetDirectory;
            WriteImportedArtworkForTemplate(assetTargetDirectory, ChartBundleTemplate.Tsts);
        }

        try
        {
            ApplyFixedMediaPaths(_chart, _editorBundleTemplate);
            ReportEditorExportProgress(0.58, "WRITING ARES CHART", Path.GetFileName(fullTarget));
            AresWriter.Save(fullTarget, _chart, _loadedAresHeaderTemplate);
            if (_editorBundleTemplate == ChartBundleTemplate.Bold)
                TscLoader.SaveSongJsonSidecar(fullTarget, _chart, "music.opus", supportsSeries: true, schema: 3,
                    includeJudgementWindows: _editorCustomJudgementWindowsEnabled);
            else if (_editorBundleTemplate == ChartBundleTemplate.Tsts)
            {
                var rootDirectory = string.Equals(Path.GetFileName(targetDirectory), "charts", StringComparison.OrdinalIgnoreCase)
                    ? (Directory.GetParent(targetDirectory)?.FullName ?? targetDirectory) : targetDirectory;
                var sidecarPath = Path.Combine(rootDirectory, "song.json");
                TscLoader.SaveSongJsonSidecar(fullTarget, _chart, "song.opus", supportsSeries: false, schema: 3, sidecarPathOverride: sidecarPath, includeJudgementWindows: _editorCustomJudgementWindowsEnabled);
                if (File.Exists(sidecarPath) && JsonNode.Parse(File.ReadAllText(sidecarPath)) is JsonObject sidecar && sidecar.Remove("album_big"))
                    File.WriteAllText(sidecarPath, sidecar.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }
            ApplyFixedMediaPaths(_chart, _editorBundleTemplate);
        }
        finally
        {
            if (!adoptOutputAsSource)
                RestoreEditorChartMediaState(_chart, originalMediaState);
        }
        ReportEditorExportProgress(0.76, "WRITING METADATA", Path.GetFileName(fullTarget));
        UpdateExistingEditorSongJsonLevel(fullTarget, _chart, activeDifficultyCode);
        ApplyDifficultyFilePolicyInDirectory(targetDirectory, useAresFileNames: _editorBundleTemplate != ChartBundleTemplate.Tsc);
        UpdateEditorExtraDifficultySongJson(fullTarget, createIfMissing: _editorBundleTemplate != ChartBundleTemplate.Tsc);
        ReportEditorExportProgress(0.88, "SYNCHRONIZING DIFFICULTIES", Path.GetFileName(fullTarget));
        var previewRangeSyncFailures = SynchronizePreviewRangeToSiblingChartFiles(fullTarget, activeDifficultyCode);

        if (adoptOutputAsSource)
        {
            _loadedSourcePath = fullTarget;
            _sourceName = Path.GetFileName(fullTarget);
            _lastLoadedSourceName = _sourceName;
            _editorDifficultyDiscoverySourcePath = fullTarget;
            CommitEditorDifficultyDeletionsInDirectory(targetDirectory,
                useAresFileNames: _editorBundleTemplate != ChartBundleTemplate.Tsc);
            MarkActiveEditorDifficultySourceFile(activeDifficultyCode, fullTarget);
        }
        StoreActiveEditorDifficulty();
        if (adoptOutputAsSource)
            MarkEditorSaved();
        if (previewRangeSyncFailures.Count > 0)
            _statusMessage = "Chart saved, but preview timing could not be synchronized to: " +
                string.Join(", ", previewRangeSyncFailures);
    }

#if !TSC_PUBLISH
    public void SaveEditorChartAsFpk(string path, bool adoptOutputAsSource = false)
    {
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("No chart is open in Chart Editor.");

        ReportEditorExportProgress(0.04, "PREPARING FPK PACKAGE", Path.GetFileName(path));
        // FPK is an explicit export target even from a TSTS editing session.
        // Both TSTS and FPK exports preserve all authored ARES SuperFlick attributes,
        // including 80/90 for 2K -> 3K transitions.
        var fullTarget = Path.GetFullPath(path);
        if (_editorDifficultySessionActive)
        {
            SaveEditorDifficultySessionAsFpk(fullTarget, adoptOutputAsSource);
            if (adoptOutputAsSource)
                MarkEditorSaved();
            return;
        }

        ReportEditorExportProgress(0.16, "SERIALIZING CHART", Path.GetFileName(fullTarget));
        var chartBytes = AresWriter.BuildBytes(_chart, _loadedAresHeaderTemplate);
        FpkPackage? sourcePackage = null;
        var entries = new List<FpkWriteEntry>();
        var musicBytesForExport = GetEditorMusicBytesForExport();
        var isFpkSource = !string.IsNullOrWhiteSpace(_loadedSourcePath) &&
                          string.Equals(Path.GetExtension(_loadedSourcePath), ".fpk", StringComparison.OrdinalIgnoreCase) &&
                          File.Exists(_loadedSourcePath);

        if (isFpkSource)
        {
            sourcePackage = GetOrLoadFpkPackage(_loadedSourcePath!);
            var sourceChartEntryName = _loadedFpkChartName;
            if (string.IsNullOrWhiteSpace(sourceChartEntryName))
                throw new InvalidOperationException("The original FPK chart entry name is not available.");
            var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
            var targetChartEntryName = GetFpkExportChartEntryName(activeCode);

            var replaced = false;
            var sourceEntries = sourcePackage.Entries;
            var sourceEntryIndex = 0;
            foreach (var entry in sourceEntries)
            {
                sourceEntryIndex++;
                if (sourceEntryIndex == 1 || sourceEntryIndex % 8 == 0 || sourceEntryIndex == sourceEntries.Count)
                    ReportEditorExportProgress(0.18 + 0.42 * (sourceEntryIndex / (double)Math.Max(1, sourceEntries.Count)),
                        "COLLECTING FPK ASSETS", $"{sourceEntryIndex:N0}/{sourceEntries.Count:N0} entries");
                if (string.Equals(entry.Name, sourceChartEntryName, StringComparison.OrdinalIgnoreCase))
                {
                    replaced = true;
                    if (IsEditorDifficultyEnabled(activeCode))
                        entries.Add(new FpkWriteEntry(targetChartEntryName, chartBytes));
                }
                else if (!IsBundleMetadataEntry(entry.Name))
                {
                    if ((_editorImportedSongAudio || _editorSharedSongImportedAudio || _editorSharedMusicBytes is { Length: > 0 }) &&
                        string.Equals(Path.GetFileName(entry.Name), "music.opus", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var entryData = sourcePackage.Extract(entry);
                    var entryCode = GetEditorDifficultyCodeFromChartFileName(entry.Name);
                    if (entryCode is not null && !IsEditorDifficultyEnabled(entryCode))
                        continue;
                    if (entryCode is not null &&
                        !string.Equals(entryCode, activeCode, StringComparison.OrdinalIgnoreCase) &&
                        Path.GetExtension(StripEditorDisabledSuffix(entry.Name)).Equals(".ares", StringComparison.OrdinalIgnoreCase))
                    {
                        var siblingChart = AresLoader.LoadBytes(entryData);
                        siblingChart.PreviewStartMilliseconds = _chart.HasPreviewRange ? _chart.PreviewStartMilliseconds : null;
                        siblingChart.PreviewEndMilliseconds = _chart.HasPreviewRange ? _chart.PreviewEndMilliseconds : null;
                        entryData = AresWriter.BuildBytes(siblingChart);
                    }
                    var outputName = entryCode is not null &&
                                     string.Equals(Path.GetExtension(StripEditorDisabledSuffix(entry.Name)), ".ares", StringComparison.OrdinalIgnoreCase)
                        ? StripEditorDisabledSuffix(entry.Name)
                        : entry.Name;
                    if (!string.Equals(outputName, entry.Name, StringComparison.OrdinalIgnoreCase))
                        entries.Add(new FpkWriteEntry(outputName, entryData));
                    else
                        entries.Add(new FpkWriteEntry(entry.Name, entryData));
                }
            }

            if (!replaced)
                throw new InvalidDataException($"The source FPK no longer contains the selected chart: {sourceChartEntryName}");
        }
        else
        {
            var sourcePath = _loadedSourcePath;
            var chartEntryName = GetFpkChartEntryName(sourcePath, _sourceName);
            var activeCodeForName = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
            chartEntryName = GetFpkExportChartEntryName(activeCodeForName);
            var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
            if (IsEditorDifficultyEnabled(activeCode))
                entries.Add(new FpkWriteEntry(chartEntryName, chartBytes));

            // Preserve well-known song artwork sidecars when exporting a standalone
            // ARES file from a folder, without pulling unrelated files into the bundle.
            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                var sourceDirectory = GetSongAssetDirectoryForChartPath(sourcePath);
                if (!string.IsNullOrWhiteSpace(sourceDirectory) && Directory.Exists(sourceDirectory))
                {
                    foreach (var file in Directory.EnumerateFiles(sourceDirectory)
                                 .Where(f => Path.GetFileNameWithoutExtension(f).Equals("album", StringComparison.OrdinalIgnoreCase) ||
                                             Path.GetFileNameWithoutExtension(f).Equals("album_big", StringComparison.OrdinalIgnoreCase) ||
                                             Path.GetFileName(f).Equals("preview.opus", StringComparison.OrdinalIgnoreCase) ||
                                             (!_editorSharedVideoRemoved &&
                                              SongBackgroundVideoAssetNames.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase))))
                    {
                        var name = Path.GetFileName(file);
                        if (entries.All(e => !string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)))
                            entries.Add(new FpkWriteEntry(name, File.ReadAllBytes(file)));
                    }
                }
            }
        }

        // The single-chart source-FPK path may skip the existing music.opus while
        // copying entries, because shared music bytes are present even when the
        // audio was not changed. Always add those bytes back exactly once, using
        // the root-level name that the generated song.json references.
        if (musicBytesForExport is { Length: > 0 })
        {
            entries.RemoveAll(entry => string.Equals(Path.GetFileName(entry.Name), "music.opus", StringComparison.OrdinalIgnoreCase));
            entries.Add(new FpkWriteEntry("music.opus", musicBytesForExport.ToArray()));
        }

        if (_editorSharedVideoBytes is { Length: > 0 } importedVideo)
        {
            entries.RemoveAll(entry => SongBackgroundVideoAssetNames.Contains(Path.GetFileName(entry.Name), StringComparer.OrdinalIgnoreCase));
            entries.Add(new FpkWriteEntry(GetEditorSharedVideoAssetName(), importedVideo.ToArray()));
        }
        else if (_editorSharedVideoRemoved)
        {
            entries.RemoveAll(entry => SongBackgroundVideoAssetNames.Contains(Path.GetFileName(entry.Name), StringComparer.OrdinalIgnoreCase));
        }

        var originalMediaState = CaptureEditorChartMediaState(_chart);
        try
        {
            ApplyFixedMediaPaths(_chart, ChartBundleTemplate.Bold);
            var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
            _bundleJudgementWindows[activeCode] = GetJudgementWindows(_chart);
            _bundleSeries = _chart.Series;
            if (_editorSharedAlbumBytes is { Length: > 0 })
            {
                entries.RemoveAll(entry => string.Equals(Path.GetFileName(entry.Name), "album", StringComparison.OrdinalIgnoreCase));
                entries.Add(new FpkWriteEntry("album", _editorSharedAlbumBytes.ToArray()));
            }
            if (_editorSharedAlbumBigBytes is { Length: > 0 })
            {
                entries.RemoveAll(entry => string.Equals(Path.GetFileName(entry.Name), "album_big", StringComparison.OrdinalIgnoreCase));
                entries.Add(new FpkWriteEntry("album_big", _editorSharedAlbumBigBytes.ToArray()));
            }
            ReportEditorExportProgress(0.72, "BUILDING PACKAGE METADATA", entries.Count.ToString(CultureInfo.InvariantCulture) + " entries");
            ReplaceEditorSharedPreviewEntry(entries);
            entries.RemoveAll(entry => IsBundleMetadataEntry(entry.Name));
            entries.Add(new FpkWriteEntry("tsc_metadata.ini", Encoding.UTF8.GetBytes(BuildBundleMetadataIni())));
            entries.RemoveAll(entry => string.Equals(Path.GetFileName(entry.Name), "song.json", StringComparison.OrdinalIgnoreCase));
            var exportedScChartExists = entries.Any(entry => IsScChartEntryName(entry.Name));
            entries.Add(new FpkWriteEntry("song.json", BuildSongJsonBytes(_chart, schema: 3, supportsSeries: true,
                musicPathOverride: musicBytesForExport is { Length: > 0 } ? "music.opus" : _chart.MusicPath,
                hasScChartInBundle: exportedScChartExists)));
            ReportEditorExportProgress(0.86, "COMPRESSING FPK", Path.GetFileName(fullTarget));
            FpkWriter.Save(fullTarget, entries, sourcePackage, (fraction, stage) =>
                ReportEditorExportProgress(0.86 + 0.12 * fraction, stage, Path.GetFileName(fullTarget)));
            InvalidateFpkPackageCache(fullTarget);
            if (string.Equals(_loadedSourcePath, fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                _loadedFpkPackage = null;
                _loadedFpkSongJsonBytes = null;
                _loadedFpkSongJsonLoaded = false;
            }
        }
        finally
        {
            if (!adoptOutputAsSource)
                RestoreEditorChartMediaState(_chart, originalMediaState);
        }
        StoreActiveEditorDifficulty();
        if (adoptOutputAsSource)
            MarkEditorSaved();
    }

    private void SaveEditorDifficultySessionAsFpk(string fullTarget, bool adoptOutputAsSource = false)
    {
        if (_chart is null)
            throw new InvalidOperationException("No active chart.");

        SyncSharedEditorMetadataToDifficultyStates();
        StoreActiveEditorDifficulty();
        var states = _editorDifficultyStates
            .OrderBy(state => Array.IndexOf(EditorDifficultyCodes, state.Key))
            .ToList();
        var exportableStates = states
            .Where(state => ShouldIncludeEditorDifficultyInBundleExport(state.Key, state.Value))
            .ToList();
        if (exportableStates.Count == 0)
            throw new InvalidOperationException("There are no supplied or authored difficulty charts to export.");

        var exportableCodes = exportableStates.Select(state => state.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sourcePath = _editorDifficultyDiscoverySourcePath ?? _loadedSourcePath;
        var sourceIsFpk = !string.IsNullOrWhiteSpace(sourcePath) &&
                          string.Equals(Path.GetExtension(sourcePath), ".fpk", StringComparison.OrdinalIgnoreCase) &&
                          File.Exists(sourcePath);
        FpkPackage? sourcePackage = sourceIsFpk ? GetOrLoadFpkPackage(sourcePath!) : null;
        var entries = new List<FpkWriteEntry>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exportedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sourceMusic = sourcePackage?.FindMusic();

        void AddEntry(string name, byte[] data)
        {
            if (usedNames.Add(name))
                entries.Add(new FpkWriteEntry(name, data));
        }

        if (sourcePackage is not null)
        {
            var sourceEntries = sourcePackage.Entries;
            var sourceEntryIndex = 0;
            foreach (var entry in sourceEntries)
            {
                sourceEntryIndex++;
                if (sourceEntryIndex == 1 || sourceEntryIndex % 8 == 0 || sourceEntryIndex == sourceEntries.Count)
                    ReportEditorExportProgress(0.12 + 0.38 * (sourceEntryIndex / (double)Math.Max(1, sourceEntries.Count)),
                        "COLLECTING FPK ASSETS", $"{sourceEntryIndex:N0}/{sourceEntries.Count:N0} entries");
                if (IsBundleMetadataEntry(entry.Name))
                    continue;
                if (sourceMusic is not null && string.Equals(entry.Name, sourceMusic.Name, StringComparison.OrdinalIgnoreCase) &&
                    (_editorSharedSongImportedAudio || _editorSharedMusicBytes is { Length: > 0 }))
                {
                    // The song audio is emitted once below as a correctly named Opus resource.
                    continue;
                }

                var state = states.FirstOrDefault(candidate =>
                    !string.IsNullOrWhiteSpace(candidate.Value.FpkChartName) &&
                    string.Equals(candidate.Value.FpkChartName, entry.Name, StringComparison.OrdinalIgnoreCase));
                if (state.Value is not null && string.Equals(Path.GetExtension(StripEditorDisabledSuffix(entry.Name)), ".ares", StringComparison.OrdinalIgnoreCase))
                {
                    exportedCodes.Add(state.Key);
                    if (exportableCodes.Contains(state.Key))
                    {
                        var targetName = GetFpkExportChartEntryName(state.Key);
                        AddEntry(targetName, AresWriter.BuildBytes(state.Value.Chart, state.Value.AresHeaderTemplate));
                    }
                }
                else
                {
                    var code = GetEditorDifficultyCodeFromChartFileName(entry.Name);
                    var isChart = code is not null &&
                                  string.Equals(Path.GetExtension(StripEditorDisabledSuffix(entry.Name)), ".ares", StringComparison.OrdinalIgnoreCase);
                    if (isChart && !IsEditorDifficultyEnabled(code))
                        continue;
                    var outputName = isChart ? StripEditorDisabledSuffix(entry.Name) : entry.Name;
                    AddEntry(outputName, sourcePackage.Extract(entry));
                }
            }
        }

        var stateIndex = 0;
        foreach (var state in states)
        {
            stateIndex++;
            ReportEditorExportProgress(0.52 + 0.10 * (stateIndex / (double)Math.Max(1, states.Count)),
                "SERIALIZING DIFFICULTIES", state.Key);
            if (exportedCodes.Contains(state.Key))
                continue;
            exportedCodes.Add(state.Key);
            if (exportableCodes.Contains(state.Key))
            {
                var targetName = GetFpkExportChartEntryName(state.Key);
                AddEntry(targetName, AresWriter.BuildBytes(state.Value.Chart, state.Value.AresHeaderTemplate));
            }
        }

        var musicBytes = GetEditorMusicBytesForExport();
        var sessionMusicBytes = GetEditorSessionOriginalMusicBytes();
        if (musicBytes is { Length: > 0 })
            AddEntry("music.opus", musicBytes.ToArray());

        // Bring the well-known artwork sidecars into newly created FPKs. Existing
        // package artwork is already preserved by the source-package path above.
        if (sourcePackage is null && !string.IsNullOrWhiteSpace(sourcePath))
        {
            var sourceDirectory = GetSongAssetDirectoryForChartPath(sourcePath);
            if (!string.IsNullOrWhiteSpace(sourceDirectory) && Directory.Exists(sourceDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(sourceDirectory)
                             .Where(file => Path.GetFileNameWithoutExtension(file).Equals("album", StringComparison.OrdinalIgnoreCase) ||
                                            Path.GetFileNameWithoutExtension(file).Equals("album_big", StringComparison.OrdinalIgnoreCase) ||
                                            Path.GetFileName(file).Equals("preview.opus", StringComparison.OrdinalIgnoreCase) ||
                                            (!_editorSharedVideoRemoved &&
                                             SongBackgroundVideoAssetNames.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase))))
                    AddEntry(Path.GetFileName(file), File.ReadAllBytes(file));
            }
        }

        _bundleSeries = _chart.Series;
        if (_editorSharedAlbumBytes is { Length: > 0 })
        {
            entries.RemoveAll(entry => string.Equals(Path.GetFileName(entry.Name), "album", StringComparison.OrdinalIgnoreCase));
            usedNames.Remove("album");
            AddEntry("album", _editorSharedAlbumBytes.ToArray());
        }
        if (_editorSharedAlbumBigBytes is { Length: > 0 })
        {
            entries.RemoveAll(entry => string.Equals(Path.GetFileName(entry.Name), "album_big", StringComparison.OrdinalIgnoreCase));
            usedNames.Remove("album_big");
            AddEntry("album_big", _editorSharedAlbumBigBytes.ToArray());
        }
        if (_editorSharedVideoBytes is { Length: > 0 })
        {
            entries.RemoveAll(entry => SongBackgroundVideoAssetNames.Contains(Path.GetFileName(entry.Name), StringComparer.OrdinalIgnoreCase));
            foreach (var videoName in SongBackgroundVideoAssetNames) usedNames.Remove(videoName);
            AddEntry(GetEditorSharedVideoAssetName(), _editorSharedVideoBytes.ToArray());
        }
        else if (_editorSharedVideoRemoved)
        {
            entries.RemoveAll(entry => SongBackgroundVideoAssetNames.Contains(Path.GetFileName(entry.Name), StringComparer.OrdinalIgnoreCase));
            foreach (var videoName in SongBackgroundVideoAssetNames) usedNames.Remove(videoName);
        }
        ReplaceEditorSharedPreviewEntry(entries);
        var originalMediaStates = exportableStates
            .Select(state => (Chart: state.Value.Chart, Media: CaptureEditorChartMediaState(state.Value.Chart)))
            .ToList();
        try
        {
            foreach (var state in exportableStates)
            {
                ApplyFixedMediaPaths(state.Value.Chart, ChartBundleTemplate.Bold);
                _bundleJudgementWindows[state.Key] = GetJudgementWindows(state.Value.Chart);
            }
            AddOrReplaceBundleMetadataEntry(entries, BuildBundleMetadataIni());
            entries.RemoveAll(entry => string.Equals(Path.GetFileName(entry.Name), "song.json", StringComparison.OrdinalIgnoreCase));
            entries.Add(new FpkWriteEntry("song.json", BuildSongJsonBytesForStates(
                exportableStates.Where(state => _editorExtraDifficultyEnabled || !string.Equals(state.Key, "xt", StringComparison.OrdinalIgnoreCase))
                    .Select(state => state.Value), exportableStates.First().Value.Chart, schema: 3, supportsSeries: true,
                musicPathOverride: musicBytes is { Length: > 0 } ? "music.opus" : _chart.MusicPath)));
            ReportEditorExportProgress(0.82, "COMPRESSING FPK", Path.GetFileName(fullTarget));
            FpkWriter.Save(fullTarget, entries, sourcePackage, (fraction, stage) =>
                ReportEditorExportProgress(0.82 + 0.16 * fraction, stage, Path.GetFileName(fullTarget)));
            InvalidateFpkPackageCache(fullTarget);
            if (string.Equals(_loadedSourcePath, fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                _loadedFpkPackage = null;
                _loadedFpkSongJsonBytes = null;
                _loadedFpkSongJsonLoaded = false;
            }
        }
        finally
        {
            if (!adoptOutputAsSource)
            {
                foreach (var snapshot in originalMediaStates)
                    RestoreEditorChartMediaState(snapshot.Chart, snapshot.Media);
            }
        }

        if (adoptOutputAsSource)
        {
            FinalizeEditorDifficultyDeletions();
            foreach (var state in states)
            {
                if (_editorCommittedDeletedDifficultyCodes.Contains(state.Key))
                    continue;
                if (!exportableCodes.Contains(state.Key))
                {
                    state.Value.HasSourceChart = false;
                    state.Value.FpkChartName = null;
                    continue;
                }
                state.Value.SourcePath = fullTarget;
                state.Value.HasSourceChart = true;
                state.Value.FpkChartName = GetFpkExportChartEntryName(state.Key);
                state.Value.SourceName = state.Value.FpkChartName;
                state.Value.MusicBytes = sessionMusicBytes?.ToArray();
                state.Value.ImportedSongAudio = false;
                state.Value.AresHeaderTemplate = AresWriter.BuildBytes(state.Value.Chart, state.Value.AresHeaderTemplate)
                    .AsSpan(0, 28).ToArray();
            }
            _loadedSourcePath = fullTarget;
            _editorDifficultyDiscoverySourcePath = fullTarget;
            var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
            _loadedFpkChartName = exportableCodes.Contains(activeCode) ? GetFpkExportChartEntryName(activeCode) : null;
            _sourceName = _loadedFpkChartName is null ? GetFpkExportChartEntryName(activeCode) : Path.GetFileName(_loadedFpkChartName);
            _lastLoadedSourceName = _sourceName;
            _editorSharedMusicBytes = sessionMusicBytes?.ToArray();
            _editorSharedSongImportedAudio = false;
            _editorImportedSongAudio = false;
        }
        StoreActiveEditorDifficulty();
    }

#endif

    private static bool IsScChartEntryName(string name)
    {
        var extension = Path.GetExtension(name);
        if (!extension.Equals(".ares", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".tsc", StringComparison.OrdinalIgnoreCase))
            return false;
        var stem = Path.GetFileNameWithoutExtension(name).Trim().ToLowerInvariant();
        if (stem.StartsWith("pattern_", StringComparison.Ordinal))
            stem = stem[8..];
        return stem is "sc" or "xt" or "extra" or "secret";
    }

    private byte[] BuildSongJsonBytes(AresChart chart, int schema, bool supportsSeries,
        string? musicPathOverride = null, bool hasScChartInBundle = false)
    {
        var directory = Path.Combine(Path.GetTempPath(), "TSC-songjson-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var chartPath = Path.Combine(directory, "pattern_" + GetEditorDifficultyCode(chart.Difficulty, _sourceName) + ".ares");
            if (hasScChartInBundle)
                File.WriteAllBytes(Path.Combine(directory, "sc.ares"), Array.Empty<byte>());
            TscLoader.SaveSongJsonSidecar(chartPath, chart, musicPathOverride ?? chart.MusicPath, supportsSeries, schema,
                includeJudgementWindows: IsEditorCustomJudgementWindowsEnabled(GetEditorDifficultyCode(chart.Difficulty, _sourceName)));
            var generated = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "song.json"))) as JsonObject
                ?? throw new InvalidDataException("Could not build bundle song.json metadata.");
            ApplyEditorSongJsonLevel(generated, chart, GetEditorDifficultyCode(chart.Difficulty, _sourceName));
            if (!_editorExtraDifficultyEnabled)
                ApplyExtraDifficultyDisabledMetadata(generated);
            else
                ApplyExtraDifficultyEnabledMetadata(generated,
                    _editorDifficultyStates.TryGetValue("xt", out var extraState) ? extraState.Chart : null,
                    GetEditorDifficultyCode(chart.Difficulty, _sourceName) == "xt" ? chart : null);
            ApplyDisabledDifficultyMetadata(generated);
            return Encoding.UTF8.GetBytes(generated.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private byte[] BuildSongJsonBytesForStates(IEnumerable<EditorDifficultyState> difficultyStates, AresChart fallbackChart,
        int schema, bool supportsSeries, string? musicPathOverride)
    {
        var directory = Path.Combine(Path.GetTempPath(), "TSC-songjson-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var states = difficultyStates
                .Where(state => _editorExtraDifficultyEnabled || GetEditorDifficultyCode(state.Chart.Difficulty, state.SourceName) != "xt")
                .Where(state => ShouldIncludeEditorDifficultyInBundleExport(
                    GetEditorDifficultyCode(state.Chart.Difficulty, state.SourceName), state))
                .ToList();
            if (states.Count == 0)
                throw new InvalidOperationException("There are no supplied or authored difficulty charts to export.");
            // Create path placeholders first so sc_passcode detection sees the
            // complete set of difficulty charts, independent of save iteration order.
            foreach (var state in states)
            {
                var code = GetEditorDifficultyCode(state.Chart.Difficulty, state.SourceName);
                File.WriteAllBytes(Path.Combine(directory, $"pattern_{code}.ares"), Array.Empty<byte>());
            }
            foreach (var state in states)
            {
                var code = GetEditorDifficultyCode(state.Chart.Difficulty, state.SourceName);
                TscLoader.SaveSongJsonSidecar(Path.Combine(directory, $"pattern_{code}.ares"), state.Chart,
                    musicPathOverride ?? state.Chart.MusicPath, supportsSeries, schema,
                    includeJudgementWindows: IsEditorCustomJudgementWindowsEnabled(code));
            }
            var generated = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "song.json"))) as JsonObject
                ?? throw new InvalidDataException("Could not build bundle song.json metadata.");
            foreach (var state in states)
                ApplyEditorSongJsonLevel(generated, state.Chart, GetEditorDifficultyCode(state.Chart.Difficulty, state.SourceName));
            if (!_editorExtraDifficultyEnabled)
                ApplyExtraDifficultyDisabledMetadata(generated);
            else
                ApplyExtraDifficultyEnabledMetadata(generated,
                    _editorDifficultyStates.TryGetValue("xt", out var extraState) ? extraState.Chart : null,
                    GetEditorDifficultyCode(fallbackChart.Difficulty, _sourceName) == "xt" ? fallbackChart : null);
            ApplyDisabledDifficultyMetadata(generated);
            return Encoding.UTF8.GetBytes(generated.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    public bool HasSavedTstsBundle => !string.IsNullOrWhiteSpace(_loadedTstsBundlePath) && File.Exists(_loadedTstsBundlePath);
    public bool HasLoadedBundleFile => !string.IsNullOrWhiteSpace(_loadedTstsBundlePath) ||
        (!string.IsNullOrWhiteSpace(_loadedSourcePath) &&
         (string.Equals(Path.GetExtension(_loadedSourcePath), ".fpk", StringComparison.OrdinalIgnoreCase) ||
          string.Equals(Path.GetExtension(_loadedSourcePath), ".tsts", StringComparison.OrdinalIgnoreCase)));
    public string? CurrentBundlePath => HasSavedTstsBundle ? _loadedTstsBundlePath :
        (!string.IsNullOrWhiteSpace(_loadedSourcePath) && string.Equals(Path.GetExtension(_loadedSourcePath), ".fpk", StringComparison.OrdinalIgnoreCase) ? _loadedSourcePath : null);
    public string SuggestedTstsFileName => (string.IsNullOrWhiteSpace(_chart?.Name) ? "song" : SafeFileStem(_chart.Name!)) + ".tsts";
    public string SuggestedTscZipFileName => (string.IsNullOrWhiteSpace(_chart?.Name) ? "song" : SafeFileStem(_chart.Name!)) + ".zip";

    private static string? FindExistingTstsExtraChartFile(string? sourceDirectory)
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(sourceDirectory) && Directory.Exists(sourceDirectory))
        {
            directories.Add(sourceDirectory);
            var charts = Path.Combine(sourceDirectory, "charts");
            if (Directory.Exists(charts)) directories.Add(charts);
        }
        if (!string.IsNullOrWhiteSpace(sourceDirectory) &&
            string.Equals(Path.GetFileName(sourceDirectory), "charts", StringComparison.OrdinalIgnoreCase))
            directories.Add(sourceDirectory);
        var names = new[] { "sc.ares", "xt.ares", "extra.ares", "secret.ares" };
        foreach (var directory in directories)
        foreach (var name in names)
        {
            var path = Path.Combine(directory, name);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static string SafeFileStem(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "song" : cleaned;
    }

    public void SaveEditorChartAsTsts(string path, bool adoptOutputAsSource = false, bool markSaved = true, bool includeUnsourcedDifficultiesForRecovery = false, bool updateStatusMessage = true)
    {
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("No chart is open in Chart Editor.");
        ReportEditorExportProgress(0.04, "PREPARING TSTS BUNDLE", Path.GetFileName(path));
        SyncSharedEditorMetadataToDifficultyStates();
        StoreActiveEditorDifficulty();
        var originalMediaStates = _editorDifficultyStates.Values
            .Select(state => state.Chart)
            .Append(_chart)
            .Distinct()
            .Select(chart => (Chart: chart, Media: CaptureEditorChartMediaState(chart)))
            .ToList();
        var fullTarget = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullTarget) ?? Directory.GetCurrentDirectory());
        var staging = TscTemporaryStorage.CreateOwnedDirectory("TSC-TSTS-save-");
        var chartsDirectory = Path.Combine(staging, "charts");
        var previousWorkingDirectory = _tstsWorkingDirectory;
        try
        {
            Directory.CreateDirectory(chartsDirectory);
            var states = _editorDifficultyStates.Count > 0
                ? _editorDifficultyStates.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, EditorDifficultyState>(StringComparer.OrdinalIgnoreCase)
                {
                    [GetEditorDifficultyCode(_chart.Difficulty, _sourceName)] = new EditorDifficultyState { Chart = _chart, SourceName = _sourceName ?? "ex.ares", AresHeaderTemplate = _loadedAresHeaderTemplate }
                };
            var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
            states.TryGetValue(activeCode, out var previousActiveState);
            states[activeCode] = new EditorDifficultyState
            {
                Chart = _chart,
                SourcePath = previousActiveState?.SourcePath ?? _loadedSourcePath,
                SourceName = _sourceName ?? GetAresFileNameForTemplate(activeCode, ChartBundleTemplate.Tsts),
                FpkChartName = previousActiveState?.FpkChartName ?? _loadedFpkChartName,
                HasSourceChart = previousActiveState?.HasSourceChart ??
                    (!string.IsNullOrWhiteSpace(_loadedSourcePath) && File.Exists(_loadedSourcePath)),
                ImportedSongAudio = previousActiveState?.ImportedSongAudio ?? _editorImportedSongAudio,
                AresHeaderTemplate = _loadedAresHeaderTemplate,
                MusicBytes = _editorSharedMusicBytes ?? _loadedMusicBytes
            };
            var exportableStates = states
                .Where(pair => ShouldIncludeEditorDifficultyInBundleExport(pair.Key, pair.Value) ||
                    (includeUnsourcedDifficultiesForRecovery &&
                     !pair.Value.HasSourceChart &&
                     !_editorDeletedDifficultyCodes.Contains(pair.Key) &&
                     !_editorCommittedDeletedDifficultyCodes.Contains(pair.Key)))
                .ToList();
            if (exportableStates.Count == 0)
                throw new InvalidOperationException("There are no supplied or authored difficulty charts to export.");
            ReportEditorExportProgress(0.18, "COLLECTING DIFFICULTIES", $"{exportableStates.Count} charts");
            var exportableCodes = exportableStates.Select(pair => pair.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var musicBytes = GetEditorMusicBytesForExport();
            if (musicBytes is not { Length: > 0 } && _editorMusicVolumePercent == 100)
                musicBytes = exportableStates.Select(pair => pair.Value.MusicBytes).FirstOrDefault(bytes => bytes is { Length: > 0 });
            var sessionMusicBytes = GetEditorSessionOriginalMusicBytes();
            var hasBundledMusic = musicBytes is { Length: > 0 };
            var sourceDirectory = GetTstsAssetSourceDirectory();
            var previewHint = exportableStates.Select(pair => pair.Value.Chart.PreviewPath).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            var albumHint = exportableStates.Select(pair => pair.Value.Chart.AlbumPath).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            var previewSource = FindTstsSourceAsset(previewHint, sourceDirectory, "preview.opus", "preview.ogg", "preview.mp3", "preview.wav");
            var coverSource = FindTstsSourceAsset(albumHint, sourceDirectory, "cover.webp", "album.png", "album.jpg", "album.jpeg");
            var previewOutput = Path.Combine(staging, "preview.opus");
            var coverOutput = Path.Combine(staging, "cover.webp");
            if (hasBundledMusic)
                File.WriteAllBytes(Path.Combine(staging, "song.opus"), musicBytes!);
            if (_editorSharedPreviewBytes is { Length: > 0 })
                File.WriteAllBytes(previewOutput, _editorSharedPreviewBytes);
            else if (previewSource is not null)
                CopyOrConvertTstsPreview(previewSource, previewOutput);
            if (coverSource is not null)
                CopyOrConvertTstsCover(coverSource, coverOutput);
            if (_editorSharedAlbumBytes is { Length: > 0 })
                WriteImportedTstsCover(_editorSharedAlbumBytes, coverOutput);
            foreach (var videoName in SongBackgroundVideoAssetNames)
            {
                var staleVideo = Path.Combine(staging, videoName);
                if (File.Exists(staleVideo)) File.Delete(staleVideo);
            }
            var videoSource = _editorSharedVideoRemoved
                ? null
                : FindTstsSourceAsset(null, sourceDirectory, SongBackgroundVideoAssetNames);
            if (_editorSharedVideoBytes is { Length: > 0 } sharedVideo)
            {
                File.WriteAllBytes(Path.Combine(staging, GetEditorSharedVideoAssetName()), sharedVideo);
            }
            else if (videoSource is not null)
            {
                var videoOutput = Path.Combine(staging, Path.GetFileName(videoSource));
                if (!string.Equals(Path.GetFullPath(videoSource), Path.GetFullPath(videoOutput), StringComparison.OrdinalIgnoreCase))
                    File.Copy(videoSource, videoOutput, overwrite: true);
            }

            ReportEditorExportProgress(0.44, "PREPARING SONG MEDIA", Path.GetFileName(fullTarget));
            var chartIndex = 0;
            foreach (var pair in exportableStates)
            {
                chartIndex++;
                ReportEditorExportProgress(0.44 + 0.18 * (chartIndex / (double)Math.Max(1, exportableStates.Count)),
                    "WRITING DIFFICULTY CHARTS", $"{pair.Key} ({chartIndex}/{exportableStates.Count})");
                var chart = pair.Value.Chart;
                chart.Series = null;
                chart.MusicPath = "song.opus";
                chart.PreviewPath = "preview.opus";
                chart.AlbumPath = "cover.webp";
                chart.AlbumBigPath = null;
                var chartFileName = GetTstsExportChartFileName(pair.Key);
                var chartPath = Path.Combine(chartsDirectory, chartFileName);
                File.WriteAllBytes(chartPath, AresWriter.BuildBytes(chart, pair.Value.AresHeaderTemplate));
            }
            // Generate the single root-level song.json by updating it once for
            // each difficulty. Passing chart paths at the root makes the helper
            // keep song.json out of charts/.
            var metadataIndex = 0;
            foreach (var pair in exportableStates)
            {
                metadataIndex++;
                ReportEditorExportProgress(0.64 + 0.09 * (metadataIndex / (double)Math.Max(1, exportableStates.Count)),
                    "BUILDING DIFFICULTY METADATA", pair.Key);
                if (!_editorExtraDifficultyEnabled && string.Equals(pair.Key, "xt", StringComparison.OrdinalIgnoreCase))
                    continue;
                TscLoader.SaveSongJsonSidecar(
                    Path.Combine(staging, GetTstsBundleChartFileName(pair.Key)),
                    pair.Value.Chart,
                    hasBundledMusic ? "song.opus" : null,
                    supportsSeries: false,
                    schema: 3,
                    includeJudgementWindows: IsEditorCustomJudgementWindowsEnabled(pair.Key));
            }

            ReportEditorExportProgress(0.76, "WRITING BUNDLE METADATA", "song.json");
            var songJsonPath = Path.Combine(staging, "song.json");
            var songJson = JsonNode.Parse(File.ReadAllText(songJsonPath)) as JsonObject
                ?? throw new InvalidDataException("Could not create TSTS song.json metadata.");
            foreach (var pair in exportableStates)
                ApplyEditorSongJsonLevel(songJson, pair.Value.Chart, pair.Key);
            songJson["schema"] = 3;
            if (!_editorExtraDifficultyEnabled)
                ApplyExtraDifficultyDisabledMetadata(songJson);
            ApplyDisabledDifficultyMetadata(songJson);
            songJson.Remove("series");
            songJson.Remove("album_big");
            songJson.Remove("music");
            songJson.Remove("preview");
            songJson.Remove("album");
            File.WriteAllText(songJsonPath, songJson.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            ReportEditorExportProgress(0.90, "COMPRESSING TSTS", Path.GetFileName(fullTarget));
            var temporaryZip = fullTarget + ".tmp";
            if (File.Exists(temporaryZip)) File.Delete(temporaryZip);
            var filesToPackage = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).ToList();
            using (var archive = ZipFile.Open(temporaryZip, ZipArchiveMode.Create))
            {
                for (var fileIndex = 0; fileIndex < filesToPackage.Count; fileIndex++)
                {
                    var file = filesToPackage[fileIndex];
                    var relative = Path.GetRelativePath(staging, file).Replace('\\', '/');
                    archive.CreateEntryFromFile(file, relative, CompressionLevel.Optimal);
                    ReportEditorExportProgress(0.90 + 0.08 * ((fileIndex + 1) / (double)Math.Max(1, filesToPackage.Count)),
                        "COMPRESSING TSTS", $"{fileIndex + 1:N0}/{filesToPackage.Count:N0}: {relative}");
                }
            }
            File.Move(temporaryZip, fullTarget, overwrite: true);

            if (adoptOutputAsSource)
            {
                // Keep the exact unpacked layout for future difficulty switching and
                // for repeated Quick Save, and release the previous temporary tree.
                _tstsWorkingDirectory = staging;
                _loadedTstsBundlePath = fullTarget;
                _editorBundleTemplate = ChartBundleTemplate.Tsts;
                var activeChartWasExported = exportableCodes.Contains(activeCode);
                var activeChartOutputPath = Path.Combine(chartsDirectory, GetTstsExportChartFileName(activeCode));
                var discoveryState = activeChartWasExported
                    ? states[activeCode]
                    : exportableStates[0].Value;
                var discoveryChartPath = Path.Combine(chartsDirectory, GetTstsExportChartFileName(
                    activeChartWasExported ? activeCode : GetEditorDifficultyCode(discoveryState.Chart.Difficulty, discoveryState.SourceName)));
                _loadedSourcePath = activeChartWasExported ? activeChartOutputPath : null;
                _editorDifficultyDiscoverySourcePath = discoveryChartPath;
                _sourceName = Path.GetFileName(activeChartWasExported ? activeChartOutputPath : GetTstsExportChartFileName(activeCode));
                _lastLoadedSourceName = _sourceName;
                _editorActiveDifficultyCode = activeCode;
                _loadedMusicBytes = hasBundledMusic ? sessionMusicBytes?.ToArray() : null;
                _editorSharedMusicBytes = hasBundledMusic ? sessionMusicBytes?.ToArray() : null;
                _editorSharedSongImportedAudio = false;
                _editorImportedSongAudio = false;
                _bundleSeries = null;
                _editorDifficultySessionActive = true;
                FinalizeEditorDifficultyDeletions();
                _editorDifficultyStates.Clear();
                _bundleJudgementWindows.Clear();
                foreach (var pair in exportableStates)
                {
                    if (_editorCommittedDeletedDifficultyCodes.Contains(pair.Key))
                        continue;
                    var chartFile = GetTstsExportChartFileName(pair.Key);
                    pair.Value.SourcePath = Path.Combine(chartsDirectory, chartFile);
                    pair.Value.SourceName = chartFile;
                    pair.Value.FpkChartName = null;
                    pair.Value.HasSourceChart = true;
                    pair.Value.MusicBytes = hasBundledMusic ? sessionMusicBytes?.ToArray() : null;
                    pair.Value.ImportedSongAudio = false;
                    _editorDifficultyStates[pair.Key] = pair.Value;
                    _bundleJudgementWindows[pair.Key] = GetJudgementWindows(pair.Value.Chart);
                }
                _loadedAresHeaderTemplate = states.TryGetValue(activeCode, out var activeState)
                    ? activeState.AresHeaderTemplate
                    : _loadedAresHeaderTemplate;

                if (_editorCommittedDeletedDifficultyCodes.Contains(activeCode))
                {
                    var remainingChart = Directory.EnumerateFiles(chartsDirectory, "*", SearchOption.TopDirectoryOnly)
                        .Where(file => Path.GetExtension(StripEditorDisabledSuffix(file)).Equals(".ares", StringComparison.OrdinalIgnoreCase))
                        .Where(file => GetEditorDifficultyCodeFromChartFileName(file) is not null)
                        .FirstOrDefault();
                    _editorDifficultyDiscoverySourcePath = remainingChart;
                }

                if (!string.IsNullOrWhiteSpace(previousWorkingDirectory) &&
                    !string.Equals(Path.GetFullPath(previousWorkingDirectory), Path.GetFullPath(staging), StringComparison.OrdinalIgnoreCase))
                {
                    TscTemporaryStorage.DeleteOwnedDirectory(previousWorkingDirectory);
                }
                _statusMessage = $"Quick-saved TSTS bundle: {fullTarget}";
            }
            else
            {
                foreach (var snapshot in originalMediaStates)
                    RestoreEditorChartMediaState(snapshot.Chart, snapshot.Media);
                TscTemporaryStorage.DeleteOwnedDirectory(staging);
                StoreActiveEditorDifficulty();
                if (updateStatusMessage)
                    _statusMessage = $"Exported TSTS bundle: {fullTarget}";
            }
        }
        catch
        {
            if (string.Equals(_tstsWorkingDirectory, staging, StringComparison.OrdinalIgnoreCase))
                _tstsWorkingDirectory = previousWorkingDirectory;
            if (!adoptOutputAsSource)
            {
                foreach (var snapshot in originalMediaStates)
                    RestoreEditorChartMediaState(snapshot.Chart, snapshot.Media);
            }
            TscTemporaryStorage.DeleteOwnedDirectory(staging);
            try { if (File.Exists(fullTarget + ".tmp")) File.Delete(fullTarget + ".tmp"); } catch { }
            throw;
        }
        if (markSaved && adoptOutputAsSource)
            MarkEditorSaved();
    }

    /// <summary>
    /// Writes a recovery-only TSTS archive without changing the editor's saved
    /// baseline, source paths, bundle template, or active working directory.
    /// The recovery manifest retains the mapping to the original source files.
    /// </summary>
    public bool TryCreateEditorRecoveryCheckpoint(out string? error)
    {
        error = null;
        if (!_chartEditorMode || _chart is null || !HasUnsavedEditorChanges)
            return false;

        string? temporaryBundlePath = null;
        var storageGeneration = EditorRecoveryStorage.Generation;
        try
        {
            // Preserve a metadata field that was being typed when the interruption
            // occurred. Invalid field values remain in the UI and are not written.
            if (_editorMetaEditingField is not null)
                CommitEditorMetaField(preserveEditingState: true);
            SyncSharedEditorMetadataToDifficultyStates();
            StoreActiveEditorDifficulty();

            var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
            var manifest = new EditorRecoveryManifest
            {
                BundleTemplate = _editorBundleTemplate.ToString(),
                SourcePath = _loadedSourcePath,
                BundlePath = _loadedTstsBundlePath,
                DifficultyDiscoverySourcePath = _editorDifficultyDiscoverySourcePath,
                SourceName = _sourceName,
                LastLoadedSourceName = _lastLoadedSourceName,
                FpkChartName = _loadedFpkChartName,
                ActiveDifficultyCode = activeCode,
                ActiveSeries = _bundleSeries ?? _chart.Series,
                ExtraDifficultyEnabled = _editorExtraDifficultyEnabled,
                DisabledDifficultyCodes = _editorDisabledDifficultyCodes.OrderBy(code => code, StringComparer.OrdinalIgnoreCase).ToArray(),
                DeletedDifficultyCodes = _editorDeletedDifficultyCodes.OrderBy(code => code, StringComparer.OrdinalIgnoreCase).ToArray(),
                CommittedDeletedDifficultyCodes = _editorCommittedDeletedDifficultyCodes.OrderBy(code => code, StringComparer.OrdinalIgnoreCase).ToArray(),
                CustomJudgementWindowEnabledDifficulties = _editorCustomJudgementWindowEnabledDifficulties
                    .OrderBy(code => code, StringComparer.OrdinalIgnoreCase).ToArray(),
                Difficulties = _editorDifficultyStates.ToDictionary(
                    pair => pair.Key,
                    pair => new EditorRecoveryDifficulty
                    {
                        SourcePath = pair.Value.SourcePath,
                        SourceName = pair.Value.SourceName,
                        FpkChartName = pair.Value.FpkChartName,
                        Series = pair.Value.Chart.Series,
                        HasSourceChart = pair.Value.HasSourceChart
                    },
                    StringComparer.OrdinalIgnoreCase)
            };

            temporaryBundlePath = Path.Combine(
                Path.GetTempPath(),
                "TSC-EditorRecovery-" + Guid.NewGuid().ToString("N") + ".tsts");
            SaveEditorChartAsTsts(
                temporaryBundlePath,
                adoptOutputAsSource: false,
                markSaved: false,
                includeUnsourcedDifficultiesForRecovery: true,
                updateStatusMessage: false);
            if (!EditorRecoveryStorage.CommitCheckpoint(temporaryBundlePath, manifest, storageGeneration))
                return false;
            Program.LogRuntime(
                $"EDITOR_RECOVERY_CHECKPOINT_SAVED difficulty={activeCode} " +
                $"source={_loadedSourcePath ?? _sourceName ?? "<new-chart>"} path={EditorRecoveryStorage.RecoveryPath}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Program.LogRuntime($"EDITOR_RECOVERY_CHECKPOINT_FAILED error={ex}");
            return false;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(temporaryBundlePath))
            {
                try { if (File.Exists(temporaryBundlePath)) File.Delete(temporaryBundlePath); } catch { }
            }
        }
    }

    /// <summary>
    /// Captures all mutable editor data into detached chart copies. Call this on
    /// the game thread; the returned object is safe for background serialization.
    /// </summary>
    internal bool TryCaptureEditorRecoveryCheckpointSnapshot(
        out EditorRecoveryCheckpointSnapshot? snapshot,
        out string? error)
    {
        snapshot = null;
        error = null;
        if (!_chartEditorMode || _chart is null || !HasUnsavedEditorChanges)
            return false;

        var snapshotStartedAt = Stopwatch.GetTimestamp();
        try
        {
            // Preserve an in-progress metadata edit without closing its input UI.
            if (_editorMetaEditingField is not null)
                CommitEditorMetaField(preserveEditingState: true);
            SyncSharedEditorMetadataToDifficultyStates();
            StoreActiveEditorDifficulty();

            var activeCode = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
            var states = _editorDifficultyStates.ToDictionary(
                pair => pair.Key,
                pair => pair.Value,
                StringComparer.OrdinalIgnoreCase);
            states.TryGetValue(activeCode, out var previousActiveState);
            states[activeCode] = new EditorDifficultyState
            {
                Chart = _chart,
                SourcePath = previousActiveState?.SourcePath ?? _loadedSourcePath,
                SourceName = _sourceName ?? GetAresFileNameForTemplate(activeCode, ChartBundleTemplate.Tsts),
                FpkChartName = previousActiveState?.FpkChartName ?? _loadedFpkChartName,
                HasSourceChart = previousActiveState?.HasSourceChart ??
                    (!string.IsNullOrWhiteSpace(_loadedSourcePath) && File.Exists(_loadedSourcePath)),
                ImportedSongAudio = previousActiveState?.ImportedSongAudio ?? _editorImportedSongAudio,
                AresHeaderTemplate = _loadedAresHeaderTemplate,
                MusicBytes = _editorSharedMusicBytes ?? _loadedMusicBytes
            };

            var exportableStates = states
                .Where(pair => ShouldIncludeEditorDifficultyInBundleExport(pair.Key, pair.Value) ||
                    (!pair.Value.HasSourceChart &&
                     !_editorDeletedDifficultyCodes.Contains(pair.Key) &&
                     !_editorCommittedDeletedDifficultyCodes.Contains(pair.Key)))
                .ToList();
            if (exportableStates.Count == 0)
                throw new InvalidOperationException("There are no supplied or authored difficulty charts to recover.");

            var manifest = new EditorRecoveryManifest
            {
                BundleTemplate = _editorBundleTemplate.ToString(),
                SourcePath = _loadedSourcePath,
                BundlePath = _loadedTstsBundlePath,
                DifficultyDiscoverySourcePath = _editorDifficultyDiscoverySourcePath,
                SourceName = _sourceName,
                LastLoadedSourceName = _lastLoadedSourceName,
                FpkChartName = _loadedFpkChartName,
                ActiveDifficultyCode = activeCode,
                ActiveSeries = _bundleSeries ?? _chart.Series,
                ExtraDifficultyEnabled = _editorExtraDifficultyEnabled,
                DisabledDifficultyCodes = _editorDisabledDifficultyCodes.OrderBy(code => code, StringComparer.OrdinalIgnoreCase).ToArray(),
                DeletedDifficultyCodes = _editorDeletedDifficultyCodes.OrderBy(code => code, StringComparer.OrdinalIgnoreCase).ToArray(),
                CommittedDeletedDifficultyCodes = _editorCommittedDeletedDifficultyCodes.OrderBy(code => code, StringComparer.OrdinalIgnoreCase).ToArray(),
                CustomJudgementWindowEnabledDifficulties = _editorCustomJudgementWindowEnabledDifficulties
                    .OrderBy(code => code, StringComparer.OrdinalIgnoreCase).ToArray(),
                Difficulties = states.ToDictionary(
                    pair => pair.Key,
                    pair => new EditorRecoveryDifficulty
                    {
                        SourcePath = pair.Value.SourcePath,
                        SourceName = pair.Value.SourceName,
                        FpkChartName = pair.Value.FpkChartName,
                        Series = pair.Value.Chart.Series,
                        HasSourceChart = pair.Value.HasSourceChart
                    },
                    StringComparer.OrdinalIgnoreCase)
            };

            // Cloning the chart models is the only chart-sized work left on the
            // update thread. All encoding, validation, conversions, compression,
            // and file I/O is deferred to EditorRecoveryCheckpointWriter.
            var chartSnapshots = exportableStates.Select(pair => new EditorRecoveryChartSnapshot(
                pair.Key,
                AresChartCloner.Clone(pair.Value.Chart),
                pair.Value.AresHeaderTemplate?.ToArray(),
                !IsEditorDifficultyEnabled(pair.Key))).ToArray();

            byte[]? musicBytes = null;
            if (_editorMusicVolumePercent >= 100)
            {
                // The editor treats imported audio buffers as immutable and
                // replaces the reference when new audio is loaded. Reuse the
                // buffer in the snapshot instead of copying a potentially large
                // song file on the game thread; the background writer only reads it.
                musicBytes = _editorOriginalMusicOpusBytes is { Length: > 0 } originalOpus
                    ? originalOpus
                    : _editorSharedMusicBytes is { Length: > 0 } sharedMusic
                        ? sharedMusic
                        : _loadedMusicBytes is { Length: > 0 } loadedMusic
                            ? loadedMusic
                            : exportableStates.Select(pair => pair.Value.MusicBytes)
                                .FirstOrDefault(bytes => bytes is { Length: > 0 });

            }
            var musicSourcePath = musicBytes is { Length: > 0 }
                ? null
                : GetEditorMusicSourcePathForRecoverySnapshot();

            var previewHint = exportableStates.Select(pair => pair.Value.Chart.PreviewPath)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            var albumHint = exportableStates.Select(pair => pair.Value.Chart.AlbumPath)
                .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

            snapshot = new EditorRecoveryCheckpointSnapshot
            {
                Manifest = manifest,
                Charts = chartSnapshots,
                Revision = _editorRecoveryRevision,
                MusicBytes = musicBytes,
                MusicSourcePath = musicSourcePath,
                OriginalMusicSourceBytes = _editorOriginalMusicSourceBytes,
                OriginalMusicSourceExtension = _editorOriginalMusicSourceExtension,
                MusicVolumePercent = _editorMusicVolumePercent,
                SharedPreviewBytes = _editorSharedPreviewBytes,
                SharedAlbumBytes = _editorSharedAlbumBytes,
                SharedVideoBytes = _editorSharedVideoBytes,
                SharedVideoExtension = _editorSharedVideoExtension,
                SharedVideoRemoved = _editorSharedVideoRemoved,
                AssetSourceDirectory = GetTstsAssetSourceDirectory(),
                PreviewHint = previewHint,
                AlbumHint = albumHint,
                ExtraDifficultyEnabled = _editorExtraDifficultyEnabled,
                DisabledDifficultyCodes = new[] { "ez", "nm", "hd", "ex", "xt" }
                    .Where(code => !IsEditorDifficultyEnabled(code)).ToArray(),
                CustomJudgementWindowEnabledDifficulties = _editorCustomJudgementWindowEnabledDifficulties.ToArray()
            };
            var snapshotDurationMs = (Stopwatch.GetTimestamp() - snapshotStartedAt) * 1000.0 / Stopwatch.Frequency;
            var eventCount = chartSnapshots.Sum(item => item.Chart.Events.Count);
            Program.LogRuntime(
                $"EDITOR_RECOVERY_SNAPSHOT_CAPTURED duration_ms={snapshotDurationMs:0.###} " +
                $"charts={chartSnapshots.Length} events={eventCount} revision={snapshot.Revision}");
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Program.LogRuntime($"EDITOR_RECOVERY_SNAPSHOT_FAILED error={ex}");
            return false;
        }
    }

    private string? GetEditorMusicSourcePathForRecoverySnapshot()
    {
        if (string.IsNullOrWhiteSpace(_loadedSourcePath))
            return null;

        var sourceDirectory = Path.GetDirectoryName(_loadedSourcePath);
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Directory.Exists(sourceDirectory))
            return null;

        if (!string.IsNullOrWhiteSpace(_chart?.MusicPath))
        {
            try
            {
                var candidate = Path.GetFullPath(Path.Combine(sourceDirectory, _chart.MusicPath));
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Try the well-known bundle music names below.
            }
        }

        foreach (var name in new[] { "music.opus", "song.opus" })
        {
            var candidate = Path.Combine(sourceDirectory, name);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    /// <summary>
    /// Reapplies the original editing context after a recovery TSTS archive has
    /// been loaded. The archive restores chart/media bytes; the manifest restores
    /// the source paths and bundle type used by Quick Save.
    /// </summary>
    internal void RestoreEditorRecoveryState(EditorRecoveryManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!_chartEditorMode || _chart is null)
            throw new InvalidOperationException("A chart must be loaded in Chart Editor before recovery state can be applied.");

        if (!Enum.TryParse<ChartBundleTemplate>(manifest.BundleTemplate, ignoreCase: true, out var originalTemplate))
            throw new InvalidDataException($"Unsupported recovery bundle template '{manifest.BundleTemplate}'.");

        var recoveryWorkspace = _tstsWorkingDirectory;
        var originalTstsBundle = originalTemplate == ChartBundleTemplate.Tsts &&
            !string.IsNullOrWhiteSpace(manifest.BundlePath);

        // The recovery archive is always TSTS internally. Re-anchor every loaded
        // difficulty to its original source path, except a source TSTS bundle,
        // whose internal chart files now live in this run's extracted workspace.
        foreach (var pair in manifest.Difficulties)
        {
            var code = GetEditorDifficultyCode(pair.Key, pair.Value.SourceName);
            if (!_editorDifficultyStates.TryGetValue(code, out var state))
                continue;

            var difficulty = pair.Value;
            state.SourceName = string.IsNullOrWhiteSpace(difficulty.SourceName)
                ? state.SourceName
                : difficulty.SourceName!;
            state.FpkChartName = difficulty.FpkChartName;
            state.HasSourceChart = difficulty.HasSourceChart;
            state.SourcePath = originalTstsBundle
                ? ResolveRecoveryWorkspaceChartPath(recoveryWorkspace, code, difficulty.SourceName, difficulty.SourcePath)
                : difficulty.SourcePath;
            state.Chart.Series = difficulty.Series;
            ApplyFixedMediaPaths(state.Chart, originalTemplate);
            if (_loadedMusicBytes is { Length: > 0 })
                state.MusicBytes = _loadedMusicBytes;
        }

        var requestedActiveCode = GetEditorDifficultyCode(manifest.ActiveDifficultyCode, manifest.SourceName);
        var activeStateExists = _editorDifficultyStates.TryGetValue(requestedActiveCode, out var activeState);
        var activeCode = activeStateExists ? requestedActiveCode : GetEditorDifficultyCode(_chart.Difficulty, _sourceName);

        if (activeStateExists && activeState is not null && !ReferenceEquals(activeState.Chart, _chart))
        {
            _loadedSourcePath = activeState.SourcePath;
            _loadedFpkChartName = activeState.FpkChartName;
            _loadedAresHeaderTemplate = activeState.AresHeaderTemplate?.ToArray();
            _switchingEditorDifficulty = true;
            try
            {
                LoadChartObject(
                    activeState.Chart,
                    activeState.SourceName,
                    activeState.MusicBytes ?? _loadedMusicBytes,
                    preservePlayback: true);
            }
            finally
            {
                _switchingEditorDifficulty = false;
            }
        }

        _editorBundleTemplate = originalTemplate;
        _editorActiveDifficultyCode = activeCode;
        _editorDifficultySessionActive = true;
        _editorExtraDifficultyEnabled = manifest.ExtraDifficultyEnabled;
        _editorExtraDifficultyEnabledFromMetadata = null;

        _editorDisabledDifficultyCodes.Clear();
        foreach (var code in manifest.DisabledDifficultyCodes)
            _editorDisabledDifficultyCodes.Add(GetEditorDifficultyCode(code));

        _editorDeletedDifficultyCodes.Clear();
        foreach (var code in manifest.DeletedDifficultyCodes)
            _editorDeletedDifficultyCodes.Add(GetEditorDifficultyCode(code));

        _editorCommittedDeletedDifficultyCodes.Clear();
        foreach (var code in manifest.CommittedDeletedDifficultyCodes)
            _editorCommittedDeletedDifficultyCodes.Add(GetEditorDifficultyCode(code));

        _editorCustomJudgementWindowEnabledDifficulties.Clear();
        foreach (var code in manifest.CustomJudgementWindowEnabledDifficulties)
            _editorCustomJudgementWindowEnabledDifficulties.Add(GetEditorDifficultyCode(code));

        _bundleSeries = manifest.ActiveSeries;
        if (_chart is not null)
        {
            var activeManifestState = manifest.Difficulties.TryGetValue(activeCode, out var activeDifficulty)
                ? activeDifficulty
                : null;
            _chart.Series = activeManifestState?.Series ?? manifest.ActiveSeries;
            ApplyFixedMediaPaths(_chart, originalTemplate);
        }

        if (_editorDifficultyStates.TryGetValue(activeCode, out var restoredActiveState))
        {
            _loadedSourcePath = restoredActiveState.SourcePath;
            _loadedFpkChartName = restoredActiveState.FpkChartName;
            _loadedAresHeaderTemplate = restoredActiveState.AresHeaderTemplate?.ToArray();
            _sourceName = string.IsNullOrWhiteSpace(manifest.SourceName)
                ? restoredActiveState.SourceName
                : manifest.SourceName;
        }
        else
        {
            _loadedSourcePath = originalTstsBundle
                ? ResolveRecoveryWorkspaceChartPath(recoveryWorkspace, activeCode, manifest.SourceName, manifest.SourcePath)
                : manifest.SourcePath;
            _loadedFpkChartName = manifest.FpkChartName;
            _sourceName = manifest.SourceName ?? _sourceName;
        }

        _lastLoadedSourceName = manifest.LastLoadedSourceName ?? _sourceName;
        _loadedTstsBundlePath = originalTstsBundle ? manifest.BundlePath : null;

        if (originalTstsBundle)
        {
            _editorDifficultyDiscoverySourcePath = ResolveRecoveryWorkspaceChartPath(
                recoveryWorkspace,
                GetEditorDifficultyCode(null, manifest.DifficultyDiscoverySourcePath),
                manifest.DifficultyDiscoverySourcePath,
                manifest.DifficultyDiscoverySourcePath);
            if (string.IsNullOrWhiteSpace(_editorDifficultyDiscoverySourcePath) &&
                !string.IsNullOrWhiteSpace(recoveryWorkspace))
            {
                var chartsDirectory = Path.Combine(recoveryWorkspace, "charts");
                _editorDifficultyDiscoverySourcePath = Directory.Exists(chartsDirectory)
                    ? Directory.EnumerateFiles(chartsDirectory, "*.ares", SearchOption.TopDirectoryOnly).FirstOrDefault()
                    : null;
            }
        }
        else
        {
            _editorDifficultyDiscoverySourcePath = manifest.DifficultyDiscoverySourcePath;
        }

        _editorSharedMusicBytes = _loadedMusicBytes;
        foreach (var state in _editorDifficultyStates.Values)
        {
            if (state.MusicBytes is null && _loadedMusicBytes is { Length: > 0 })
                state.MusicBytes = _loadedMusicBytes;
        }

        // The recovery archive is the saved baseline of this process, but it is
        // not the user's original save file. Keep the editor dirty until a normal
        // save or an explicit discard clears the recovery checkpoint.
        MarkEditorDirty(auxiliaryChange: true);
        // Recovery may replace the active difficulty after the initial TSTS load.
        // Re-publish metadata from the final restored chart, not the first chart
        // selected from the recovery archive.
        RefreshGameplaySkinSongMetadata();
        _statusMessage = "Recovered interrupted editor session. Save to write changes to the original source.";
        Program.LogRuntime(
            $"EDITOR_RECOVERY_CONTEXT_APPLIED template={originalTemplate} activeDifficulty={activeCode} " +
            $"source={_loadedSourcePath ?? _loadedTstsBundlePath ?? "<new-chart>"}");
    }

    private static string? ResolveRecoveryWorkspaceChartPath(
        string? workspace,
        string difficultyCode,
        string? preferredName,
        string? previousSourcePath)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
            return previousSourcePath;

        var chartsDirectory = Path.Combine(workspace, "charts");
        var preferredFileName = !string.IsNullOrWhiteSpace(preferredName)
            ? Path.GetFileName(preferredName)
            : !string.IsNullOrWhiteSpace(previousSourcePath)
                ? Path.GetFileName(previousSourcePath)
                : string.Empty;
        var fallbackFileName = GetTstsBundleChartFileName(difficultyCode);
        var candidateNames = new[]
        {
            preferredFileName,
            fallbackFileName,
            "pattern_" + GetEditorDifficultyCode(difficultyCode) + ".ares"
        }
        .Where(name => !string.IsNullOrWhiteSpace(name))
        .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var directory in new[] { chartsDirectory, workspace })
        {
            if (!Directory.Exists(directory))
                continue;
            foreach (var name in candidateNames)
            {
                var candidate = Path.Combine(directory, name!);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
                if (File.Exists(candidate + ".disabled"))
                    return Path.GetFullPath(candidate + ".disabled");
            }
        }

        // Preserve a planned output path for newly created difficulties. It is
        // intentionally absent from disk until the user saves the recovery.
        return Path.GetFullPath(Path.Combine(chartsDirectory, string.IsNullOrWhiteSpace(preferredFileName)
            ? fallbackFileName
            : preferredFileName));
    }

    private string? GetTstsAssetSourceDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_tstsWorkingDirectory) && Directory.Exists(_tstsWorkingDirectory))
            return _tstsWorkingDirectory;
        if (!string.IsNullOrWhiteSpace(_loadedSourcePath))
            return GetSongAssetDirectoryForChartPath(_loadedSourcePath);
        return Directory.GetCurrentDirectory();
    }

    private static string? FindTstsSourceAsset(string? requestedPath, string? sourceDirectory, params string[] fallbackNames)
    {
        if (!string.IsNullOrWhiteSpace(requestedPath))
        {
            try
            {
                if (Path.IsPathRooted(requestedPath) && File.Exists(requestedPath))
                    return Path.GetFullPath(requestedPath);
                if (!string.IsNullOrWhiteSpace(sourceDirectory))
                {
                    var candidate = Path.GetFullPath(Path.Combine(sourceDirectory, requestedPath));
                    if (File.Exists(candidate)) return candidate;
                }
                if (File.Exists(requestedPath))
                    return Path.GetFullPath(requestedPath);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Try the well-known sidecar names below.
            }
        }
        if (!string.IsNullOrWhiteSpace(sourceDirectory) && Directory.Exists(sourceDirectory))
        {
            foreach (var name in fallbackNames)
            {
                var candidate = Path.Combine(sourceDirectory, name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static void CopyOrConvertTstsPreview(string sourcePath, string outputPath)
    {
        if (string.Equals(Path.GetExtension(sourcePath), ".opus", StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(sourcePath, outputPath, overwrite: true);
            return;
        }
        RunTstsFfmpegConversion(sourcePath, outputPath, outputWebp: false);
    }

    private static void CopyOrConvertTstsCover(string sourcePath, string outputPath)
    {
        if (string.Equals(Path.GetExtension(sourcePath), ".webp", StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(sourcePath, outputPath, overwrite: true);
            return;
        }
        RunTstsFfmpegConversion(sourcePath, outputPath, outputWebp: true);
    }

    private static void RunTstsFfmpegConversion(string inputPath, string outputPath, bool outputWebp)
    {
        var ffmpeg = FindTstsFfmpegExecutable();
        if (ffmpeg is null)
            throw ExternalDependencyPrompts.CreateFfmpegNotFoundException(outputWebp
                ? "convert this TSTS album image to WebP"
                : "convert this TSTS preview audio to Opus");

        var start = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-hide_banner", "-loglevel", "error", "-y", "-i", inputPath })
            start.ArgumentList.Add(argument);
        if (outputWebp)
        {
            // Album art should not lose detail during automatic PNG/JPEG-to-WebP conversion.
            // Lossless mode preserves the decoded source pixels (including transparency).
            foreach (var argument in new[] { "-frames:v", "1", "-c:v", "libwebp", "-lossless", "1", "-quality", "100", "-f", "webp" })
                start.ArgumentList.Add(argument);
        }
        else
        {
            foreach (var argument in new[] { "-map", "0:a:0", "-vn", "-ac", "2", "-ar", "48000", "-c:a", "libopus", "-b:a", "160k", "-application", "audio", "-vbr", "on", "-f", "opus" })
                start.ArgumentList.Add(argument);
        }
        start.ArgumentList.Add(outputPath);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start FFmpeg.");
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            var detail = string.IsNullOrWhiteSpace(stderr) ? "FFmpeg did not create the requested asset." : stderr.Trim();
            if (detail.Length > 1000) detail = detail[..1000];
            throw new InvalidDataException($"TSTS asset conversion failed: {detail}");
        }
    }

    private static string? FindTstsFfmpegExecutable()
        => FfmpegExecutableResolver.FindExecutable();

    public void SaveEditorQuickToFolder(string folder)
    {
        if (!_chartEditorMode || _chart is null) throw new InvalidOperationException("No chart is open in Chart Editor.");
        ReportEditorExportProgress(0.04, "PREPARING SONG FOLDER", Path.GetFileName(folder));
        var fullFolder = Path.GetFullPath(folder);
        Directory.CreateDirectory(fullFolder);
        if (_editorBundleTemplate == ChartBundleTemplate.Bold)
        {
#if TSC_PUBLISH
            throw new InvalidOperationException("Quick Save to a new BOLD/FPK bundle is unavailable in this publish build. Use Export ARES or TSC ZIP instead.");
#else
            SaveEditorChartAsFpk(Path.Combine(fullFolder, SafeFileStem(_chart.Name ?? "song") + ".fpk"), adoptOutputAsSource: true);
            return;
#endif
        }
        if (_editorBundleTemplate == ChartBundleTemplate.Tsts)
        {
            var code = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
            var chartsDirectory = Path.Combine(fullFolder, "charts");
            Directory.CreateDirectory(chartsDirectory);
            var chartPath = Path.Combine(chartsDirectory, GetTstsBundleChartFileName(code));
            SaveEditorChartAsAres(chartPath, adoptOutputAsSource: true);
            return;
        }
        var codeTsc = _editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName);
        var tscPath = Path.Combine(fullFolder, GetTscDifficultyStem(codeTsc) + ".tsc");
        SaveEditorChartAsTsc(tscPath, adoptOutputAsSource: true);
    }

    private static readonly (string Code, double PerfectPlus, double Perfect, double Good)[] DefaultBundleJudgementWindows =
    {
        ("ez", 30.0, 70.0, 120.0),
        ("nm", 30.0, 70.0, 120.0),
        ("hd", 30.0, 70.0, 120.0),
        ("ex", 30.0, 70.0, 120.0),
        ("xt", 30.0, 70.0, 120.0)
    };

    private static bool IsBundleMetadataEntry(string name)
        => string.Equals(Path.GetFileName(name), "tsc_metadata.ini", StringComparison.OrdinalIgnoreCase);

    private static (double PerfectPlusMs, double PerfectMs, double GoodMs) GetJudgementWindows(AresChart chart)
        => (chart.PerfectPlusWindowMs, chart.PerfectWindowMs, chart.GoodWindowMs);

    private static void ApplyBundleJsonMetadataToChart(
        AresChart chart,
        byte[] chartBytes,
        string difficultyCode,
        byte[]? songJsonBytes)
    {
        if (songJsonBytes is null)
            return;
        var directory = Path.Combine(Path.GetTempPath(), "TSC-FPK-json-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var chartPath = Path.Combine(directory, $"pattern_{difficultyCode}.ares");
            File.WriteAllBytes(chartPath, chartBytes);
            File.WriteAllBytes(Path.Combine(directory, "song.json"), songJsonBytes);
            TscLoader.ApplySongJsonMetadata(chart, chartPath);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private void ApplyBundleMetadataToChart(AresChart chart, string difficultyCode)
    {
        if (_bundleJudgementWindows.TryGetValue(GetEditorDifficultyCode(difficultyCode), out var windows))
        {
            chart.PerfectPlusWindowMs = windows.PerfectPlusMs;
            chart.PerfectWindowMs = windows.PerfectMs;
            chart.GoodWindowMs = windows.GoodMs;
        }
        if (_bundleSeries is not null)
            chart.Series = _bundleSeries;
    }

    private void LoadBundleMetadataFromFpk(
        FpkPackage package,
        string? activeChartName = null,
        byte[]? songJsonBytes = null)
    {
        _bundleJudgementWindows.Clear();
        _bundleSeries = null;
        _editorCustomJudgementWindowEnabledDifficulties.Clear();
        _editorExtraDifficultyEnabledFromMetadata = null;
        _editorSharedAlbumBytes = null;
        _editorSharedAlbumBigBytes = null;
        _editorSharedVideoBytes = null;
        _editorSharedVideoExtension = ".webm";
        _editorSharedVideoRemoved = false;
        InvalidateSongBackgroundVideoPathCache();
        _editorMetaCategory = "SONG";
        _editorMetaScroll.Reset();
        _editorMetaScrollOffset = 0;
        if (songJsonBytes is not null)
        {
            try
            {
                using var json = JsonDocument.Parse(songJsonBytes);
                ApplyEditorJudgementWindowEnablementFromJson(json.RootElement, GetEditorDifficultyCode(activeChartName, activeChartName));
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("extra_difficulty_enabled", out var extraEnabled) &&
                    (extraEnabled.ValueKind == JsonValueKind.True || extraEnabled.ValueKind == JsonValueKind.False))
                    _editorExtraDifficultyEnabledFromMetadata = extraEnabled.GetBoolean();
            }
            catch (JsonException)
            {
                _editorCustomJudgementWindowEnabledDifficulties.Clear();
                _editorExtraDifficultyEnabledFromMetadata = null;
            }
        }
        var albumEntry = package.Entries.FirstOrDefault(item =>
            string.Equals(Path.GetFileName(item.Name), "album", StringComparison.OrdinalIgnoreCase));
        var albumBigEntry = package.Entries.FirstOrDefault(item =>
            string.Equals(Path.GetFileName(item.Name), "album_big", StringComparison.OrdinalIgnoreCase));
        var videoEntry = package.Entries.FirstOrDefault(item =>
            SongBackgroundVideoAssetNames.Contains(Path.GetFileName(item.Name), StringComparer.OrdinalIgnoreCase));
        if (albumEntry is not null) _editorSharedAlbumBytes = package.Extract(albumEntry);
        if (albumBigEntry is not null) _editorSharedAlbumBigBytes = package.Extract(albumBigEntry);
        if (videoEntry is not null)
        {
            _editorSharedVideoBytes = package.Extract(videoEntry);
            _editorSharedVideoExtension = NormalizeSongBackgroundVideoExtension(Path.GetExtension(videoEntry.Name));
            _editorSharedVideoRemoved = false;
        }
        var entry = package.Entries.FirstOrDefault(item => IsBundleMetadataEntry(item.Name));
        if (entry is null)
            return;

        var text = Encoding.UTF8.GetString(package.Extract(entry));
        var section = string.Empty;
        var hasJudgementEnablementSection = false;
        var judgementEnablement = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                section = line[1..^1].Trim();
                continue;
            }
            var equals = line.IndexOf('=');
            if (equals <= 0)
                continue;
            var key = line[..equals].Trim();
            var value = line[(equals + 1)..].Trim();
            if (section.Equals("meta", StringComparison.OrdinalIgnoreCase) && key.Equals("series_b64", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(value));
                    _bundleSeries = string.IsNullOrWhiteSpace(decoded) ? null : decoded;
                }
                catch (FormatException) { _bundleSeries = null; }
            }
            else if (section.Equals("meta", StringComparison.OrdinalIgnoreCase) && key.Equals("extra_difficulty_enabled", StringComparison.OrdinalIgnoreCase))
            {
                if (bool.TryParse(value, out var enabled))
                    _editorExtraDifficultyEnabledFromMetadata = enabled;
            }
            else if (section.Equals("judgment_windows_enabled", StringComparison.OrdinalIgnoreCase))
            {
                hasJudgementEnablementSection = true;
                if (TryParseBundleDifficultyCode(key, out var code) && bool.TryParse(value, out var enabled))
                    judgementEnablement[code] = enabled;
            }
            else if (section.Equals("judgment_windows_ms", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseBundleDifficultyCode(key, out var code))
                    continue;
                var parts = value.Split(',');
                if (parts.Length == 3 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var pp) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var perfect) &&
                    double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var good) &&
                    TscLoader.IsValidJudgementWindows(pp, perfect, good))
                    _bundleJudgementWindows[code] = (pp, perfect, good);
            }
        }

        if (hasJudgementEnablementSection)
        {
            _editorCustomJudgementWindowEnabledDifficulties.Clear();
            foreach (var item in judgementEnablement)
                if (item.Value) _editorCustomJudgementWindowEnabledDifficulties.Add(item.Key);
        }
        else
        {
            // Legacy bundles with a windows section implicitly enabled each
            // difficulty whose actual window values are present.
            foreach (var code in _bundleJudgementWindows.Keys)
                _editorCustomJudgementWindowEnabledDifficulties.Add(code);
        }

        if (package.Entries.Any(item => IsExtraDifficultyFileName(item.Name) &&
            item.Name.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)))
            _editorExtraDifficultyEnabledFromMetadata = false;
    }

    private static bool TryParseBundleDifficultyCode(string value, out string code)
    {
        var normalized = value.Trim().ToLowerInvariant();
        if (normalized.StartsWith("pattern_", StringComparison.Ordinal))
            normalized = normalized[8..];
        code = normalized switch
        {
            "ez" or "easy" => "ez",
            "nm" or "normal" => "nm",
            "hd" or "hard" => "hd",
            "ex" or "expert" => "ex",
            "xt" or "extra" or "sc" or "secret" => "xt",
            _ => string.Empty
        };
        return code.Length > 0;
    }

    private string BuildBundleMetadataIni()
    {
        if (_chart is not null)
            _bundleSeries = _chart.Series;
        var windows = new Dictionary<string, (double PerfectPlusMs, double PerfectMs, double GoodMs)>(_bundleJudgementWindows, StringComparer.OrdinalIgnoreCase);
        foreach (var state in _editorDifficultyStates)
            windows[state.Key] = GetJudgementWindows(state.Value.Chart);
        if (_chart is not null)
            windows[_editorActiveDifficultyCode ?? GetEditorDifficultyCode(_chart.Difficulty, _sourceName)] = GetJudgementWindows(_chart);

        var builder = new StringBuilder();
        builder.AppendLine("[meta]");
        builder.Append("series_b64=").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(_bundleSeries ?? string.Empty))).AppendLine();
        builder.Append("extra_difficulty_enabled=").Append(_editorExtraDifficultyEnabled ? "true" : "false").AppendLine();
        builder.AppendLine();
        builder.AppendLine("[judgment_windows_enabled]");
        foreach (var item in DefaultBundleJudgementWindows)
            builder.Append(item.Code).Append('=').Append(IsEditorCustomJudgementWindowsEnabled(item.Code) ? "true" : "false").AppendLine();

        var enabledWindowDifficulties = DefaultBundleJudgementWindows
            .Where(item => IsEditorCustomJudgementWindowsEnabled(item.Code))
            .ToList();
        if (enabledWindowDifficulties.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("[judgment_windows_ms]");
            foreach (var item in enabledWindowDifficulties)
            {
                var value = windows.TryGetValue(item.Code, out var stored)
                    ? stored
                    : (item.PerfectPlus, item.Perfect, item.Good);
                builder.Append(item.Code).Append('=')
                    .Append(value.Item1.ToString("0.###", CultureInfo.InvariantCulture)).Append(',')
                    .Append(value.Item2.ToString("0.###", CultureInfo.InvariantCulture)).Append(',')
                    .Append(value.Item3.ToString("0.###", CultureInfo.InvariantCulture)).AppendLine();
            }
        }
        return builder.ToString();
    }

    private static void AddOrReplaceBundleMetadataEntry(List<FpkWriteEntry> entries, string content)
    {
        entries.RemoveAll(entry => IsBundleMetadataEntry(entry.Name));
        entries.Add(new FpkWriteEntry("tsc_metadata.ini", Encoding.UTF8.GetBytes(content)));
    }

    private static string GetAresFileNameForTemplate(string? difficulty, ChartBundleTemplate template)
    {
        var code = GetEditorDifficultyCode(difficulty);
        if (template == ChartBundleTemplate.Tsts)
        {
            return code switch
            {
                "ez" => "easy.ares",
                "nm" => "normal.ares",
                "hd" => "hard.ares",
                "ex" => "expert.ares",
                "xt" => "sc.ares",
                _ => "expert.ares"
            };
        }
        return $"pattern_{code}.ares";
    }

    private string GetFpkExportChartEntryName(string? difficulty)
    {
        var code = GetEditorDifficultyCode(difficulty);
        return $"pattern_{code}.ares" + (IsEditorDifficultyEnabled(code) ? string.Empty : ".disabled");
    }

    private string GetTstsExportChartFileName(string? difficulty)
    {
        var code = GetEditorDifficultyCode(difficulty);
        return GetTstsBundleChartFileName(code) + (IsEditorDifficultyEnabled(code) ? string.Empty : ".disabled");
    }

    private static string GetTstsBundleChartFileName(string? difficulty)
        => GetEditorDifficultyCode(difficulty) switch
        {
            "ez" => "easy.ares",
            "nm" => "normal.ares",
            "hd" => "hard.ares",
            "xt" => "sc.ares",
            _ => "expert.ares"
        };

    private static string GetFpkEntryNameForDifficulty(string? difficulty, string? sourceName = null)
        => $"pattern_{GetEditorDifficultyCode(difficulty, sourceName)}.ares";

    private static string GetFpkChartEntryName(string? sourcePath, string? sourceName)
    {
        var logicalSourcePath = StripEditorDisabledSuffix(sourcePath ?? sourceName ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(sourcePath) &&
            string.Equals(Path.GetExtension(logicalSourcePath), ".ares", StringComparison.OrdinalIgnoreCase))
        {
            var aresStem = Path.GetFileNameWithoutExtension(logicalSourcePath);
            var normalized = aresStem.StartsWith("pattern_", StringComparison.OrdinalIgnoreCase)
                ? aresStem[8..] : aresStem;
            if (normalized.ToLowerInvariant() is "ez" or "easy" or "nm" or "normal" or "hd" or "hard" or "ex" or "expert" or "xt" or "extra" or "sc" or "secret")
                return $"pattern_{GetEditorDifficultyCode(normalized)}.ares";
            return Path.GetFileName(logicalSourcePath);
        }

        var stem = Path.GetFileNameWithoutExtension(logicalSourcePath.Length > 0 ? logicalSourcePath : "chart");
        if (string.IsNullOrWhiteSpace(stem))
            return "pattern_ex.ares";
        if (stem.StartsWith("pattern_", StringComparison.OrdinalIgnoreCase))
            return stem + ".ares";

        return stem.ToLowerInvariant() switch
        {
            "ex" or "expert" => "pattern_ex.ares",
            "hd" or "hard" => "pattern_hd.ares",
            "nm" or "normal" => "pattern_nm.ares",
            "ez" or "easy" => "pattern_ez.ares",
            "xt" or "extra" => "pattern_xt.ares",
            _ => stem + ".ares"
        };
    }

    private double GetEditorInitialChartBpm()
    {
        var chart = _chart;
        if (chart is null)
            return 120.0;
        if (ReferenceEquals(_editorInitialChartBpmCacheChart, chart) &&
            _editorInitialChartBpmCacheRevision == _editorRecoveryRevision)
            return _editorInitialChartBpmCacheValue;

        // TempoEvents contains only type-3 tempo rows and preserves source
        // track/event ordering. Use it instead of walking every note on every track
        // just to populate one INFO field on first open.
        double? tickZeroBpm = null;
        foreach (var tempo in chart.TempoEvents)
        {
            if (tempo.Tick != 0 || !double.IsFinite(tempo.Bpm) || tempo.Bpm <= 0.0)
                continue;
            tickZeroBpm = tempo.Bpm;
            break;
        }

        _editorInitialChartBpmCacheValue = tickZeroBpm ??
            (double.IsFinite(chart.InitialTempo) && chart.InitialTempo > 0 ? chart.InitialTempo : 120.0);
        _editorInitialChartBpmCacheChart = chart;
        _editorInitialChartBpmCacheRevision = _editorRecoveryRevision;
        return _editorInitialChartBpmCacheValue;
    }

    private void SetEditorInitialChartBpm(double bpm)
    {
        if (_chart is null || !double.IsFinite(bpm) || bpm < 1.0 || bpm > float.MaxValue)
            return;

        var bpmValue = (float)bpm;
        var oldTempo = _tempo;
        var undoSnapshot = CaptureEditorChartSnapshot();
        var timelinePoints = _editorAutoAdjustBpm && oldTempo is not null
            ? CaptureEditorTimelinePoints(oldTempo, 0)
            : new List<EditorTimelinePoint>();

        var tickZeroTempos = _chart.Tracks.SelectMany(track => track.Events)
            .Where(ev => ev.RawType == 3 && ev.Tick == 0)
            .ToList();
        if (tickZeroTempos.Count == 0)
        {
            EnsureEditorTickZeroTempoEvent(_chart, bpmValue);
            tickZeroTempos = _chart.Tracks.SelectMany(track => track.Events)
                .Where(ev => ev.RawType == 3 && ev.Tick == 0)
                .ToList();
        }

        foreach (var tempoEvent in tickZeroTempos)
        {
            tempoEvent.Value = bpmValue;
            if (!_chart.Events.Contains(tempoEvent))
                _chart.Events.Add(tempoEvent);
        }

        _chart.InitialTempo = bpmValue;
        RebuildChartTempoEventsFromTracks();
        if (_editorAutoAdjustBpm && timelinePoints.Count > 0)
            AutoAdjustEditorTimelineAfterTempoChange(0, timelinePoints);

        CommitEditorUndoSnapshot(undoSnapshot);
        RefreshAfterEditorMutation();
        _editorBpmInputText = bpmValue.ToString("0.##", CultureInfo.InvariantCulture);
    }

    private string GetEditorMetaFieldValue(string field, string fallback)
    {
        if (IsEditorLanTestAdbTextField(field))
            return field switch
            {
                "adb_pair_address" => _editorLanTestAdbPairAddress,
                "adb_pair_code" => _editorLanTestAdbPairCode,
                _ => string.Empty
            };
        if (_chart is null) return string.Empty;
        return field switch
        {
            "name" => _chart.Name ?? string.Empty,
            "artist" => _chart.Artist ?? string.Empty,
            "mapper" => _chart.Mapper ?? string.Empty,
            "description" => _chart.Description ?? string.Empty,
            "element" => _chart.Element ?? string.Empty,
            "version" => _chart.Version ?? string.Empty,
            "sc_passcode" => _chart.ScPasscode ?? string.Empty,
            "series" => _chart.Series ?? string.Empty,
            "level" => _chart.Level?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            "metadata_bpm" => _chart.MetadataBpm.ToString("0.###", CultureInfo.InvariantCulture),
            "initial_chart_bpm" => GetEditorInitialChartBpm().ToString("0.###", CultureInfo.InvariantCulture),
            "judgment_perfect_plus_ms" => _chart.PerfectPlusWindowMs.ToString("0.###", CultureInfo.InvariantCulture),
            "judgment_perfect_ms" => _chart.PerfectWindowMs.ToString("0.###", CultureInfo.InvariantCulture),
            "judgment_good_ms" => _chart.GoodWindowMs.ToString("0.###", CultureInfo.InvariantCulture),
            "music" => _chart.MusicPath ?? string.Empty,
            "preview" => _chart.PreviewPath ?? string.Empty,
            "album" => _chart.AlbumPath ?? string.Empty,
            "album_big" => _chart.AlbumBigPath ?? string.Empty,
            "ticks_per_measure" => _chart.TicksPerMeasure.ToString(CultureInfo.InvariantCulture),
            "start_gear" => _chart.InitialGearAttr switch { 0 or 2 => "1K", 4 => "2K", _ => "3K" },
            "play_tick" => _chart.PlayTick.ToString(CultureInfo.InvariantCulture),
            "play_time" => _chart.PlayTime.ToString("0.###", CultureInfo.InvariantCulture),
            "audio_origin_tick" => _chart.AudioOriginTick.ToString(CultureInfo.InvariantCulture),
            _ => fallback
        };
    }

    private void CommitEditorMetaField(bool preserveEditingState = false)
    {
        if (string.IsNullOrWhiteSpace(_editorMetaEditingField)) return;
        var field = _editorMetaEditingField;
        var value = _editorMetaInputText.Trim();
        if (IsEditorLanTestAdbTextField(field))
        {
            if (preserveEditingState)
                return;
            switch (field)
            {
                case "adb_pair_address": _editorLanTestAdbPairAddress = value; break;
                case "adb_pair_code": _editorLanTestAdbPairCode = new string(value.Where(char.IsDigit).Take(6).ToArray()); break;
            }
            _editorMetaEditingField = null;
            _editorMetaInputCaretIndex = 0;
            _editorMetaInputText = string.Empty;
            _editorMetaInputReplaceOnNextKey = false;
            EndEditorTextFieldMouseSelection();
            return;
        }
        if (_chart is null) return;
        bool TryInt(out int parsed) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed);
        bool TryDouble(out double parsed) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) && double.IsFinite(parsed);
        var initialGearChanged = false;
        switch (field)
        {
            case "name": _chart.Name = NormalizeEditorMetaValue(value) ?? "Untitled Song"; break;
            case "artist": _chart.Artist = NormalizeEditorMetaValue(value); break;
            case "mapper": _chart.Mapper = value; break;
            case "description": _chart.Description = value; break;
            case "element": _chart.Element = NormalizeEditorMetaValue(value) ?? "DANCER"; break;
            case "version":
                _chart.Version = value;
                break;
            case "sc_passcode":
                if (value.Length == 0)
                {
                    _chart.ScPasscode = null;
                }
                else if (value.Length == 8 && value.All(ch => ch is >= '1' and <= '4'))
                {
                    _chart.ScPasscode = value;
                }
                else
                {
                    _statusMessage = "SC passcode must be exactly 8 digits, using only 1, 2, 3, and 4; leave it empty to clear it.";
                    return;
                }
                break;
            case "series":
                if (_editorBundleTemplate == ChartBundleTemplate.Tsts)
                {
                    _chart.Series = null;
                    _statusMessage = "Series metadata is not supported by TSTS.";
                    return;
                }
                _chart.Series = NormalizeEditorMetaValue(value);
                break;
            case "judgment_perfect_plus_ms":
                if (TryDouble(out var perfectPlus) && perfectPlus >= 0 && perfectPlus <= _chart.PerfectWindowMs && perfectPlus <= 1000)
                    _chart.PerfectPlusWindowMs = perfectPlus;
                else { _statusMessage = "Perfect+ window must be 0 to 1000 ms and cannot exceed the Perfect window."; return; }
                break;
            case "judgment_perfect_ms":
                if (TryDouble(out var perfectMs) && perfectMs >= _chart.PerfectPlusWindowMs && perfectMs <= _chart.GoodWindowMs && perfectMs <= 1000)
                    _chart.PerfectWindowMs = perfectMs;
                else { _statusMessage = "Perfect window must be at least Perfect+ and no greater than Good."; return; }
                break;
            case "judgment_good_ms":
                if (TryDouble(out var goodMs) && goodMs > 0 && goodMs >= _chart.PerfectWindowMs && goodMs <= 1000)
                    _chart.GoodWindowMs = goodMs;
                else { _statusMessage = "Good window must be at least Perfect and between 0 and 1000 ms."; return; }
                break;
            case "level":
                if (value.Length == 0) _chart.Level = null;
                else if (TryInt(out var level) && level >= 0 && level <= 99) _chart.Level = level;
                else { _statusMessage = "Level must be a number from 0 to 99, or empty."; return; }
                break;
            case "music": _chart.MusicPath = NormalizeEditorMetaValue(value); break;
            case "preview": _chart.PreviewPath = NormalizeEditorMetaValue(value); break;
            case "album": _chart.AlbumPath = NormalizeEditorMetaValue(value); break;
            case "album_big": _chart.AlbumBigPath = NormalizeEditorMetaValue(value); break;
            case "metadata_bpm":
                if (TryDouble(out var metadataBpm) && metadataBpm >= 1 && metadataBpm <= float.MaxValue)
                {
                    _chart.MetadataBpm = metadataBpm;
                    _projection.SongBaseBpm = metadataBpm;
                }
                else { _statusMessage = "BPM metadata must be at least 1 and fit the chart's numeric format."; return; }
                break;
            case "initial_chart_bpm":
                if (TryDouble(out var initialChartBpm) && initialChartBpm >= 1 && initialChartBpm <= float.MaxValue)
                    SetEditorInitialChartBpm(initialChartBpm);
                else { _statusMessage = "Initial chart BPM must be at least 1 and fit the chart's numeric format."; return; }
                break;
            case "ticks_per_measure":
                if (TryInt(out var ticks) && ticks >= 1 && ticks <= 3840) _chart.TicksPerMeasure = ticks;
                else { _statusMessage = "Ticks per measure must be from 1 to 3840."; return; }
                break;
            case "start_gear":
                int nextInitialGearAttr;
                if (value.Equals("1K", StringComparison.OrdinalIgnoreCase) || value == "0" || value == "2")
                    nextInitialGearAttr = value == "2" ? 2 : 0;
                else if (value.Equals("2K", StringComparison.OrdinalIgnoreCase) || value == "4")
                    nextInitialGearAttr = 4;
                else if (value.Equals("3K", StringComparison.OrdinalIgnoreCase) || value == "6")
                    nextInitialGearAttr = 6;
                else { _statusMessage = "Start gear must be 1K, 2K, or 3K."; return; }

                initialGearChanged = _chart.InitialGearAttr != nextInitialGearAttr;
                _chart.InitialGearAttr = nextInitialGearAttr;
                break;
            case "play_time":
                var useAudioDuration = value.Length == 0;
                var requestedPlayTime = 0.0;
                if (!useAudioDuration)
                {
                    if (!TryDouble(out requestedPlayTime) || requestedPlayTime < 0)
                    {
                        _statusMessage = "Play time must be empty or a number greater than or equal to 0.";
                        return;
                    }
                    useAudioDuration = requestedPlayTime <= 0.000001;
                }
                if (useAudioDuration && _loadedMusicBytes is { Length: > 0 } && _audio.IsLoading)
                {
                    _statusMessage = "Music is still being prepared. Set Play Time again once audio loading finishes.";
                    return;
                }
                var audioLength = _loadedMusicBytes is { Length: > 0 } && double.IsFinite(_audio.DurationSeconds)
                    ? Math.Max(0.0, _audio.DurationSeconds)
                    : 0.0;
                _chart.PlayTime = useAudioDuration ? audioLength : requestedPlayTime;
                _tempo ??= new TempoMap(_chart);
                _chart.PlayTick = CalculatePlayTickForPlayTime(_tempo, _chart.PlayTime, _chart.AudioOriginTick);
                _lastPlayableTick = CalculateLastPlayableTick();
                _lastPlayableTickReached = false;
                break;
            case "audio_origin_tick":
                if (TryInt(out var originTick) && originTick >= 0)
                {
                    _chart.AudioOriginTick = originTick;
                    _tempo ??= new TempoMap(_chart);
                    _chart.PlayTick = CalculatePlayTickForPlayTime(_tempo, _chart.PlayTime, _chart.AudioOriginTick);
                    _lastPlayableTick = CalculateLastPlayableTick();
                    _lastPlayableTickReached = false;
                }
                else { _statusMessage = "Audio origin tick cannot be negative."; return; }
                break;
        }
        if (field is "ticks_per_measure" or "initial_chart_bpm")
        {
            _tempo = new TempoMap(_chart);
            _projection.SetTempo(_tempo);
            _projection.RebuildPrecomputedNoteMotionPaths();
        }
        if (initialGearChanged)
            RefreshEditorPreviewAfterInitialGearChange();

        ReconcilePlayTickAndPlayTime();
        // Keep the native track-16 Play End marker aligned whenever an edited
        // metadata field recalculates the Play Tick endpoint.
        AresLoader.SynchronizePlayTickMarker(_chart);
        if (field is "play_time" or "audio_origin_tick")
        {
            // Changing the playable range changes which notes contribute to the
            // score budget. SynchronizePlayTickMarker also rebuilds Chart.Events,
            // so refresh the Playfield's derived event list and score lookup now;
            // otherwise later notes can render but have no score entry/hit effect
            // until an unrelated edit happens to trigger a full chart refresh.
            RebuildRenderEventCache();
            BuildScoreModel();
            _lastPlayableTick = CalculateLastPlayableTick();
            _lastPlayableTickReached = false;
        }
        SyncSharedEditorMetadataToDifficultyStates();
        StoreActiveEditorDifficulty();
        MarkEditorDirty();
        if (!preserveEditingState)
        {
            _editorMetaEditingField = null;
            _editorMetaInputCaretIndex = 0;
            _editorMetaInputText = string.Empty;
            _editorMetaBbCodeStripOpen = false;
            _editorMetaBbCodeStripField = null;
            _statusMessage = "Metadata updated.";
        }
    }

    private bool TryGetEditorMetaInputCharacter(KeyboardState keyboard, KeyboardState previousKeyboard,
        Func<Keys, bool> isKeyPressed, out char character)
    {
        var shift = keyboard.IsKeyDown(Keys.LeftShift) || keyboard.IsKeyDown(Keys.RightShift);
        var capsLock = false;
        try { capsLock = System.Windows.Forms.Control.IsKeyLocked(System.Windows.Forms.Keys.CapsLock); }
        catch { /* Keep a usable default if the desktop keyboard state is unavailable. */ }
        // Prefer a freshly pressed character when another key reaches its repeat
        // interval on the same frame (for example, a user starts typing while an
        // arrow key is still held).
        var candidateKeys = keyboard.GetPressedKeys()
            .Where(isKeyPressed)
            .OrderByDescending(key => !previousKeyboard.IsKeyDown(key));
        foreach (var key in candidateKeys)
        {
            var name = key.ToString();
            if (name.Length == 1 && char.IsLetter(name[0]))
            {
                var uppercase = shift ^ capsLock;
                character = uppercase ? char.ToUpperInvariant(name[0]) : char.ToLowerInvariant(name[0]);
                return true;
            }
            if (name.Length == 2 && name[0] == 'D' && char.IsDigit(name[1]))
            {
                var number = name[1] - '0';
                const string shiftedNumbers = ")!@#$%^&*(";
                character = shift ? shiftedNumbers[number] : name[1];
                return true;
            }
            if (name.StartsWith("NumPad", StringComparison.Ordinal) && name.Length == 7 && char.IsDigit(name[6])) { character = name[6]; return true; }
            switch (key)
            {
                case Keys.Space: character = ' '; return true;
                case Keys.OemPeriod: character = shift ? '>' : '.'; return true;
                case Keys.OemComma: character = shift ? '<' : ','; return true;
                case Keys.OemMinus: character = shift ? '_' : '-'; return true;
                case Keys.OemPlus: character = shift ? '+' : '='; return true;
                case Keys.OemQuestion: character = shift ? '?' : '/'; return true;
                case Keys.OemPipe: character = shift ? '|' : '\\'; return true;
                case Keys.OemSemicolon: character = shift ? ':' : ';'; return true;
                case Keys.OemQuotes: character = shift ? '"' : '\''; return true;
                case Keys.OemOpenBrackets: character = shift ? '{' : '['; return true;
                case Keys.OemCloseBrackets: character = shift ? '}' : ']'; return true;
                case Keys.OemTilde: character = shift ? '~' : '`'; return true;
                case Keys.Decimal: character = '.'; return true;
                case Keys.Divide: character = '/'; return true;
            }
        }
        character = default;
        return false;
    }

    private void CancelEditorMetaField()
    {
        // The input buffer is intentionally separate from AresChart. The configured
        // editor cancel binding drops it; commit or clicking outside saves the value.
        _editorMetaEditingField = null;
        _editorMetaInputText = string.Empty;
        _editorMetaInputCaretIndex = 0;
        _editorMetaInputReplaceOnNextKey = false;
        _editorMetaBbCodeStripOpen = false;
        _editorMetaBbCodeStripField = null;
        EndEditorTextFieldMouseSelection();
    }

    private void CommitEditorMetaFieldOnBlur()
    {
        if (_editorMetaEditingField is null) return;
        CommitEditorMetaField();
        // Invalid values are rejected by CommitEditorMetaField. Clicking away still
        // ends typing mode, keeping the prior chart value instead of trapping focus.
        if (_editorMetaEditingField is not null) CancelEditorMetaField();
        EndEditorTextFieldMouseSelection();
    }

    private void HandleEditorMetaKeyboard(KeyboardState keyboard, KeyboardState previousKeyboard)
    {
        if (_editorBackgroundVideoImportSettingsOpen)
        {
            if (KeybindSettings.IsPressed("editor_cancel") || KeybindSettings.IsPressed("menu_back"))
                CloseEditorBackgroundVideoImportSettings();
            return;
        }

        if (_editorVisualizerSettingsOpen)
        {
            if (KeybindSettings.IsPressed("editor_cancel") || KeybindSettings.IsPressed("menu_back"))
            {
                SaveEditorPreviewVideoVisualizerSettings();
                CloseEditorVisualizerSettings();
            }
            return;
        }
        if (_editorMetaEditingField is null) return;

        var id = "meta:" + _editorMetaEditingField;
        // Let text editing own Backspace/Delete/arrows/printable keys before checking
        // configurable field actions. Otherwise a key assigned to Cancel/Commit/Tab
        // can also cancel or commit while the user is trying to edit the same key.
        if (HandleEditorTextFieldKeyboard(id, ref _editorMetaInputText, ref _editorMetaInputCaretIndex,
                ref _editorMetaSelectionAnchor, ref _editorMetaInputReplaceOnNextKey,
                keyboard, previousKeyboard, _editorMetaEditingField == "adb_pair_code"
                    ? static (current, c) => char.IsDigit(c) && current.Length < 6
                    : static (_, c) => !char.IsControl(c)))
            return;

        if (KeybindSettings.IsPressed("editor_cancel") ||
            (_editorLanTestAdbWizardOpen && KeybindSettings.IsPressed("menu_back")))
        {
            CancelEditorMetaField();
            return;
        }
        if (KeybindSettings.IsTextFieldCommitPressed())
        {
            CommitEditorMetaField();
            if (_editorMetaEditingField is null) EndEditorTextFieldMouseSelection();
            else _editorTextActiveFieldId = "meta:" + _editorMetaEditingField;
            return;
        }
        var nextField = KeybindSettings.IsPressed("editor_field_next");
        var previousField = KeybindSettings.IsPressed("editor_field_previous");
        if (nextField || previousField)
        {
            var oldField = _editorMetaEditingField;
            CommitEditorMetaField();
            if (_editorMetaEditingField is null)
            {
                EndEditorTextFieldMouseSelection();
                FocusNextEditorMetaTextField(oldField, previousField);
            }
        }
    }

    private void FocusNextEditorMetaTextField(string? oldField, bool backwards)
    {
        if (IsEditorLanTestAdbTextField(oldField))
        {
            var adbFields = new[] { "adb_pair_address", "adb_pair_code" };
            var adbIndex = Array.IndexOf(adbFields, oldField);
            var nextAdb = adbFields[(adbIndex + (backwards ? -1 : 1) + adbFields.Length) % adbFields.Length];
            _editorMetaEditingField = nextAdb;
            _editorMetaInputText = GetEditorMetaFieldValue(nextAdb, string.Empty);
            _editorMetaInputCaretIndex = _editorMetaInputText.Length;
            _editorMetaSelectionAnchor = _editorMetaInputCaretIndex;
            _editorMetaInputReplaceOnNextKey = false;
            _editorTextActiveFieldId = "meta:" + nextAdb;
            var adbButtonId = "editor_lan_" + nextAdb;
            _editorTextActiveBounds = _chartEditorInterfaceRuntime.TryGetUiButtonBounds(adbButtonId, out var adbBounds)
                ? adbBounds : Rectangle.Empty;
            _editorTextMouseSelecting = false;
            return;
        }
        var rows = GetEditorMetaRows(_tempo?.SecondsToTick(_playSeconds) ?? 0.0);
        var fields = rows.Select(row => GetEditorMetaFieldKey(row.Label))
            .Where(key => key is not null).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (fields.Count == 0) return;
        var index = fields.FindIndex(key => string.Equals(key, oldField, StringComparison.OrdinalIgnoreCase));
        var next = index < 0 ? 0 : (index + (backwards ? -1 : 1) + fields.Count) % fields.Count;
        _editorMetaEditingField = fields[next];
        _editorMetaInputText = GetEditorMetaFieldValue(fields[next], string.Empty);
        _editorMetaInputCaretIndex = _editorMetaInputText.Length;
        _editorMetaSelectionAnchor = _editorMetaInputCaretIndex;
        _editorMetaInputReplaceOnNextKey = false;
        _editorTextActiveFieldId = "meta:" + fields[next];
        var indexInRows = rows.FindIndex(row => string.Equals(GetEditorMetaFieldKey(row.Label), fields[next], StringComparison.OrdinalIgnoreCase));
        var (virtualWidth, virtualHeight) = GetVirtualResolution(_graphics.Viewport.Width, _graphics.Viewport.Height);
        _editorTextActiveBounds = indexInRows >= 0
            ? GetEditorMetaInterfaceFieldBounds(indexInRows, virtualWidth, virtualHeight)
            : Rectangle.Empty;
        _editorTextMouseSelecting = false;
    }

    public void HandleChartEditorInput(KeyboardState keyboard, KeyboardState previousKeyboard)
    {
        if (!_chartEditorMode || _chart is null || _tempo is null)
            return;

        // Modal confirmation dialogs own editor keyboard input until dismissed.
        // Support the global menu Back/Confirm bindings as well as the editor's
        // Cancel and text-field Commit bindings. Cancel wins if bindings overlap.
        if (_editorCreateDifficultyConfirmOpen || _editorMetaDeleteConfirmOpen)
        {
            if (KeybindSettings.IsPressed("editor_cancel") || KeybindSettings.IsPressed("menu_back"))
            {
                if (_editorCreateDifficultyConfirmOpen)
                    CancelCreateEditorDifficulty();
                else
                    _editorMetaDeleteConfirmOpen = false;
                return;
            }

            if (KeybindSettings.IsPressed("menu_confirm") || KeybindSettings.IsPressed("editor_field_commit"))
            {
                if (_editorCreateDifficultyConfirmOpen)
                    ConfirmCreateEditorDifficulty();
                else
                    DeleteEditorDifficultyFromSession();
                return;
            }

            return;
        }

        if (_editorPanelAnimationBankCopyModalOpen)
        {
            if (KeybindSettings.IsPressed("editor_cancel") || KeybindSettings.IsPressed("menu_back"))
                CloseEditorPanelAnimationBankCopyModal();
            return;
        }

        if (_editorBackgroundVideoImportSettingsOpen)
        {
            if (_editorVisualizerEditingField is "background_video_fps" or "background_video_height")
            {
                var editingHeight = string.Equals(_editorVisualizerEditingField,
                    "background_video_height", StringComparison.Ordinal);
                UpdateEditorTextFieldMouseDrag();
                if (HandleEditorTextFieldKeyboard("visualizer:" + _editorVisualizerEditingField,
                        ref _editorVisualizerEditingText, ref _editorVisualizerEditingCaret,
                        ref _editorVisualizerEditingSelectionAnchor,
                        ref _editorVisualizerEditingReplaceOnNextKey,
                        keyboard, previousKeyboard,
                        (current, character) => editingHeight
                            ? current.Length < 4 && char.IsDigit(character)
                            : current.Length < 10 && (char.IsDigit(character) ||
                                ((character == '.' || character == ',') &&
                                 !current.Contains('.') && !current.Contains(',')))))
                    return;

                if (KeybindSettings.IsPressed("editor_cancel") || KeybindSettings.IsPressed("menu_back"))
                {
                    CancelEditorVisualizerValueEdit();
                    return;
                }
                if (KeybindSettings.IsTextFieldCommitPressed() ||
                    KeybindSettings.IsPressed("editor_field_next") ||
                    KeybindSettings.IsPressed("editor_field_previous"))
                    CommitEditorVisualizerValueEdit();
                return;
            }

            if (KeybindSettings.IsPressed("editor_cancel") || KeybindSettings.IsPressed("menu_back"))
                CloseEditorBackgroundVideoImportSettings();
            return;
        }

        if (_editorVisualizerSettingsOpen)
        {
            if (_editorVisualizerEditingField is { } visualizerField)
            {
                UpdateEditorTextFieldMouseDrag();
                if (HandleEditorTextFieldKeyboard("visualizer:" + visualizerField,
                        ref _editorVisualizerEditingText, ref _editorVisualizerEditingCaret,
                        ref _editorVisualizerEditingSelectionAnchor,
                        ref _editorVisualizerEditingReplaceOnNextKey,
                        keyboard, previousKeyboard,
                        static (current, character) => char.IsDigit(character) && current.Length < 3))
                    return;

                if (KeybindSettings.IsPressed("editor_cancel") || KeybindSettings.IsPressed("menu_back"))
                {
                    CancelEditorVisualizerValueEdit();
                    return;
                }
                if (KeybindSettings.IsTextFieldCommitPressed() ||
                    KeybindSettings.IsPressed("editor_field_next") ||
                    KeybindSettings.IsPressed("editor_field_previous"))
                    CommitEditorVisualizerValueEdit();
                return;
            }

            if (KeybindSettings.IsPressed("editor_cancel") || KeybindSettings.IsPressed("menu_back"))
            {
                SaveEditorPreviewVideoVisualizerSettings();
                CloseEditorVisualizerSettings();
            }
            return;
        }

        if (_editorMetaExportExpanded && KeybindSettings.IsPressed("editor_cancel"))
        {
            _editorMetaExportExpanded = false;
            _statusMessage = "Export options closed.";
            return;
        }

        UpdateEditorTextFieldMouseDrag();
        if (_editorMetaEditingField is not null)
        {
            HandleEditorMetaKeyboard(keyboard, previousKeyboard);
            return;
        }
        if (_editorLanTestAdbWizardOpen &&
            (KeybindSettings.IsPressed("editor_cancel") || KeybindSettings.IsPressed("menu_back")))
        {
            CloseEditorLanTestAdbWizard();
            return;
        }
        if (_editorDurationInputFocused)
        {
            if (HandleEditorTextFieldKeyboard("duration", ref _editorDurationInputText,
                    ref _editorDurationInputCaretIndex, ref _editorDurationSelectionAnchor,
                    ref _editorDurationInputReplaceOnNextKey, keyboard, previousKeyboard,
                    static (_, c) => char.IsDigit(c)))
                return;
            if (KeybindSettings.IsPressed("editor_cancel"))
            {
                _editorDurationInputFocused = false;
                _editorDurationInputReplaceOnNextKey = false;
                _editorDurationInputText = string.Empty;
                EndEditorTextFieldMouseSelection();
                _statusMessage = "Duration edit cancelled; the previous value was kept.";
                return;
            }
            if (KeybindSettings.IsTextFieldCommitPressed() || KeybindSettings.IsPressed("editor_field_next") || KeybindSettings.IsPressed("editor_field_previous"))
            {
                if (TryCommitEditorDurationInput())
                {
                    _editorDurationInputFocused = false;
                    _editorDurationInputReplaceOnNextKey = false;
                    _editorDurationInputText = string.Empty;
                    EndEditorTextFieldMouseSelection();
                }
            }
            return;
        }
        if (_editorStutterInputField != EditorStutterInputField.None)
        {
            var allowBeatFraction = IsEditorBeatValueField(_editorStutterInputField);
            if (HandleEditorTextFieldKeyboard("stutter:" + _editorStutterInputField,
                    ref _editorStutterInputText, ref _editorStutterInputCaretIndex,
                    ref _editorStutterSelectionAnchor, ref _editorStutterInputReplaceOnNextKey,
                    keyboard, previousKeyboard, (current, c) =>
                    {
                        if (char.IsDigit(c)) return true;
                        if (c == '.' && !current.Contains('.') && !current.Contains('/')) return true;
                        return c == '/' && allowBeatFraction && !current.Contains('/') && !current.Contains('.');
                    }))
                return;
            if (KeybindSettings.IsPressed("editor_cancel"))
            {
                _editorStutterInputField = EditorStutterInputField.None;
                _editorStutterInputReplaceOnNextKey = false;
                _editorStutterInputText = string.Empty;
                EndEditorTextFieldMouseSelection();
                _statusMessage = "Generator value edit cancelled.";
                return;
            }
            if (KeybindSettings.IsTextFieldCommitPressed() || KeybindSettings.IsPressed("editor_field_next") || KeybindSettings.IsPressed("editor_field_previous"))
            {
                if (TryCommitEditorStutterInput())
                {
                    _editorStutterInputField = EditorStutterInputField.None;
                    _editorStutterInputReplaceOnNextKey = false;
                    _editorStutterInputText = string.Empty;
                    EndEditorTextFieldMouseSelection();
                }
            }
            return;
        }
        if (_editorBpmInputFocused)
        {
            if (HandleEditorTextFieldKeyboard("bpm", ref _editorBpmInputText,
                    ref _editorBpmInputCaretIndex, ref _editorBpmSelectionAnchor,
                    ref _editorBpmInputReplaceOnNextKey, keyboard, previousKeyboard,
                    static (current, c) => char.IsDigit(c) || (c == '.' && !current.Contains('.'))))
                return;
            if (KeybindSettings.IsPressed("editor_cancel"))
            {
                _editorBpmInputFocused = false;
                _editorBpmInputReplaceOnNextKey = false;
                _editorBpmPlacementPending = false;
                if (_editorSelectedTempoEvent is not null)
                    _editorBpmInputText = _editorSelectedTempoEvent.Value.ToString("0.##", CultureInfo.InvariantCulture);
                else
                    SetEditorBpmInputFromCurrentTick();
                _editorBpmSelectionAnchor = _editorBpmInputCaretIndex = _editorBpmInputText.Length;
                EndEditorTextFieldMouseSelection();
                return;
            }
            if (KeybindSettings.IsTextFieldCommitPressed() || KeybindSettings.IsPressed("editor_field_next") || KeybindSettings.IsPressed("editor_field_previous"))
            {
                if (TryParseEditorBpmInput(out var enteredBpm))
                {
                    if (_editorSelectedTempoEvent is not null)
                    {
                        EditSelectedEditorTempoChanger(enteredBpm);
                        _editorBpmPlacementPending = false;
                    }
                    else
                    {
                        _editorBpmPlacementPending = true;
                    }
                    _editorBpmInputText = enteredBpm.ToString("0.##", CultureInfo.InvariantCulture);
                    _editorBpmInputCaretIndex = _editorBpmInputText.Length;
                    _editorBpmSelectionAnchor = _editorBpmInputCaretIndex;
                    _editorBpmInputFocused = false;
                    _editorBpmInputReplaceOnNextKey = false;
                    EndEditorTextFieldMouseSelection();
                    _statusMessage = _editorSelectedTempoEvent is not null
                        ? $"Tempo change at tick {_editorSelectedTempoEvent.Tick} set to {enteredBpm:0.##} BPM."
                        : $"BPM {enteredBpm:0.##} ready. Tap the lane to place a tempo change.";
                }
                else
                {
                    _statusMessage = "Enter a BPM of at least 1 that fits the chart's numeric format.";
                }
            }
            return;
        }

        if (KeybindSettings.IsPressed("editor_cancel") && _editorSelectLockAnchorPlanted)
        {
            ClearEditorSelectLockAnchor();
            _statusMessage = "Select-Lock anchor cancelled.";
            return;
        }

        if (KeybindSettings.IsPressed("editor_cancel") &&
            (_editorLanTestSegmentStartPlacementPending || _editorLanTestSegmentEndPlacementPending))
        {
            var wasStart = _editorLanTestSegmentStartPlacementPending;
            _editorLanTestSegmentStartPlacementPending = false;
            _editorLanTestSegmentEndPlacementPending = false;
            _statusMessage = wasStart ? "Test segment start placement cancelled." : "Test segment end placement cancelled.";
            return;
        }

        if (KeybindSettings.IsPressed("editor_cancel") &&
            (_editorNoteGroupPlacementArmed || _editorNoteGroupEditMode))
        {
            if (_editorNoteGroupEditMode)
            {
                ExitEditorNoteGroupEditMode("EDIT GROUP cancelled. Selecting one note selects its whole instance again.");
            }
            else
            {
                _editorNoteGroupPlacementArmed = false;
                _statusMessage = "Group instance placement cancelled.";
            }
            return;
        }
        if (HandleEditorDebugKeybinds())
            return;
        if (KeybindSettings.IsPressed("editor_cancel") && (_editorStutterStartPlacementPending || _editorStutterEndPlacementPending))
        {
            var wasStart = _editorStutterStartPlacementPending;
            _editorStutterStartPlacementPending = false;
            _editorStutterEndPlacementPending = false;
            _statusMessage = wasStart ? "Start placement cancelled." : "End placement cancelled.";
            return;
        }
        if (KeybindSettings.IsPressed("editor_cancel") && _editorSuperFlickPlacementPending)
        {
            CancelEditorSuperFlickPlacement("SuperFlick placement cancelled because no target bank was selected.");
            return;
        }
        if (KeybindSettings.IsPressed("editor_cancel") && _editorSuperFlickTool == EditorSuperFlickTool.Place)
        {
            CancelEditorSuperFlickPlacement("SuperFlick tool off. Tap a lane to select a note or tick.", deactivateTool: true);
            return;
        }
        if (KeybindSettings.IsPressed("editor_cancel") && !_editorPanelsViewEnabled &&
            (_editorConnectorMode || _editorPlacementEnabled))
        {
            _editorConnectorMode = false;
            _editorPlacementEnabled = false;
            _editorSuperFlickTool = EditorSuperFlickTool.None;
            _statusMessage = "Editor tool off. Tap a lane to select a note or tick.";
            return;
        }
        if (_editorPanelsViewEnabled && KeybindSettings.IsPressed("editor_cancel") && _editorConnectorMode)
        {
            _editorConnectorMode = false;
            _editorPanelsConnectorAwaitTarget = false;
            _editorPanelsConnectorPreviewValid = false;
            _statusMessage = "Panel connector tool off.";
            return;
        }
        if (_editorPanelsViewEnabled && KeybindSettings.IsPressed("editor_cancel") && _editorPlacementEnabled)
        {
            _editorPlacementEnabled = false;
            _editorPanelsPlacementPending = false;
            _editorPanelsPendingPlacementTrack = -1;
            _editorPanelsMarqueeArmed = false;
            _editorPanelsMarqueeSelecting = false;
            _statusMessage = "Panel placement tool off. Drag on empty space to multi-select panel notes.";
            return;
        }
        if (KeybindSettings.IsPressed("editor_cancel") && _editorBpmPlacementPending)
        {
            _editorBpmPlacementPending = false;
            _statusMessage = "Tempo placement cancelled.";
            return;
        }
        if (KeybindSettings.IsPressed("editor_cancel") && _editorMenuSection != EditorMenuSection.None)
        {
            _editorMenuSection = EditorMenuSection.None;
            _statusMessage = "Editor submenu closed.";
            return;
        }
        // Delete selection before command dispatch. In particular, menu_back and
        // editor_delete may share Backspace; the chart editor must delete the note
        // rather than allowing global Back navigation to consume that key first.
        if (_editorPanelsViewEnabled)
        {
            if (KeybindSettings.IsPressed("editor_delete_family"))
                DeleteSelectedEditorNoteFamily();
            else if (KeybindSettings.IsPressed("editor_delete"))
                DeleteSelectedEditorNote();
            else if (HandleEditorCommandKeybinds())
                return;
            return; // Ordinary gameplay note tools must not leak into panel tracks.
        }

        if (KeybindSettings.IsPressed("editor_delete_family"))
        {
            DeleteSelectedEditorNoteFamily();
            return;
        }
        if (KeybindSettings.IsPressed("editor_delete"))
        {
            if (_editorSelectedTempoEvent is not null) DeleteSelectedEditorTempoChanger();
            else DeleteSelectedEditorNote();
            return;
        }
        if (HandleEditorCommandKeybinds())
            return;

        if (HandleEditorToolKeybinds())
            return;

    }

    private readonly record struct EditorTimelinePoint(
        ChartEvent Event,
        int OldTick,
        int OldEndTick,
        double OldStartSeconds,
        double OldEndSeconds);

    private static bool TryGetEditorBpmInputCharacter(KeyboardState keyboard, KeyboardState previousKeyboard,
        out char character, bool allowSlash = false)
    {
        var mappings = new (Keys Key, char Character)[]
        {
            (Keys.D0, '0'), (Keys.D1, '1'), (Keys.D2, '2'), (Keys.D3, '3'), (Keys.D4, '4'),
            (Keys.D5, '5'), (Keys.D6, '6'), (Keys.D7, '7'), (Keys.D8, '8'), (Keys.D9, '9'),
            (Keys.NumPad0, '0'), (Keys.NumPad1, '1'), (Keys.NumPad2, '2'), (Keys.NumPad3, '3'),
            (Keys.NumPad4, '4'), (Keys.NumPad5, '5'), (Keys.NumPad6, '6'), (Keys.NumPad7, '7'),
            (Keys.NumPad8, '8'), (Keys.NumPad9, '9'), (Keys.OemPeriod, '.'), (Keys.Decimal, '.')
        };
        foreach (var mapping in mappings)
        {
            if (keyboard.IsKeyDown(mapping.Key) && !previousKeyboard.IsKeyDown(mapping.Key))
            {
                character = mapping.Character;
                return true;
            }
        }
        if (allowSlash)
        {
            foreach (var slashKey in new[] { Keys.Divide, Keys.OemQuestion })
            {
                if (!keyboard.IsKeyDown(slashKey) || previousKeyboard.IsKeyDown(slashKey))
                    continue;
                character = '/';
                return true;
            }
        }
        character = default;
        return false;
    }

    private void SetEditorBpmInputFromCurrentTick()
    {
        _editorBpmInputPreserveOnRefocus = false;
        if (_tempo is null)
            return;
        var tick = _tempo.SecondsToTick(_playSeconds);
        _editorBpmInputText = _tempo.BpmAt(tick).ToString("0.##", CultureInfo.InvariantCulture);
        _editorBpmInputCaretIndex = _editorBpmInputText.Length;
    }

    private bool TryParseEditorBpmInput(out double bpm)
    {
        return double.TryParse(_editorBpmInputText.Trim(), NumberStyles.AllowDecimalPoint,
                   CultureInfo.InvariantCulture, out bpm) &&
               double.IsFinite(bpm) && bpm >= 1.0 && bpm <= float.MaxValue;
    }

    private bool TryCommitEditorDurationInput()
    {
        if (!int.TryParse(_editorDurationInputText.Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var duration) || duration is < 1 or > 65535)
        {
            _statusMessage = "Duration must be a whole number from 1 to 65535 ticks.";
            return false;
        }

        _editorDurationToolValue = duration;
        _editorDurationInputValuePending = true;
        _statusMessage = $"Duration set to {duration} ticks. Press APPLY to change the selected notes.";
        return true;
    }

    private void FocusEditorDurationInput(Rectangle bounds, Microsoft.Xna.Framework.Point pixel, float unit)
    {
        _editorBpmInputFocused = false;
        _editorBpmInputReplaceOnNextKey = false;
        _editorStutterInputField = EditorStutterInputField.None;
        _editorDurationInputFocused = true;
        _editorDurationInputValuePending = false;

        var selected = GetSelectedEditorDurationSelection();
        if (selected.Count > 0)
        {
            var durations = selected.Select(ev => ev.Duration).Distinct().Take(2).ToArray();
            _editorDurationInputText = durations.Length == 1
                ? durations[0].ToString(CultureInfo.InvariantCulture)
                : string.Empty;
            if (durations.Length == 1)
                _editorDurationToolValue = durations[0];
        }
        else
        {
            _editorDurationInputText = _editorDurationToolValue.ToString(CultureInfo.InvariantCulture);
        }

        _editorDurationInputCaretIndex = GetEditorNumericTextCaretIndex(
            bounds, _editorDurationInputText, pixel, unit, "duration");
        _editorDurationInputReplaceOnNextKey = false;
        _statusMessage = "Editing note duration in ticks. Move the caret with Left/Right, edit the digits, then press Enter or APPLY.";
    }

    private void FocusEditorStutterInput(EditorStutterInputField field)
    {
        _editorBpmInputFocused = false;
        _editorBpmInputReplaceOnNextKey = false;
        _editorStutterInputField = field;
        var fieldValue = field switch
        {
            EditorStutterInputField.PulseIntervalBeats => _editorStutterPulseIntervalBeats,
            EditorStutterInputField.SlowBpm => _editorStutterSlowBpm,
            EditorStutterInputField.FastBpm => _editorStutterFastBpm,
            EditorStutterInputField.SlowTimeBeats => _editorStutterSlowTimeBeats,
            EditorStutterInputField.FastTimeBeats => _editorStutterFastTimeBeats,
            EditorStutterInputField.RampStartBpm => _editorRampStartBpm,
            EditorStutterInputField.RampTargetBpm => _editorRampTargetBpm,
            EditorStutterInputField.PatternGapBeats => _editorPatternGapBeats,
            EditorStutterInputField.PatternHighBpm => _editorPatternHighBpm,
            EditorStutterInputField.PatternHighTimeBeats => _editorPatternHighTimeBeats,
            _ => 0.0
        };
        _editorStutterInputText = IsEditorBeatValueField(field)
            ? FormatEditorBeatFraction(fieldValue)
            : fieldValue.ToString("0.####", CultureInfo.InvariantCulture);
        _editorStutterInputCaretIndex = _editorStutterInputText.Length;
        _editorStutterSelectionAnchor = _editorStutterInputCaretIndex;
        _editorStutterInputReplaceOnNextKey = false;
        _editorTextActiveFieldId = "stutter:" + field;
        _editorTextActiveBounds = Rectangle.Empty;
        _editorTextMouseSelecting = false;
        var fieldLabel = field switch
        {
            EditorStutterInputField.PulseIntervalBeats => "pulse interval in beats",
            EditorStutterInputField.SlowBpm => "slow BPM",
            EditorStutterInputField.FastBpm => "fast BPM",
            EditorStutterInputField.SlowTimeBeats => "slow phase length in beats",
            EditorStutterInputField.FastTimeBeats => "fast phase length in beats",
            EditorStutterInputField.RampStartBpm => "ramp start BPM",
            EditorStutterInputField.RampTargetBpm => "ramp target BPM",
            EditorStutterInputField.PatternGapBeats => "Note-Driven gap in beats",
            EditorStutterInputField.PatternHighBpm => "Note-Driven High Speed BPM",
            EditorStutterInputField.PatternHighTimeBeats => "Note-Driven High-Speed Duration in beats",
            _ => "generator value"
        };
        _statusMessage = IsEditorBeatValueField(field)
            ? $"Editing {fieldLabel}. Enter beats as a fraction like 1/8 or 1/2, then press Enter."
            : $"Editing {fieldLabel}. Type a number and press Enter.";
    }

    private static bool IsEditorBeatValueField(EditorStutterInputField field)
        => field is EditorStutterInputField.PulseIntervalBeats or
            EditorStutterInputField.SlowTimeBeats or EditorStutterInputField.FastTimeBeats or
            EditorStutterInputField.PatternGapBeats or EditorStutterInputField.PatternHighTimeBeats;

    private static bool TryParseEditorStutterInputValue(EditorStutterInputField field, string text, out double value)
    {
        text = text.Trim();
        if (IsEditorBeatValueField(field) && text.Contains('/'))
        {
            var parts = text.Split('/');
            if (parts.Length == 2 &&
                int.TryParse(parts[0].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var numerator) &&
                int.TryParse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var denominator) &&
                numerator > 0 && denominator > 0)
            {
                value = (double)numerator / denominator;
                return double.IsFinite(value);
            }
            value = 0;
            return false;
        }
        return double.TryParse(text, NumberStyles.AllowDecimalPoint,
                   CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private string FormatEditorStutterInput(EditorStutterInputField field, double value)
        => _editorStutterInputField == field
            ? _editorStutterInputText
            : IsEditorBeatValueField(field)
                ? FormatEditorBeatFraction(value)
                : value.ToString("0.####", CultureInfo.InvariantCulture);

    private void AdjustEditorStutterInput(EditorStutterInputField field, int direction)
    {
        if (_editorStutterInputField != EditorStutterInputField.None &&
            _editorStutterInputField != field && !TryCommitEditorStutterInput())
            return;

        var current = field switch
        {
            EditorStutterInputField.PulseIntervalBeats => _editorStutterPulseIntervalBeats,
            EditorStutterInputField.SlowBpm => _editorStutterSlowBpm,
            EditorStutterInputField.FastBpm => _editorStutterFastBpm,
            EditorStutterInputField.SlowTimeBeats => _editorStutterSlowTimeBeats,
            EditorStutterInputField.FastTimeBeats => _editorStutterFastTimeBeats,
            EditorStutterInputField.RampStartBpm => _editorRampStartBpm,
            EditorStutterInputField.RampTargetBpm => _editorRampTargetBpm,
            EditorStutterInputField.PatternGapBeats => _editorPatternGapBeats,
            EditorStutterInputField.PatternHighBpm => _editorPatternHighBpm,
            EditorStutterInputField.PatternHighTimeBeats => _editorPatternHighTimeBeats,
            _ => 1.0
        };
        if (_editorStutterInputField == field &&
            TryParseEditorStutterInputValue(field, _editorStutterInputText, out var typedValue))
            current = typedValue;

        var isBeatValue = IsEditorBeatValueField(field);
        var step = isBeatValue ? 0.25 : 1.0;
        var next = current + direction * step;
        next = isBeatValue ? Math.Clamp(next, 0.015625, 256.0) : Math.Clamp(next, 1.0, float.MaxValue);

        FocusEditorStutterInput(field);
        _editorStutterInputText = IsEditorBeatValueField(field)
            ? FormatEditorBeatFraction(next)
            : next.ToString("0.####", CultureInfo.InvariantCulture);
        _editorStutterInputCaretIndex = _editorStutterInputText.Length;
        _editorStutterInputReplaceOnNextKey = false;
        _statusMessage = "Generator value adjusted. Press Enter to confirm, or generate to apply it.";
    }

    private void AdjustEditorBpmInput(int direction)
    {
        var currentTempo = _tempo is null ? 120.0 : _tempo.BpmAt(_tempo.SecondsToTick(_playSeconds));
        var baseValue = _editorSelectedTempoEvent?.Value ?? currentTempo;
        if ((_editorBpmInputFocused || _editorBpmInputPreserveOnRefocus) &&
            double.TryParse(_editorBpmInputText.Trim(), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var typed) && double.IsFinite(typed))
            baseValue = typed;
        var next = Math.Clamp(baseValue + direction, 1.0, float.MaxValue);
        _editorBpmInputText = next.ToString("0.##", CultureInfo.InvariantCulture);
        _editorBpmInputCaretIndex = _editorBpmInputText.Length;
        _editorBpmSelectionAnchor = _editorBpmInputCaretIndex;
        _editorBpmInputFocused = true;
        _editorTextActiveFieldId = "bpm";
        _editorTextActiveBounds = Rectangle.Empty;
        _editorTextMouseSelecting = false;
        _editorBpmInputReplaceOnNextKey = false;
        _editorBpmInputPreserveOnRefocus = false;
        _statusMessage = $"BPM input set to {next:0.##}. Press Enter to confirm.";
    }

    private void AdjustEditorDurationInput(int direction)
    {
        var baseValue = _editorDurationToolValue;
        if (!_editorDurationInputValuePending)
        {
            var selected = GetSelectedEditorDurationSelection();
            var selectedDurations = selected.Select(ev => ev.Duration).Distinct().Take(2).ToArray();
            if (selectedDurations.Length == 1)
                baseValue = selectedDurations[0];
        }
        if (_editorDurationInputFocused && int.TryParse(_editorDurationInputText.Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var typed))
            baseValue = typed;
        var next = Math.Clamp(baseValue + direction, 1, 65535);
        _editorDurationInputText = next.ToString(CultureInfo.InvariantCulture);
        _editorDurationInputCaretIndex = _editorDurationInputText.Length;
        _editorDurationSelectionAnchor = _editorDurationInputCaretIndex;
        _editorDurationInputFocused = true;
        _editorTextActiveFieldId = "duration";
        _editorTextActiveBounds = Rectangle.Empty;
        _editorTextMouseSelecting = false;
        _editorDurationInputReplaceOnNextKey = false;
        _editorDurationInputValuePending = true;
        _statusMessage = $"Duration input set to {next} ticks. Press Enter to confirm.";
    }

    private bool TryCommitEditorStutterInput()
    {
        if (!TryParseEditorStutterInputValue(_editorStutterInputField, _editorStutterInputText, out var value))
        {
            _statusMessage = "Enter a valid number.";
            return false;
        }

        var valid = _editorStutterInputField switch
        {
            EditorStutterInputField.PulseIntervalBeats or
                EditorStutterInputField.SlowTimeBeats or
                EditorStutterInputField.FastTimeBeats or
                EditorStutterInputField.PatternGapBeats or
                EditorStutterInputField.PatternHighTimeBeats => value >= 0.015625 && value <= 256.0,
            EditorStutterInputField.SlowBpm or EditorStutterInputField.FastBpm or
                EditorStutterInputField.RampStartBpm or EditorStutterInputField.RampTargetBpm or
                EditorStutterInputField.PatternHighBpm => value >= 1.0 && value <= float.MaxValue,
            _ => false
        };
        if (!valid)
        {
            _statusMessage = _editorStutterInputField switch
            {
                EditorStutterInputField.PulseIntervalBeats => "Pulse interval must be between 1/64 and 256 beats.",
                EditorStutterInputField.SlowTimeBeats or EditorStutterInputField.FastTimeBeats or
                    EditorStutterInputField.PatternGapBeats or EditorStutterInputField.PatternHighTimeBeats => "Beat length must be between 1/64 and 256 beats.",
                EditorStutterInputField.SlowBpm or EditorStutterInputField.FastBpm or
                    EditorStutterInputField.RampStartBpm or EditorStutterInputField.RampTargetBpm or
                    EditorStutterInputField.PatternHighBpm => "BPM must be at least 1 and fit the chart's numeric format.",
                _ => "Invalid generator value."
            };
            return false;
        }

        switch (_editorStutterInputField)
        {
            case EditorStutterInputField.PulseIntervalBeats: _editorStutterPulseIntervalBeats = value; break;
            case EditorStutterInputField.SlowBpm: _editorStutterSlowBpm = value; break;
            case EditorStutterInputField.FastBpm: _editorStutterFastBpm = value; break;
            case EditorStutterInputField.SlowTimeBeats: _editorStutterSlowTimeBeats = value; break;
            case EditorStutterInputField.FastTimeBeats: _editorStutterFastTimeBeats = value; break;
            case EditorStutterInputField.RampStartBpm: _editorRampStartBpm = value; break;
            case EditorStutterInputField.RampTargetBpm: _editorRampTargetBpm = value; break;
            case EditorStutterInputField.PatternGapBeats: _editorPatternGapBeats = value; break;
            case EditorStutterInputField.PatternHighBpm: _editorPatternHighBpm = value; break;
            case EditorStutterInputField.PatternHighTimeBeats: _editorPatternHighTimeBeats = value; break;
            default: return false;
        }
        _statusMessage = _editorStutterPattern ? "Note-Driven generator setting updated." :
            _editorStutterRamp ? "Ramp setting updated." : "Stutter value updated.";
        return true;
    }

    private static int GetEditorStutterEndTick(ChartEvent group)
        => (int)Math.Clamp((long)Math.Max(0, group.Tick) + Math.Max(1, group.Duration), 0L, int.MaxValue);

    private bool IsEditorStutterEditingRampValid()
    {
        var group = _editorStutterEditingGroup;
        return group is not null && group.Attr == 3 &&
            GetEditorStutterGroups().Any(candidate => ReferenceEquals(candidate, group));
    }

    // Move every event strictly after the selected ramp's endpoint by one shared
    // tick offset. The first following note is the anchor and lands on the next
    // one-eighth-beat gridline in the chosen direction.
    private void MoveEditorChartAfterRampEnd(int direction)
    {
        if (_chart is null || _tempo is null)
        {
            _statusMessage = "No chart is open.";
            return;
        }
        if (direction != 1 && direction != -1)
            return;
        if (!IsEditorStutterEditingRampValid())
        {
            _statusMessage = "Generate or select a ramp group before moving the rest of the chart.";
            return;
        }

        var group = _editorStutterEditingGroup!;
        var rampEndTick = GetEditorStutterEndTick(group);
        var firstNoteTick = _chart.Tracks.SelectMany(track => track.Events).Distinct()
            .Where(ev => IsRenderableNoteEvent(ev) && ev.Tick > rampEndTick)
            .Select(ev => ev.Tick)
            .DefaultIfEmpty(-1)
            .Min();
        if (firstNoteTick < 0)
        {
            _statusMessage = "There is no note after this ramp to use as the move anchor.";
            return;
        }

        var eighthBeatTicks = Math.Max(1L,
            (long)Math.Round(_tempo.TicksPerBeat / 8.0, MidpointRounding.AwayFromZero));
        // Strictly choose the next 1/8-beat gridline in the requested direction.
        // An anchor already on a gridline still moves by one subdivision.
        var targetNoteTick = direction > 0
            ? ((long)firstNoteTick / eighthBeatTicks + 1L) * eighthBeatTicks
            : (((long)firstNoteTick - 1L) / eighthBeatTicks) * eighthBeatTicks;
        if (targetNoteTick < 0 || targetNoteTick > int.MaxValue)
        {
            _statusMessage = "The note cannot move farther in that direction because its tick would overflow.";
            return;
        }
        if (targetNoteTick <= rampEndTick)
        {
            _statusMessage = "Cannot move down: the nearest 1/8-beat line would place the first note inside the ramp.";
            return;
        }

        var delta = targetNoteTick - firstNoteTick;
        if (delta == 0)
        {
            _statusMessage = "The first note is already at the requested subdivision.";
            return;
        }

        var eventsAfterRamp = _chart.Tracks.SelectMany(track => track.Events).Distinct()
            .Where(ev => ev.Tick > rampEndTick)
            .ToList();
        if (eventsAfterRamp.Count == 0)
        {
            _statusMessage = "There are no chart events after this ramp end.";
            return;
        }
        if (eventsAfterRamp.Any(ev => (long)ev.Tick + delta <= rampEndTick))
        {
            _statusMessage = "Cannot move down: another event would cross back into the ramp.";
            return;
        }
        if (eventsAfterRamp.Any(ev => (long)ev.Tick + delta < 0L || (long)ev.Tick + delta > int.MaxValue))
        {
            _statusMessage = "The chart cannot move that far because an event tick would overflow.";
            return;
        }

        var undoSnapshot = CaptureEditorChartSnapshot();
        foreach (var ev in eventsAfterRamp)
            ev.Tick = (int)((long)ev.Tick + delta);

        // Clear a selected event key that may now point at an outdated tick. The
        // ramp remains selected, so another adjustment can be made immediately.
        _selectedEventKey = null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        if (_editorSelectedTempoEvent is not null && eventsAfterRamp.Contains(_editorSelectedTempoEvent))
            _editorSelectedTempoEvent = null;

        CommitEditorUndoSnapshot(undoSnapshot);
        RefreshAfterEditorMutation();
        _editorHoverCacheValid = false;
        _statusMessage = $"Moved chart after ramp end {(direction > 0 ? "up" : "down")} by {Math.Abs(delta)} ticks; first note {firstNoteTick} → {targetNoteTick} on the 1/8-beat grid.";
    }

    // Ramp metadata is stored as short, non-rendered notes on track 30. Duration
    // stays at one tick; Velocity/Pan carry a packed 16-bit value so metadata never
    // extends chart length or looks like a long note. Reserved attributes:
    // 4 and 5 are reserved legacy fields from the former easing controls;
    // 6=resolution index, 7/8=restore BPM bits, 9=legacy correction flag;
    // 10/11=original BPM at the group's start, 12=that tempo event was reused.
    private static bool IsEditorRampMetadataEvent(ChartEvent ev)
        => ev.Track == 30 && ev.RawType == 1 && ev.Attr is >= 4 and <= 12;

    private List<ChartEvent> GetEditorRampMetadataEvents(ChartEvent group)
        => _chart is null || group.Attr is not (1 or 2 or 3)
            ? new List<ChartEvent>()
            : _chart.Tracks.SelectMany(track => track.Events).Distinct()
                .Where(ev => IsEditorRampMetadataEvent(ev) && ev.Tick == group.Tick)
                .OrderBy(ev => ev.Attr)
                .ThenBy(ev => ev.EventIndex)
                .ToList();

    private ChartEvent? FindEditorRampMetadata(ChartEvent group, int attr)
        => GetEditorRampMetadataEvents(group).FirstOrDefault(ev => ev.Attr == attr);

    private static int GetEditorRampMetadataValue(ChartEvent? ev)
        => ev is null ? 0 : ((ev.Velocity & 0xFF) << 8) | (ev.Pan & 0xFF);

    // Pattern-generator settings are short, non-rendered notes on reserved track 30.
    // Attributes 21..34 store pattern settings; 35..37 store the original start BPM
    // and whether a pre-existing tempo event was reused at the group's start.
    private static bool IsEditorPatternMetadataEvent(ChartEvent ev)
        => ev.Track == 30 && ev.RawType == 1 && ev.Attr is >= 21 and <= 37;

    private List<ChartEvent> GetEditorPatternMetadataEvents(ChartEvent group)
        => _chart is null || group.Attr != 20
            ? new List<ChartEvent>()
            : _chart.Tracks.SelectMany(track => track.Events).Distinct()
                .Where(ev => IsEditorPatternMetadataEvent(ev) && ev.Tick == group.Tick)
                .OrderBy(ev => ev.Attr)
                .ThenBy(ev => ev.EventIndex)
                .ToList();

    private List<ChartEvent> GetEditorStutterMetadataEvents(ChartEvent group)
        => group.Attr == 20
            ? GetEditorPatternMetadataEvents(group)
            : GetEditorRampMetadataEvents(group);

    private ChartEvent? FindEditorPatternMetadata(ChartEvent group, int attr)
        => GetEditorPatternMetadataEvents(group).FirstOrDefault(ev => ev.Attr == attr);

    private static int GetEditorPatternMetadataValue(ChartEvent? ev)
        => ev is null ? 0 : ((ev.Velocity & 0xFF) << 8) | (ev.Pan & 0xFF);

    private static uint GetEditorPatternMetadataUInt(ChartEvent? low, ChartEvent? high)
        => unchecked((uint)GetEditorPatternMetadataValue(low) | ((uint)GetEditorPatternMetadataValue(high) << 16));

    private static void SetEditorPatternMetadataValue(ChartEvent metadata, uint value)
    {
        metadata.Velocity = (int)((value >> 8) & 0xFF);
        metadata.Pan = (int)(value & 0xFF);
    }

    private static void SetEditorPatternMetadataUInt(
        IReadOnlyList<ChartEvent> metadataEvents, int lowAttribute, int highAttribute, uint value)
    {
        var low = metadataEvents.FirstOrDefault(ev => ev.Attr == lowAttribute);
        var high = metadataEvents.FirstOrDefault(ev => ev.Attr == highAttribute);
        if (low is null || high is null)
            return;
        SetEditorPatternMetadataValue(low, value & 0xFFFF);
        SetEditorPatternMetadataValue(high, value >> 16);
    }

    // Note-Driven groups store the original, unwarped tick origin/end so editing or
    // deleting the group can reconstruct the authored note grid. If an earlier tempo
    // edit moves this group in chart ticks, keep those saved source bounds aligned with
    // the group's new start and its unchanged real-time duration.
    private void RebaseEditorPatternSourceRangeMetadata(
        ChartEvent group, IReadOnlyList<ChartEvent> metadataEvents, double oldStartSeconds, double oldEndSeconds)
    {
        if (group.Attr != 20 || _tempo is null || !double.IsFinite(oldStartSeconds) ||
            !double.IsFinite(oldEndSeconds) || oldEndSeconds <= oldStartSeconds)
            return;

        var low = metadataEvents.FirstOrDefault(ev => ev.Attr == 27);
        var high = metadataEvents.FirstOrDefault(ev => ev.Attr == 28);
        if (low is null || high is null)
            return;
        var bits = unchecked((uint)GetEditorPatternMetadataValue(low) |
            ((uint)GetEditorPatternMetadataValue(high) << 16));
        var restoreBpm = BitConverter.Int32BitsToSingle(unchecked((int)bits));
        if (!float.IsFinite(restoreBpm) || restoreBpm < 1f || !double.IsFinite(_tempo.TicksPerBeat) || _tempo.TicksPerBeat <= 0)
            return;

        var sourceDuration = (oldEndSeconds - oldStartSeconds) * restoreBpm * _tempo.TicksPerBeat / 60.0;
        if (!double.IsFinite(sourceDuration) || sourceDuration < 1.0)
            return;
        var sourceOrigin = (uint)Math.Max(0, group.Tick);
        var sourceEndLong = (long)group.Tick + (long)Math.Round(sourceDuration, MidpointRounding.AwayFromZero);
        if (sourceEndLong <= group.Tick || sourceEndLong > int.MaxValue)
            return;
        SetEditorPatternMetadataUInt(metadataEvents, 31, 32, sourceOrigin);
        SetEditorPatternMetadataUInt(metadataEvents, 29, 30, (uint)sourceEndLong);
    }

    private double GetEditorRampRestoreBpm(ChartEvent group)
    {
        if (_chart is null)
            return 120.0;
        var low = FindEditorRampMetadata(group, 7);
        var high = FindEditorRampMetadata(group, 8);
        if (low is not null && high is not null)
        {
            var bits = unchecked((uint)GetEditorRampMetadataValue(low) | ((uint)GetEditorRampMetadataValue(high) << 16));
            var bpm = BitConverter.Int32BitsToSingle(unchecked((int)bits));
            if (float.IsFinite(bpm) && bpm >= 1f)
                return bpm;
        }

        // Best-effort fallback for ramp groups created by an earlier build that
        // did not yet store a separate restore BPM.
        var priorTempo = _chart.Tracks.SelectMany(track => track.Events)
            .Where(ev => ev.RawType == 3 && ev.Tick < group.Tick && float.IsFinite(ev.Value) && ev.Value > 0f)
            .OrderByDescending(ev => ev.Tick)
            .ThenByDescending(ev => ev.EventIndex)
            .FirstOrDefault();
        if (priorTempo is not null)
            return priorTempo.Value;
        return double.IsFinite(_chart.InitialTempo) && _chart.InitialTempo > 0
            ? _chart.InitialTempo
            : 120.0;
    }

    private List<ChartEvent> GetEditorStutterGroups()
        => _chart is null
            ? new List<ChartEvent>()
            : _chart.Tracks.SelectMany(track => track.Events).Distinct()
                .Where(ev => ev.Track == 30 && ev.RawType == 1 && (ev.Attr is 1 or 2 or 3 or 20) && ev.Duration > 0)
                .OrderBy(ev => ev.Tick)
                .ThenBy(ev => ev.EventIndex)
                .ToList();

    // Track-30 generator markers are intentionally invisible in the chart editor.
    // A failed/partial delete can therefore leave a marker that still reserves a
    // range even though its generator data is no longer usable. A Note-Driven marker
    // is valid only when its source-grid/settings metadata is intact and at least one
    // active tempo point remains inside its half-open range. Legacy Pulse/Alternate/
    // Ramp groups have no source-grid metadata, so their active tempo profile is the
    // ownership signal.
    private bool HasCompleteEditorPatternMetadata(ChartEvent group)
    {
        if (_chart is null || group.Attr != 20)
            return false;

        var metadata = GetEditorPatternMetadataEvents(group);
        for (var attribute = 21; attribute <= 32; attribute++)
        {
            if (metadata.Count(ev => ev.Attr == attribute) != 1)
                return false;
        }

        uint ReadUInt(int lowAttribute, int highAttribute)
            => GetEditorPatternMetadataUInt(
                metadata.FirstOrDefault(ev => ev.Attr == lowAttribute),
                metadata.FirstOrDefault(ev => ev.Attr == highAttribute));

        var gapTicks = (uint)GetEditorPatternMetadataValue(metadata.FirstOrDefault(ev => ev.Attr == 21));
        var highBpmBits = ReadUInt(22, 23);
        var highDurationTicks = ReadUInt(24, 25);
        var restoreBpmBits = ReadUInt(27, 28);
        var sourceEnd = ReadUInt(29, 30);
        var sourceOrigin = ReadUInt(31, 32);
        var highBpm = BitConverter.Int32BitsToSingle(unchecked((int)highBpmBits));
        var restoreBpm = BitConverter.Int32BitsToSingle(unchecked((int)restoreBpmBits));

        return gapTicks > 0 && highDurationTicks > 0 &&
            float.IsFinite(highBpm) && highBpm >= 1f &&
            float.IsFinite(restoreBpm) && restoreBpm >= 1f &&
            sourceOrigin <= int.MaxValue && sourceEnd <= int.MaxValue && sourceEnd > sourceOrigin;
    }

    private List<ChartEvent> FindEditorStaleStutterGroups(IReadOnlyCollection<ChartEvent>? knownGroups = null)
    {
        var groups = knownGroups ?? GetEditorStutterGroups();
        return groups.Where(group =>
        {
            var hasActiveTempoProfile = GetEditorStutterTempoEvents(group, includeEnd: false).Count > 0;
            return !hasActiveTempoProfile || (group.Attr == 20 && !HasCompleteEditorPatternMetadata(group));
        }).ToList();
    }

    private List<ChartEvent> FindEditorOrphanedStutterMetadataEvents(IReadOnlyCollection<ChartEvent> retainedGroups)
    {
        if (_chart is null)
            return new List<ChartEvent>();

        var retainedPatternTicks = retainedGroups.Where(group => group.Attr == 20)
            .Select(group => group.Tick).ToHashSet();
        var retainedRampTicks = retainedGroups.Where(group => group.Attr is 1 or 2 or 3)
            .Select(group => group.Tick).ToHashSet();
        return _chart.Tracks.SelectMany(track => track.Events).Distinct()
            .Where(ev => (IsEditorPatternMetadataEvent(ev) && !retainedPatternTicks.Contains(ev.Tick)) ||
                (IsEditorRampMetadataEvent(ev) && !retainedRampTicks.Contains(ev.Tick)))
            .ToList();
    }

    private (List<ChartEvent> Promote, List<ChartEvent> Remove) GetEditorStaleGroupEndingBackups(
        IReadOnlyCollection<ChartEvent> staleGroups, IReadOnlyCollection<ChartEvent> retainedGroups)
    {
        if (_chart is null || staleGroups.Count == 0)
            return (new List<ChartEvent>(), new List<ChartEvent>());

        var promote = new HashSet<ChartEvent>();
        var remove = new HashSet<ChartEvent>();
        var allDisabledTempos = _chart.Tracks.SelectMany(track => track.Events).Distinct()
            .Where(ev => ev.RawType == 30).ToList();
        foreach (var staleGroup in staleGroups)
        {
            var endTick = GetEditorStutterEndTick(staleGroup);
            // If another valid group ends here, its hidden endpoint owns this backup.
            if (retainedGroups.Any(group => GetEditorStutterEndTick(group) == endTick))
                continue;

            var backups = allDisabledTempos.Where(ev => ev.Tick == endTick).ToList();
            if (backups.Count == 0)
                continue;

            // A valid group beginning at this tick supplies the active BPM, so the
            // stale preceding group's disabled backup is no longer needed. Otherwise
            // restore the backup as a normal tempo event to preserve the chart map.
            var nextGroupStartsHere = retainedGroups.Any(group => group.Tick == endTick);
            foreach (var backup in backups)
            {
                if (nextGroupStartsHere)
                    remove.Add(backup);
                else
                    promote.Add(backup);
            }
        }
        return (promote.ToList(), remove.ToList());
    }

    private void ApplyEditorStaleStutterCleanup(
        IReadOnlyCollection<ChartEvent> staleGroups,
        IReadOnlyCollection<ChartEvent> orphanedMetadata,
        IReadOnlyCollection<ChartEvent> endingBackupsToPromote,
        IReadOnlyCollection<ChartEvent> endingBackupsToRemove)
    {
        if (_chart is null)
            return;

        var removeEvents = staleGroups.Concat(orphanedMetadata).Concat(endingBackupsToRemove)
            .Where(ev => ev is not null).ToHashSet();
        if (removeEvents.Count > 0)
        {
            foreach (var track in _chart.Tracks)
                track.Events.RemoveAll(ev => removeEvents.Contains(ev));
            _chart.Events.RemoveAll(ev => removeEvents.Contains(ev));
        }

        foreach (var backup in endingBackupsToPromote)
        {
            if (removeEvents.Contains(backup))
                continue;
            backup.RawType = 3;
            backup.Kind = "Tempo";
            backup.TypeIndex = -1;
        }

        if (_editorStutterEditingGroup is not null && staleGroups.Contains(_editorStutterEditingGroup))
        {
            _editorStutterEditingGroup = null;
            _editorSelectedTempoEvent = null;
        }
        RebuildChartTempoEventsFromTracks();
    }

    private ChartEvent? FindEditorStutterGroupForTempoTick(int tick)
        // At a shared endpoint, the active tempo belongs to the group that starts
        // there. Prefer that group over the group whose ending is backed up as disabled.
        => GetEditorStutterGroups()
            .Where(group => tick >= group.Tick && tick <= GetEditorStutterEndTick(group))
            .OrderByDescending(group => group.Tick == tick)
            .ThenBy(group => group.Tick)
            .ThenBy(group => group.EventIndex)
            .FirstOrDefault();

    private ChartEvent? FindEditorStutterGroupStartingAtTick(int tick)
        => GetEditorStutterGroups().FirstOrDefault(group => group.Tick == tick);

    private ChartEvent? FindEditorStutterGroupEndingAtTick(int tick)
        => GetEditorStutterGroups().FirstOrDefault(group => GetEditorStutterEndTick(group) == tick);

    private bool IsEditorStutterEndingTempoOverridden(ChartEvent group)
    {
        if (FindEditorDisabledTempoEndingEvent(group) is null)
            return false;

        // A disabled endpoint is also used when two generator ranges meet. In that
        // case it is the prior group's ending that is disabled, not a manual override.
        return !GetEditorStutterGroups().Any(candidate =>
            !ReferenceEquals(candidate, group) && candidate.Tick == GetEditorStutterEndTick(group));
    }

    private ChartEvent? FindEditorDisabledTempoEndingEvent(ChartEvent group)
    {
        if (_chart is null)
            return null;
        var endTick = GetEditorStutterEndTick(group);
        return _chart.Tracks.SelectMany(track => track.Events).Distinct()
            .FirstOrDefault(ev => ev.RawType == 30 && ev.Tick == endTick);
    }

    private ChartEvent? FindEditorDisabledTempoBackupForOverride(ChartEvent tempoEvent)
    {
        if (_chart is null || tempoEvent.RawType != 3)
            return null;
        var endingGroup = FindEditorStutterGroupEndingAtTick(tempoEvent.Tick);
        if (endingGroup is null)
            return null;

        // If another group starts at this tick, the active tempo is its start point,
        // while the type-30 event belongs to the preceding group's disabled ending.
        if (FindEditorStutterGroupStartingAtTick(tempoEvent.Tick) is ChartEvent startingGroup &&
            !ReferenceEquals(startingGroup, endingGroup))
            return null;

        return FindEditorDisabledTempoEndingEvent(endingGroup);
    }

    private void RemoveEditorDisabledTempoEndingEvent(ChartEvent group)
    {
        if (_chart is null)
            return;
        var disabledEndTempo = FindEditorDisabledTempoEndingEvent(group);
        if (disabledEndTempo is null)
            return;
        foreach (var track in _chart.Tracks)
            track.Events.Remove(disabledEndTempo);
        _chart.Events.Remove(disabledEndTempo);
    }

    private List<ChartEvent> GetEditorStutterTempoEvents(ChartEvent group, bool includeEnd = true)
    {
        if (_chart is null)
            return new List<ChartEvent>();
        var endTick = GetEditorStutterEndTick(group);
        var hasDisabledEndTempo = FindEditorDisabledTempoEndingEvent(group) is not null;
        return _chart.Tracks.SelectMany(track => track.Events).Distinct()
            .Where(ev => ev.RawType == 3 && ev.Tick >= group.Tick &&
                (includeEnd ? ev.Tick <= endTick : ev.Tick < endTick) &&
                // If a type-3 event sits above a type-30 backup at the group's end,
                // it is an independent override, not one of the group's generated points.
                !(hasDisabledEndTempo && ev.Tick == endTick))
            .OrderBy(ev => ev.Tick)
            .ThenBy(ev => ev.Track)
            .ThenBy(ev => ev.EventIndex)
            .ToList();
    }

    private void MoveEditorDisabledTempoBackupWithOverride(int oldTick, int newTick)
    {
        if (_chart is null || oldTick == newTick || FindEditorStutterGroupEndingAtTick(oldTick) is null)
            return;

        foreach (var disabledTempo in _chart.Tracks.SelectMany(track => track.Events)
                     .Where(ev => ev.RawType == 30 && ev.Tick == oldTick).Distinct())
            disabledTempo.Tick = newTick;
    }

    private bool EditorStutterStartTempoWasReused(ChartEvent group)
    {
        var marker = group.Attr == 20
            ? FindEditorPatternMetadata(group, 37)
            : FindEditorRampMetadata(group, 12);
        return marker is not null && GetEditorPatternMetadataValue(marker) != 0;
    }

    private double GetEditorStutterBaseBpm(ChartEvent group)
    {
        if (group.Attr is 1 or 2 or 3)
        {
            var low = FindEditorRampMetadata(group, 10);
            var high = FindEditorRampMetadata(group, 11);
            if (low is not null && high is not null)
            {
                var bits = unchecked((uint)GetEditorRampMetadataValue(low) |
                    ((uint)GetEditorRampMetadataValue(high) << 16));
                var storedBpm = BitConverter.Int32BitsToSingle(unchecked((int)bits));
                if (float.IsFinite(storedBpm) && storedBpm >= 1f)
                    return storedBpm;
            }
            if (group.Attr == 3)
                return GetEditorRampRestoreBpm(group);
        }
        if (group.Attr == 20)
        {
            var low = FindEditorPatternMetadata(group, 27);
            var high = FindEditorPatternMetadata(group, 28);
            if (low is not null && high is not null)
            {
                var bits = unchecked((uint)GetEditorPatternMetadataValue(low) |
                    ((uint)GetEditorPatternMetadataValue(high) << 16));
                var bpm = BitConverter.Int32BitsToSingle(unchecked((int)bits));
                if (float.IsFinite(bpm) && bpm >= 1f)
                    return bpm;
            }
        }

        var endTick = GetEditorStutterEndTick(group);
        var disabledEndTempo = FindEditorDisabledTempoEndingEvent(group);
        if (disabledEndTempo is not null && float.IsFinite(disabledEndTempo.Value) && disabledEndTempo.Value > 0f)
            return disabledEndTempo.Value;
        var endTempo = GetEditorStutterTempoEvents(group)
            .LastOrDefault(ev => ev.Tick == endTick && float.IsFinite(ev.Value) && ev.Value > 0f);
        if (endTempo is not null)
            return endTempo.Value;

        if (_chart is not null)
        {
            var priorTempo = _chart.Tracks.SelectMany(track => track.Events)
                .Where(ev => ev.RawType == 3 && ev.Tick < group.Tick && float.IsFinite(ev.Value) && ev.Value > 0f)
                .OrderByDescending(ev => ev.Tick)
                .ThenByDescending(ev => ev.EventIndex)
                .FirstOrDefault();
            if (priorTempo is not null)
                return priorTempo.Value;
            if (double.IsFinite(_chart.InitialTempo) && _chart.InitialTempo > 0)
                return _chart.InitialTempo;
        }
        return _tempo?.BpmAt(group.Tick) ?? 120.0;
    }

    private double GetEditorRampStartBpmForDisplay()
    {
        if (_tempo is null || _editorStutterStartTick < 0)
            return double.NaN;

        var group = _editorStutterEditingGroup;
        if (group is not null && GetEditorStutterGroups().Contains(group) &&
            _editorStutterStartTick >= group.Tick && _editorStutterStartTick <= GetEditorStutterEndTick(group))
        {
            // Editing inside an existing generator replaces that group's tempo effect,
            // so use its stored underlying chart BPM as the new default.
            return GetEditorStutterBaseBpm(group);
        }

        return _tempo.BpmAt(_editorStutterStartTick);
    }

    private static string FormatEditorBeatFraction(double beats)
    {
        if (!double.IsFinite(beats) || beats <= 0)
            return beats.ToString("0.###", CultureInfo.InvariantCulture);
        foreach (var denominator in new[] { 1, 2, 3, 4, 6, 8, 12, 16, 24, 32, 48, 64 })
        {
            var numerator = (int)Math.Round(beats * denominator, MidpointRounding.AwayFromZero);
            if (numerator <= 0 || Math.Abs((double)numerator / denominator - beats) > 0.001)
                continue;
            if (denominator == 1)
                return numerator.ToString(CultureInfo.InvariantCulture);
            var divisor = GreatestCommonDivisor(numerator, denominator);
            return $"{numerator / divisor}/{denominator / divisor}";
        }
        return beats.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static int GreatestCommonDivisor(int a, int b)
    {
        while (b != 0)
        {
            var remainder = a % b;
            a = b;
            b = remainder;
        }
        return Math.Max(1, Math.Abs(a));
    }

    // Ramps use a linear BPM change. The resolution controls only where tempo
    // events are placed; it never changes the position or shape of the curve.

    private static readonly double[] EditorRampResolutionBeats = { 0.25, 0.125 };
    private static readonly string[] EditorRampResolutionLabels = { "1/4 BEAT", "1/8 BEAT" };

    private string GetEditorStutterStartLabel(ChartEvent group)
    {
        var ticksPerBeat = Math.Max(1.0, _tempo?.TicksPerBeat ?? (_chart?.TicksPerBeat ?? 48.0));
        var groupEnd = GetEditorStutterEndTick(group);
        var internalTempos = GetEditorStutterTempoEvents(group, includeEnd: false);
        if (group.Attr == 3)
            return "BPM RAMP LINEAR";
        if (group.Attr == 20)
        {
            var gapTicks = GetEditorPatternMetadataValue(FindEditorPatternMetadata(group, 21));
            var spacingMode = GetEditorPatternMetadataValue(FindEditorPatternMetadata(group, 26));
            var gapBeats = gapTicks > 0 ? gapTicks / ticksPerBeat : 0.25;
            return $"NOTE-DRIVEN {(spacingMode == 0 ? "ADAPTIVE" : "EQUAL")} {FormatEditorBeatFraction(gapBeats)}";
        }
        if (group.Attr == 1)
        {
            var firstFast = internalTempos.FirstOrDefault(ev => ev.Tick == group.Tick);
            var intervalTarget = internalTempos.FirstOrDefault(ev => ev.Tick > group.Tick &&
                firstFast is not null && Math.Abs(ev.Value - firstFast.Value) < 0.01f);
            var intervalTicks = intervalTarget is not null
                ? intervalTarget.Tick - group.Tick
                : Math.Max(1, groupEnd - group.Tick);
            return $"STUTTER PULSE {FormatEditorBeatFraction(intervalTicks / ticksPerBeat)}";
        }

        var firstPhaseEnd = internalTempos.FirstOrDefault(ev => ev.Tick > group.Tick);
        var fastTicks = firstPhaseEnd is not null
            ? firstPhaseEnd.Tick - group.Tick
            : Math.Max(1, groupEnd - group.Tick);
        return $"STUTTER ALTERNATE {FormatEditorBeatFraction(fastTicks / ticksPerBeat)}";
    }

    private void LoadEditorStutterSettingsFromGroup(ChartEvent group)
    {
        if (_chart is null || _tempo is null)
            return;
        var startTick = group.Tick;
        var endTick = GetEditorStutterEndTick(group);
        var ticksPerBeat = Math.Max(1.0, _tempo.TicksPerBeat);
        _editorStutterEditingGroup = group;
        _editorStutterStartTick = startTick;
        _editorStutterEndTick = endTick;
        _editorStutterAlternate = group.Attr == 2;
        _editorStutterRamp = group.Attr == 3;
        _editorStutterPattern = group.Attr == 20;
        _editorStutterPatternDropdownOpen = false;
        _editorStutterStartPlacementPending = false;
        _editorStutterEndPlacementPending = false;

        var tempos = GetEditorStutterTempoEvents(group, includeEnd: _editorStutterRamp);
        var first = tempos.FirstOrDefault(ev => ev.Tick == startTick);
        if (first is not null && float.IsFinite(first.Value) && first.Value > 0)
        {
            _editorStutterFastBpm = Math.Max(first.Value, 1.0);
            if (_editorStutterRamp)
                _editorRampStartBpm = Math.Max(first.Value, 1.0);
        }

        if (_editorStutterRamp)
        {
            var endTempo = FindEditorDisabledTempoEndingEvent(group) ??
                tempos.LastOrDefault(ev => ev.Tick == endTick && float.IsFinite(ev.Value) && ev.Value > 0f);
            if (endTempo is not null && float.IsFinite(endTempo.Value) && endTempo.Value > 0f)
                _editorRampTargetBpm = Math.Max(endTempo.Value, 1.0);
            // Ignore legacy easing metadata (attrs 4 and 5). All ramps are linear now.
            var resolutionMetadata = FindEditorRampMetadata(group, 6);
            _editorRampResolutionIndex = Math.Clamp(resolutionMetadata is null ? 0 : GetEditorRampMetadataValue(resolutionMetadata),
                0, EditorRampResolutionBeats.Length - 1);
        }
        else if (_editorStutterPattern)
        {
            var gapTicks = GetEditorPatternMetadataValue(FindEditorPatternMetadata(group, 21));
            var highBpmBits = GetEditorPatternMetadataUInt(FindEditorPatternMetadata(group, 22), FindEditorPatternMetadata(group, 23));
            var durationTicks = GetEditorPatternMetadataUInt(FindEditorPatternMetadata(group, 24), FindEditorPatternMetadata(group, 25));
            var spacingMode = GetEditorPatternMetadataValue(FindEditorPatternMetadata(group, 26));
            var storedHighBpm = BitConverter.Int32BitsToSingle(unchecked((int)highBpmBits));
            if (gapTicks > 0)
                _editorPatternGapBeats = Math.Clamp(gapTicks / ticksPerBeat, 0.015625, 256.0);
            if (float.IsFinite(storedHighBpm) && storedHighBpm >= 1f)
                _editorPatternHighBpm = storedHighBpm;
            if (durationTicks > 0)
                _editorPatternHighTimeBeats = Math.Clamp(durationTicks / ticksPerBeat, 0.015625, 256.0);
            _editorPatternEqualSpacing = spacingMode != 0;
            _editorPatternIncludeHoldEnds = GetEditorPatternMetadataValue(FindEditorPatternMetadata(group, 33)) != 0;
            _editorPatternStartHigh = GetEditorPatternMetadataValue(FindEditorPatternMetadata(group, 34)) != 0;
        }
        else if (_editorStutterAlternate)
        {
            var second = tempos.FirstOrDefault(ev => ev.Tick > startTick);
            var third = second is null ? null : tempos.FirstOrDefault(ev => ev.Tick > second.Tick);
            if (second is not null)
            {
                _editorStutterSlowBpm = Math.Max(second.Value, 1.0);
                _editorStutterFastTimeBeats = Math.Clamp((second.Tick - startTick) / ticksPerBeat, 0.015625, 256.0);
            }
            if (second is not null && third is not null)
                _editorStutterSlowTimeBeats = Math.Clamp((third.Tick - second.Tick) / ticksPerBeat, 0.015625, 256.0);
        }
        else
        {
            var firstReturn = tempos.FirstOrDefault(ev => ev.Tick > startTick && Math.Abs(ev.Value - _editorStutterFastBpm) > 0.01);
            if (firstReturn is not null)
            {
                _editorStutterSlowBpm = Math.Max(firstReturn.Value, 1.0);
                _editorStutterFastTimeBeats = Math.Clamp((firstReturn.Tick - startTick) / ticksPerBeat, 0.015625, 256.0);
            }
            var nextPulse = firstReturn is null ? null : tempos.FirstOrDefault(ev => ev.Tick > firstReturn.Tick &&
                Math.Abs(ev.Value - _editorStutterFastBpm) < 0.01);
            if (nextPulse is not null)
                _editorStutterPulseIntervalBeats = Math.Clamp((nextPulse.Tick - startTick) / ticksPerBeat, 0.015625, 256.0);
            else
                _editorStutterPulseIntervalBeats = Math.Max(_editorStutterFastTimeBeats + 0.015625,
                    _editorStutterPulseIntervalBeats);
        }
    }

    private bool TryOpenEditorStutterForTempoEvent(ChartEvent tempoEvent)
    {
        // A type-3 point above a type-30 ending backup is an independent tempo
        // override. Do not route its click to the generator editor.
        if (FindEditorDisabledTempoBackupForOverride(tempoEvent) is not null)
            return false;

        var group = FindEditorStutterGroupForTempoTick(tempoEvent.Tick);
        if (group is null)
            return false;

        LoadEditorStutterSettingsFromGroup(group);
        _editorSelectedTempoEvent = tempoEvent;
        _editorMenuSection = EditorMenuSection.Stutter;
        _editorBpmInputFocused = false;
        _editorBpmInputReplaceOnNextKey = false;
        _editorBpmPlacementPending = false;
        _editorPlacementEnabled = false;
        _editorConnectorMode = false;
        _selectedEventKey = null;
        _selectedBeatTick = tempoEvent.Tick;
        _selectedBeatTrack = null;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = false;
        ClearEditorMultiSelection();
        _statusMessage = group.Attr switch
        {
            3 => $"Selected ramp group at tick {group.Tick}. Edit its settings, apply, delete the group, or ungroup it.",
            20 => $"Selected Note-Driven group at tick {group.Tick}. Edit its settings, apply, delete the group, or ungroup it.",
            _ => $"Selected stutter group at tick {group.Tick}. Edit its settings, apply, delete the group, or ungroup it."
        };
        return true;
    }

    private List<EditorTimelinePoint> CaptureEditorTimelinePoints(TempoMap oldTempo, int targetTick, ChartEvent? excludedEvent = null)
    {
        if (_chart is null)
            return new List<EditorTimelinePoint>();

        return _chart.Tracks.SelectMany(track => track.Events).Distinct()
            .Where(ev =>
            {
                var isRampMetadata = IsEditorRampMetadataEvent(ev) || IsEditorPatternMetadataEvent(ev);
                var isStutterGroup = ev.RawType == 1 && ev.Track == 30 && (ev.Attr is 1 or 2 or 3 or 20) && ev.Duration > 0;
                var endTick = isRampMetadata ? ev.Tick : isStutterGroup ? (long)ev.Tick + ev.Duration : ev.EndTick;
                return !ReferenceEquals(ev, excludedEvent) && ev.RawType != 30 &&
                    (ev.Tick > targetTick || (!isRampMetadata && ev.RawType == 1 && ev.Duration > 6 && endTick > targetTick));
            })
            .Select(ev =>
            {
                // Track 30 group Duration is a half-open group span. Ramp metadata
                // also uses Duration as a stored value, not as a note length.
                var isRampMetadata = IsEditorRampMetadataEvent(ev) || IsEditorPatternMetadataEvent(ev);
                var isStutterGroup = ev.RawType == 1 && ev.Track == 30 && (ev.Attr is 1 or 2 or 3 or 20) && ev.Duration > 0;
                var adjustedEndTick = isRampMetadata
                    ? ev.Tick
                    : isStutterGroup
                        ? (int)Math.Clamp((long)ev.Tick + ev.Duration, 0L, int.MaxValue)
                        : ev.RawType == 1 && ev.Duration > 6 ? ev.EndTick : ev.Tick;
                return new EditorTimelinePoint(
                    ev,
                    ev.Tick,
                    adjustedEndTick,
                    oldTempo.TickToSeconds(ev.Tick),
                    oldTempo.TickToSeconds(adjustedEndTick));
            })
            .OrderBy(point => point.OldTick)
            .ThenBy(point => point.Event.RawType == 3 ? 0 : 1)
            .ThenBy(point => point.Event.Track)
            .ThenBy(point => point.Event.EventIndex)
            .ToList();
    }

    private void RebuildChartTempoEventsFromTracks()
    {
        if (_chart is null)
            return;
        _chart.TempoEvents.Clear();
        foreach (var ev in _chart.Tracks.SelectMany(track => track.Events)
                     .Where(ev => ev.RawType == 3)
                     .OrderBy(ev => ev.Tick)
                     .ThenBy(ev => ev.Track)
                     .ThenBy(ev => ev.EventIndex))
        {
            if (float.IsFinite(ev.Value) && ev.Value > 0f)
                _chart.TempoEvents.Add((ev.Tick, ev.Value));
        }
    }

    // SecondsToTick is continuous, but chart events can only live on integer ticks.
    // Near a tempo boundary, simply rounding its inverse can choose the wrong side of
    // the boundary. Check nearby integer candidates against the actual playback time
    // and keep the candidate with the smallest real-time error. Do not snap these
    // remapped events to the ramp sample grid: existing notes may use finer subdivisions.
    private static int FindClosestEditorTickForSeconds(
        TempoMap tempo, double targetSeconds, int minimumTick = 0)
    {
        if (!double.IsFinite(targetSeconds) || targetSeconds <= 0)
            return Math.Max(0, minimumTick);

        var exactTick = tempo.SecondsToTick(targetSeconds);
        if (!double.IsFinite(exactTick))
            return Math.Max(0, minimumTick);

        var center = (int)Math.Clamp(Math.Round(exactTick, MidpointRounding.AwayFromZero), 0.0, int.MaxValue);
        var first = (int)Math.Clamp(Math.Floor(exactTick) - 2.0, 0.0, int.MaxValue);
        var last = (int)Math.Clamp(Math.Ceiling(exactTick) + 2.0, 0.0, int.MaxValue);
        var bestIntegerTick = Math.Max(minimumTick, center);
        var bestIntegerError = Math.Abs(tempo.TickToSeconds(bestIntegerTick) - targetSeconds);
        for (var candidate = Math.Max(minimumTick, first); candidate <= last; candidate++)
        {
            var error = Math.Abs(tempo.TickToSeconds(candidate) - targetSeconds);
            if (error < bestIntegerError || (Math.Abs(error - bestIntegerError) <= 1e-12 && Math.Abs(candidate - exactTick) < Math.Abs(bestIntegerTick - exactTick)))
            {
                bestIntegerError = error;
                bestIntegerTick = candidate;
            }
            if (candidate == int.MaxValue)
                break;
        }
        return bestIntegerTick;
    }

    private void AutoAdjustEditorTimelineAfterTempoChange(int targetTick, List<EditorTimelinePoint> timelinePoints)
    {
        if (_chart is null)
            return;

        var generatorMetadata = timelinePoints
            .Where(point => point.Event.Track == 30 && point.Event.RawType == 1 && point.Event.Duration > 0 &&
                point.Event.Attr is 1 or 2 or 3 or 20)
            .GroupBy(point => point.Event)
            .Select(points =>
            {
                var point = points.First();
                var group = point.Event;
                var metadata = GetEditorStutterMetadataEvents(group);
                return (Point: point, Group: group, Metadata: metadata);
            })
            .Where(item => item.Metadata.Count > 0)
            .ToList();

        // Keep the existing edge relationships during the remap. Re-rounding each
        // endpoint independently can make a segment one tick too short, which causes
        // LinkBuilder to disconnect it from the following point.
        var linkEdges = _chart.Links
            .Select(link => (Head: link.Head, Tail: link.Tail))
            .ToList();

        // Move future tempo markers in chronological order. When finding a new
        // tick for a marker, hide later markers from the working map. Add each
        // moved marker back before mapping the following one.
        var adjustedTempoEvents = _chart.Tracks.SelectMany(track => track.Events)
            .Where(ev => ev.RawType == 3 && ev.Tick <= targetTick)
            .OrderBy(ev => ev.Tick)
            .ThenBy(ev => ev.Track)
            .ThenBy(ev => ev.EventIndex)
            .Select(ev => (Tick: ev.Tick, Bpm: (double)ev.Value))
            .ToList();

        foreach (var point in timelinePoints.Where(point => point.Event.RawType == 3 && point.OldTick > targetTick))
        {
            _chart.TempoEvents.Clear();
            _chart.TempoEvents.AddRange(adjustedTempoEvents);
            var workingTempo = new TempoMap(_chart);
            var adjustedTick = FindClosestEditorTickForSeconds(workingTempo, point.OldStartSeconds);
            var oldTick = point.Event.Tick;
            point.Event.Tick = adjustedTick;
            MoveEditorDisabledTempoBackupWithOverride(oldTick, adjustedTick);
            adjustedTempoEvents.Add((adjustedTick, point.Event.Value));
            adjustedTempoEvents.Sort(static (a, b) => a.Tick.CompareTo(b.Tick));
        }

        RebuildChartTempoEventsFromTracks();
        var finalTempo = new TempoMap(_chart);
        foreach (var point in timelinePoints.Where(point => point.Event.RawType != 3))
        {
            var newTick = point.OldTick > targetTick
                ? FindClosestEditorTickForSeconds(finalTempo, point.OldStartSeconds)
                : point.OldTick;
            var newEndTick = point.OldEndTick > targetTick
                ? FindClosestEditorTickForSeconds(finalTempo, point.OldEndSeconds, newTick)
                : point.OldEndTick;
            point.Event.Tick = newTick;
            var isRampMetadata = IsEditorRampMetadataEvent(point.Event) || IsEditorPatternMetadataEvent(point.Event);
            var isStutterGroup = point.Event.RawType == 1 && point.Event.Track == 30 &&
                (point.Event.Attr is 1 or 2 or 3 or 20) && point.Event.Duration > 0;
            if (!isRampMetadata && point.Event.RawType == 1 && (point.Event.Duration > 6 || isStutterGroup) && point.OldEndTick > targetTick)
                point.Event.Duration = Math.Max(1, newEndTick - newTick);
        }

        // Chain spans are defined by the actual next point, not by independently
        // rounded real-time endpoints. Rebuild each saved edge's duration after all
        // points move so every link still reaches its destination.
        var chartEvents = _chart.Tracks.SelectMany(track => track.Events).ToHashSet();
        foreach (var (head, tail) in linkEdges)
        {
            if (!chartEvents.Contains(head) || !chartEvents.Contains(tail) ||
                head.NoteType is not (NoteType.LinkHead or NoteType.LinkTail) ||
                tail.NoteType != NoteType.LinkTail)
                continue;
            head.Duration = Math.Max(6, tail.Tick - head.Tick);
        }

        foreach (var item in generatorMetadata)
        {
            foreach (var metadataEvent in item.Metadata)
                metadataEvent.Tick = item.Group.Tick;
            RebaseEditorPatternSourceRangeMetadata(
                item.Group, item.Metadata, item.Point.OldStartSeconds, item.Point.OldEndSeconds);
        }
        RebuildChartTempoEventsFromTracks();
    }

    private void AutoAdjustEditorTimelineAfterStutterMutation(
        int targetTick,
        List<EditorTimelinePoint> timelinePoints,
        int minimumFutureTempoTick = 0)
    {
        if (_chart is null)
            return;

        var generatorMetadata = timelinePoints
            .Where(point => point.Event.Track == 30 && point.Event.RawType == 1 && point.Event.Duration > 0 &&
                point.Event.Attr is 1 or 2 or 3 or 20)
            .GroupBy(point => point.Event)
            .Select(points =>
            {
                var point = points.First();
                var group = point.Event;
                var metadata = GetEditorStutterMetadataEvents(group);
                return (Point: point, Group: group, Metadata: metadata);
            })
            .Where(item => item.Metadata.Count > 0)
            .ToList();
        var presentEvents = _chart.Tracks.SelectMany(track => track.Events).ToHashSet();
        var futureTempoPoints = timelinePoints
            .Where(point => point.Event.RawType == 3 && point.OldTick > targetTick && presentEvents.Contains(point.Event))
            .OrderBy(point => point.OldTick)
            .ThenBy(point => point.Event.Track)
            .ThenBy(point => point.Event.EventIndex)
            .ToList();
        var futureTempoSet = futureTempoPoints.Select(point => point.Event).ToHashSet();

        // Keep generated stutter tempo points fixed while moving pre-existing later
        // tempo points in old-time order, just like a normal BPM edit. The working
        // map excludes those not-yet-moved points so each conversion sees only the
        // already-resolved tempo timeline.
        var workingTempos = _chart.Tracks.SelectMany(track => track.Events).Distinct()
            .Where(ev => ev.RawType == 3 && !futureTempoSet.Contains(ev) && float.IsFinite(ev.Value) && ev.Value > 0f)
            .Select(ev => (ev.Tick, Bpm: (double)ev.Value))
            .OrderBy(entry => entry.Tick)
            .ToList();
        _chart.TempoEvents.Clear();
        _chart.TempoEvents.AddRange(workingTempos);

        var lastAdjustedTempoTick = minimumFutureTempoTick > 0
            ? minimumFutureTempoTick - 1
            : -1;
        foreach (var point in futureTempoPoints)
        {
            var workingTempo = new TempoMap(_chart);
            // When Auto Adjust is used to create a ramp, a later tempo marker can
            // otherwise be mapped backward into the ramp's tick range. That marker
            // then overrides one of the generated ramp samples, making the ramp
            // appear to stop before the end tick the user selected. Keep every
            // pre-existing later tempo marker after the fixed ramp endpoint, while
            // preserving their original chronological order.
            var nextAfterLast = lastAdjustedTempoTick < int.MaxValue
                ? lastAdjustedTempoTick + 1
                : int.MaxValue;
            var minimumTick = minimumFutureTempoTick > 0
                ? Math.Max(minimumFutureTempoTick, nextAfterLast)
                : 0;
            var adjustedTick = FindClosestEditorTickForSeconds(workingTempo, point.OldStartSeconds, minimumTick);
            var oldTick = point.Event.Tick;
            point.Event.Tick = adjustedTick;
            MoveEditorDisabledTempoBackupWithOverride(oldTick, adjustedTick);
            lastAdjustedTempoTick = adjustedTick;
            _chart.TempoEvents.Add((adjustedTick, point.Event.Value));
            _chart.TempoEvents.Sort(static (a, b) => a.Tick.CompareTo(b.Tick));
        }

        RebuildChartTempoEventsFromTracks();
        var finalTempo = new TempoMap(_chart);
        var linkEdges = _chart.Links.Select(link => (Head: link.Head, Tail: link.Tail)).ToList();
        foreach (var point in timelinePoints.Where(point => point.Event.RawType != 3 && presentEvents.Contains(point.Event)))
        {
            var newTick = point.OldTick > targetTick
                ? FindClosestEditorTickForSeconds(finalTempo, point.OldStartSeconds)
                : point.OldTick;
            var newEndTick = point.OldEndTick > targetTick
                ? FindClosestEditorTickForSeconds(finalTempo, point.OldEndSeconds, newTick)
                : point.OldEndTick;
            point.Event.Tick = newTick;
            var isRampMetadata = IsEditorRampMetadataEvent(point.Event) || IsEditorPatternMetadataEvent(point.Event);
            var isStutterGroup = point.Event.RawType == 1 && point.Event.Track == 30 &&
                (point.Event.Attr is 1 or 2 or 3 or 20) && point.Event.Duration > 0;
            if (!isRampMetadata && point.Event.RawType == 1 && (point.Event.Duration > 6 || isStutterGroup) && point.OldEndTick > targetTick)
                point.Event.Duration = Math.Max(1, newEndTick - newTick);
        }

        // Keep link durations joined to their actual destination after tick rounding.
        var remainingEvents = _chart.Tracks.SelectMany(track => track.Events).ToHashSet();
        foreach (var (head, tail) in linkEdges)
        {
            if (!remainingEvents.Contains(head) || !remainingEvents.Contains(tail) ||
                head.NoteType is not (NoteType.LinkHead or NoteType.LinkTail) || tail.NoteType != NoteType.LinkTail)
                continue;
            head.Duration = Math.Max(6, tail.Tick - head.Tick);
        }
        foreach (var item in generatorMetadata)
        {
            foreach (var metadataEvent in item.Metadata)
                metadataEvent.Tick = item.Group.Tick;
            RebaseEditorPatternSourceRangeMetadata(
                item.Group, item.Metadata, item.Point.OldStartSeconds, item.Point.OldEndSeconds);
        }
        RebuildChartTempoEventsFromTracks();
    }

    private void GenerateEditorPatternStutter()
    {
        if (!_chartEditorMode || _chart is null || _tempo is null)
        {
            _statusMessage = "Note-driven generation is available only while editing a chart.";
            return;
        }
        if (_editorStutterInputField != EditorStutterInputField.None)
        {
            _statusMessage = "Press Enter or Escape to finish the current generator value edit first.";
            return;
        }
        if (_editorStutterStartPlacementPending || _editorStutterEndPlacementPending)
        {
            _statusMessage = "Finish or cancel the pending Note-Driven boundary placement first.";
            return;
        }
        if (_editorStutterStartTick < 0 || _editorStutterEndTick <= _editorStutterStartTick)
        {
            _statusMessage = "Set a valid start and end tick before generating the note-driven tempo effect.";
            return;
        }

        var ticksPerBeat = _tempo.TicksPerBeat;
        if (!double.IsFinite(ticksPerBeat) || ticksPerBeat <= 0)
        {
            _statusMessage = "Note-driven generation cancelled: the chart tick grid is invalid.";
            return;
        }

        var allExistingGroups = GetEditorStutterGroups();
        var staleGroups = FindEditorStaleStutterGroups(allExistingGroups);
        var staleGroupSet = staleGroups.ToHashSet();
        var retainedGroups = allExistingGroups.Where(group => !staleGroupSet.Contains(group)).ToList();
        var orphanedMetadata = FindEditorOrphanedStutterMetadataEvents(retainedGroups);
        var staleEndingBackups = GetEditorStaleGroupEndingBackups(staleGroups, retainedGroups);
        var staleCleanupEvents = staleGroups.Concat(orphanedMetadata).Concat(staleEndingBackups.Remove).ToHashSet();

        var editingGroup = _editorStutterEditingGroup;
        if (editingGroup is not null && (!allExistingGroups.Contains(editingGroup) || staleGroupSet.Contains(editingGroup)))
        {
            editingGroup = null;
            _editorStutterEditingGroup = null;
            _editorSelectedTempoEvent = null;
        }
        if (editingGroup is not null && editingGroup.Attr != 20)
        {
            _statusMessage = "Delete the existing Pulse, Alternate, or Ramp group before generating Note-Driven; it also stores a remapped note grid.";
            return;
        }
        if (editingGroup is not null && IsEditorStutterEndingTempoOverridden(editingGroup))
        {
            _statusMessage = "This generator has an overriding tempo at its ending tick. Remove that override before editing it.";
            return;
        }

        var oldTempo = _tempo;
        var outputStartTick = Math.Max(0, _editorStutterStartTick);
        var oldGroupEndTick = editingGroup is null ? -1 : GetEditorStutterEndTick(editingGroup);
        var currentSourceRangeStart = editingGroup?.Tick ?? outputStartTick;
        var currentSourceRangeEnd = editingGroup is null ? _editorStutterEndTick : oldGroupEndTick;
        if (currentSourceRangeEnd <= currentSourceRangeStart)
        {
            _statusMessage = "Note-driven generation cancelled: the source range is empty.";
            return;
        }

        var oldGroupTempoEvents = editingGroup is null
            ? new List<ChartEvent>()
            : GetEditorStutterTempoEvents(editingGroup, includeEnd: true).ToList();
        var oldGroupTempoSet = oldGroupTempoEvents.ToHashSet();
        var oldPatternMetadataEvents = editingGroup is null
            ? new List<ChartEvent>()
            : GetEditorPatternMetadataEvents(editingGroup).ToList();
        var oldRampMetadataEvents = editingGroup is null
            ? new List<ChartEvent>()
            : GetEditorRampMetadataEvents(editingGroup).ToList();
        var restoreBpm = editingGroup is not null
            ? GetEditorStutterBaseBpm(editingGroup)
            : oldTempo.BpmAt(outputStartTick);
        if (!double.IsFinite(restoreBpm) || restoreBpm < 1.0 || restoreBpm > float.MaxValue ||
            !double.IsFinite(_editorPatternHighBpm) || _editorPatternHighBpm < 1.0 || _editorPatternHighBpm > float.MaxValue)
        {
            _statusMessage = "Note-Driven BPM values must be at least 1 and fit the chart's numeric format.";
            return;
        }

        var gapTicksDouble = Math.Round(_editorPatternGapBeats * ticksPerBeat, MidpointRounding.AwayFromZero);
        var highDurationTicksDouble = Math.Round(_editorPatternHighTimeBeats * ticksPerBeat, MidpointRounding.AwayFromZero);
        if (!double.IsFinite(gapTicksDouble) || gapTicksDouble < 1 || gapTicksDouble > ushort.MaxValue ||
            !double.IsFinite(highDurationTicksDouble) || highDurationTicksDouble < 1 || highDurationTicksDouble > int.MaxValue)
        {
            _statusMessage = "Note-Driven gap and high-speed duration must each be at least one chart tick.";
            return;
        }
        var gapTicks = (int)gapTicksDouble;
        var highDurationTicks = (int)highDurationTicksDouble;

        var isEditingPattern = editingGroup?.Attr == 20;
        var sourceOriginTick = currentSourceRangeStart;
        var sourceEndTick = currentSourceRangeEnd;
        if (isEditingPattern)
        {
            var sourceOriginLow = FindEditorPatternMetadata(editingGroup!, 31);
            var sourceOriginHigh = FindEditorPatternMetadata(editingGroup!, 32);
            var sourceEndLow = FindEditorPatternMetadata(editingGroup!, 29);
            var sourceEndHigh = FindEditorPatternMetadata(editingGroup!, 30);
            var storedOrigin = GetEditorPatternMetadataUInt(sourceOriginLow, sourceOriginHigh);
            var storedEnd = GetEditorPatternMetadataUInt(sourceEndLow, sourceEndHigh);
            if (sourceOriginLow is not null && sourceOriginHigh is not null && storedOrigin <= int.MaxValue)
                sourceOriginTick = (int)storedOrigin;
            if (sourceEndLow is not null && sourceEndHigh is not null &&
                storedEnd <= int.MaxValue && storedEnd > sourceOriginTick)
                sourceEndTick = (int)storedEnd;
        }

        var originSeconds = oldTempo.TickToSeconds(currentSourceRangeStart);
        var requestedEndSeconds = oldTempo.TickToSeconds(currentSourceRangeEnd);
        if (!double.IsFinite(originSeconds) || !double.IsFinite(requestedEndSeconds) || requestedEndSeconds <= originSeconds)
        {
            _statusMessage = "Note-driven generation cancelled: the selected range has invalid playback timing.";
            return;
        }

        double GetSourceTick(int currentTick)
        {
            if (!isEditingPattern)
                return currentTick;
            var seconds = oldTempo.TickToSeconds(currentTick);
            return sourceOriginTick + (seconds - originSeconds) * restoreBpm * ticksPerBeat / 60.0;
        }

        double GetSourceTickAtSeconds(double seconds)
            => isEditingPattern
                ? sourceOriginTick + (seconds - originSeconds) * restoreBpm * ticksPerBeat / 60.0
                : currentSourceRangeStart + (seconds - originSeconds) * ticksPerBeat * restoreBpm / 60.0;

        var sourceEndFromTime = GetSourceTickAtSeconds(requestedEndSeconds);
        if (!double.IsFinite(sourceEndFromTime) || sourceEndFromTime <= sourceOriginTick)
        {
            _statusMessage = "Note-driven generation cancelled: the selected end is before the source range.";
            return;
        }
        if (!isEditingPattern)
            sourceEndTick = currentSourceRangeEnd;
        else
            sourceEndTick = (int)Math.Clamp(Math.Round(sourceEndFromTime, MidpointRounding.AwayFromZero),
                sourceOriginTick + 1.0, int.MaxValue);

        var allPlayableNotes = _chart.Tracks.SelectMany(track => track.Events).Distinct()
            .Where(ev => ev.RawType == 1 && ev.Kind == "Note" && ev.Track is >= 0 and <= 15 &&
                ev.NoteType != NoteType.End)
            .ToList();
        var patternNotes = allPlayableNotes
            .Where(ev => ev.Tick >= currentSourceRangeStart && ev.Tick <= currentSourceRangeEnd)
            .ToList();

        var noteRecords = patternNotes.Select(ev =>
        {
            var seconds = oldTempo.TickToSeconds(ev.Tick);
            var sourceTick = GetSourceTick(ev.Tick);
            var roundedSourceTick = (int)Math.Clamp(Math.Round(sourceTick, MidpointRounding.AwayFromZero),
                sourceOriginTick, int.MaxValue);
            return (Event: ev, Seconds: seconds, SourceTick: roundedSourceTick);
        }).ToList();

        // Optional hold endpoints participate in the pattern exactly like another
        // note position. They are anchors only; the existing duration/link data is
        // mapped through the same piecewise tick map below, preserving its hit time.
        var anchorRecords = noteRecords
            .Select(record => (record.SourceTick, record.Seconds))
            .ToList();
        var holdEndRecords = new List<(ChartEvent Event, int EndTick)>();
        if (_editorPatternIncludeHoldEnds)
        {
            var seenHoldEndEvents = new HashSet<ChartEvent>();
            void AddHoldEndAnchor(ChartEvent holdEvent, int holdEndTick)
            {
                if (holdEndTick <= holdEvent.Tick || holdEndTick < currentSourceRangeStart ||
                    holdEndTick > currentSourceRangeEnd || !seenHoldEndEvents.Add(holdEvent))
                    return;

                var seconds = oldTempo.TickToSeconds(holdEndTick);
                var sourceTick = GetSourceTick(holdEndTick);
                if (!double.IsFinite(seconds) || !double.IsFinite(sourceTick))
                    return;
                var roundedSourceTick = (int)Math.Clamp(
                    Math.Round(sourceTick, MidpointRounding.AwayFromZero), sourceOriginTick, int.MaxValue);
                anchorRecords.Add((roundedSourceTick, seconds));
                holdEndRecords.Add((holdEvent, holdEndTick));
            }

            // Search the whole chart, not only note heads inside the range. A hold
            // can begin before the selected range and still end inside it; its end
            // must be included and remapped while its already-played head stays put.
            foreach (var ev in allPlayableNotes)
            {
                // Reuse the editor's canonical body-end calculation. For link
                // segments, this resolves the next connection point; for terminal
                // holds, it resolves the explicit duration endpoint. Connection
                // points already present as note heads naturally deduplicate below.
                var holdEndTick = GetEditorNoteHitEndTick(ev);
                if (holdEndTick > ev.Tick)
                    AddHoldEndAnchor(ev, holdEndTick);
            }
        }

        var anchors = anchorRecords
            .GroupBy(record => record.SourceTick)
            .Select(group => (SourceTick: group.Key, Seconds: group.Min(record => record.Seconds)))
            .OrderBy(anchor => anchor.SourceTick)
            .ToList();
        if (anchors.Count == 0 || anchors[0].SourceTick < sourceOriginTick || sourceEndTick < anchors[^1].SourceTick)
        {
            _statusMessage = _editorPatternIncludeHoldEnds
                ? "Note-Driven generation cancelled: no note or included hold-end positions were found inside the selected range."
                : "Note-Driven generation cancelled: no playable notes were found inside the selected range.";
            return;
        }

        var mappedAnchors = new List<(int SourceTick, int OutputTick, double Seconds)>(anchors.Count);
        var firstOffset = anchors[0].SourceTick - sourceOriginTick;
        var firstOutputTickLong = (long)outputStartTick + firstOffset;
        if (firstOutputTickLong > int.MaxValue)
        {
            _statusMessage = "Note-driven generation cancelled: the mapped start exceeds the chart tick range.";
            return;
        }
        mappedAnchors.Add((anchors[0].SourceTick, (int)firstOutputTickLong, anchors[0].Seconds));
        for (var index = 1; index < anchors.Count; index++)
        {
            var sourceGap = anchors[index].SourceTick - anchors[index - 1].SourceTick;
            if (sourceGap <= 0)
                continue;
            var mappedGap = _editorPatternEqualSpacing ? gapTicks : Math.Min(sourceGap, gapTicks);
            var nextOutput = (long)mappedAnchors[^1].OutputTick + mappedGap;
            if (nextOutput > int.MaxValue)
            {
                _statusMessage = "Note-driven generation cancelled: the mapped note range exceeds the chart tick range.";
                return;
            }
            mappedAnchors.Add((anchors[index].SourceTick, (int)nextOutput, anchors[index].Seconds));
        }
        if (mappedAnchors.Count == 0)
        {
            _statusMessage = "Note-driven generation cancelled: no distinct note positions were found.";
            return;
        }

        int MapSourceTick(int sourceTick)
        {
            if (sourceTick <= mappedAnchors[0].SourceTick)
                return (int)Math.Clamp((long)mappedAnchors[0].OutputTick + sourceTick - mappedAnchors[0].SourceTick, 0L, int.MaxValue);
            if (sourceTick >= mappedAnchors[^1].SourceTick)
                return (int)Math.Clamp((long)mappedAnchors[^1].OutputTick + sourceTick - mappedAnchors[^1].SourceTick, 0L, int.MaxValue);
            for (var index = 1; index < mappedAnchors.Count; index++)
            {
                var left = mappedAnchors[index - 1];
                var right = mappedAnchors[index];
                if (sourceTick > right.SourceTick)
                    continue;
                var sourceSpan = right.SourceTick - left.SourceTick;
                var outputSpan = right.OutputTick - left.OutputTick;
                var progress = (sourceTick - left.SourceTick) / (double)sourceSpan;
                return (int)Math.Clamp(Math.Round(left.OutputTick + outputSpan * progress, MidpointRounding.AwayFromZero),
                    left.OutputTick, right.OutputTick);
            }
            return mappedAnchors[^1].OutputTick;
        }

        var mappedEndTick = MapSourceTick(sourceEndTick);
        var outputDurationLong = (long)mappedEndTick - outputStartTick;
        if (mappedEndTick < mappedAnchors[^1].OutputTick || outputDurationLong < 1 || outputDurationLong > ushort.MaxValue)
        {
            _statusMessage = "Note-driven generation cancelled: the mapped range must fit a 16-bit generator duration and contain a positive span.";
            return;
        }

        var otherGroups = retainedGroups.Where(group => !ReferenceEquals(group, editingGroup)).ToList();
        var overlappingGroup = otherGroups.FirstOrDefault(group =>
            group.Tick < mappedEndTick && GetEditorStutterEndTick(group) > outputStartTick);
        if (overlappingGroup is not null)
        {
            _statusMessage = $"Note-Driven generator not applied: its mapped range overlaps the generator at tick {overlappingGroup.Tick}.";
            return;
        }

        var groupEndingAtNewStart = otherGroups.FirstOrDefault(group => GetEditorStutterEndTick(group) == outputStartTick);
        var groupStartingAtNewEnd = otherGroups.FirstOrDefault(group => group.Tick == mappedEndTick);
        var startBoundaryTempo = groupEndingAtNewStart is null ? null :
            GetEditorStutterTempoEvents(groupEndingAtNewStart, includeEnd: true)
                .FirstOrDefault(ev => ev.Tick == outputStartTick && ev.RawType == 3);
        var endBoundaryTempo = groupStartingAtNewEnd is null ? null :
            GetEditorStutterTempoEvents(groupStartingAtNewEnd, includeEnd: false)
                .FirstOrDefault(ev => ev.Tick == mappedEndTick && ev.RawType == 3);
        var allTempoEvents = _chart.Tracks.SelectMany(track => track.Events)
            .Where(ev => ev.RawType == 3).Concat(staleEndingBackups.Promote)
            .Distinct().ToList();
        var sourceRangeHasFollowingGroup = retainedGroups.Any(group =>
            !ReferenceEquals(group, editingGroup) && group.Tick == currentSourceRangeEnd);
        var conflictingSourceTempo = allTempoEvents.FirstOrDefault(ev =>
            ev.Tick >= currentSourceRangeStart && ev.Tick <= currentSourceRangeEnd &&
            !oldGroupTempoSet.Contains(ev) && ev.Tick != currentSourceRangeStart &&
            !(sourceRangeHasFollowingGroup && ev.Tick == currentSourceRangeEnd));
        if (conflictingSourceTempo is not null)
        {
            _statusMessage = $"Note-Driven generator not applied: an existing tempo change is at source tick {conflictingSourceTempo.Tick} inside the selected range. Split the range at that tempo change first.";
            return;
        }
        var oldGroupStartTempoEvent = editingGroup is null
            ? null
            : oldGroupTempoEvents.LastOrDefault(ev => ev.Tick == editingGroup.Tick && ev.RawType == 3);
        var oldGroupStartWasReused = editingGroup is not null && EditorStutterStartTempoWasReused(editingGroup);
        var reuseOldGroupStart = editingGroup is not null && outputStartTick == editingGroup.Tick
            ? oldGroupStartTempoEvent
            : null;
        var existingIndependentStartTempo = groupEndingAtNewStart is null
            ? allTempoEvents.Where(ev => ev.Tick == outputStartTick && !oldGroupTempoSet.Contains(ev))
                .OrderBy(ev => ev.EventIndex).LastOrDefault()
            : null;
        var reusedStartTempoEvent = reuseOldGroupStart ?? existingIndependentStartTempo;
        var startTempoWasExisting = reuseOldGroupStart is not null
            ? oldGroupStartWasReused
            : existingIndependentStartTempo is not null;

        if (editingGroup is not null && outputStartTick != editingGroup.Tick &&
            oldGroupStartTempoEvent is not null && oldGroupStartWasReused)
        {
            oldGroupStartTempoEvent.Value = (float)restoreBpm;
            oldGroupTempoEvents.Remove(oldGroupStartTempoEvent);
            oldGroupTempoSet.Remove(oldGroupStartTempoEvent);
        }

        var conflictingTempo = allTempoEvents.FirstOrDefault(ev =>
            ev.Tick >= outputStartTick && ev.Tick <= mappedEndTick &&
            !(outputStartTick == 0 && ev.Tick == 0) && !oldGroupTempoSet.Contains(ev) &&
            !ReferenceEquals(ev, startBoundaryTempo) && !ReferenceEquals(ev, endBoundaryTempo) &&
            !ReferenceEquals(ev, reusedStartTempoEvent));
        if (conflictingTempo is not null)
        {
            _statusMessage = $"Note-Driven generator not applied: an existing tempo change is at tick {conflictingTempo.Tick} in the mapped range. Move it or edit that generator first.";
            return;
        }

        var timelinePoints = _editorAutoAdjustBpm
            ? CaptureEditorTimelinePoints(oldTempo, Math.Max(0, currentSourceRangeEnd), editingGroup)
                .Where(point => !oldGroupTempoSet.Contains(point.Event) &&
                    !oldPatternMetadataEvents.Contains(point.Event) &&
                    !oldRampMetadataEvents.Contains(point.Event) &&
                    !patternNotes.Contains(point.Event) &&
                    !staleCleanupEvents.Contains(point.Event))
                .ToList()
            : new List<EditorTimelinePoint>();
        var undoSnapshot = CaptureEditorChartSnapshot();
        if (undoSnapshot is null)
        {
            _statusMessage = "Note-driven generation cancelled: could not capture an undo snapshot.";
            return;
        }

        // Remove hidden generator markers whose profile/settings were already
        // deleted or detached. Any surviving BPM changers are deliberately left as
        // ordinary tempo events, so the normal conflict check still protects them.
        ApplyEditorStaleStutterCleanup(
            staleGroups, orphanedMetadata, staleEndingBackups.Promote, staleEndingBackups.Remove);
        if (_editorAutoAdjustBpm)
        {
            foreach (var backup in staleEndingBackups.Promote.Where(ev => ev.Tick > currentSourceRangeEnd))
            {
                if (timelinePoints.Any(point => ReferenceEquals(point.Event, backup)))
                    continue;
                var seconds = oldTempo.TickToSeconds(backup.Tick);
                timelinePoints.Add(new EditorTimelinePoint(backup, backup.Tick, backup.Tick, seconds, seconds));
            }
        }

        // A type-30 marker at the old end belongs to a preceding generator's
        // disabled endpoint backup when another group starts there. Remove that
        // stale backup while resizing/rebuilding this group; a new one is written
        // below only if the rebuilt range still shares an endpoint.
        if (editingGroup is not null &&
            otherGroups.Any(group => group.Tick == oldGroupEndTick) &&
            FindEditorDisabledTempoEndingEvent(editingGroup) is not null)
            RemoveEditorDisabledTempoEndingEvent(editingGroup);

        if (groupEndingAtNewStart is not null)
        {
            var priorEnding = GetEditorStutterTempoEvents(groupEndingAtNewStart, includeEnd: true)
                .FirstOrDefault(ev => ev.Tick == outputStartTick && ev.RawType == 3);
            if (priorEnding is not null)
            {
                priorEnding.RawType = 30;
                priorEnding.Kind = "DisabledTempo";
                priorEnding.TypeIndex = -1;
            }
        }
        foreach (var metadataEvent in oldPatternMetadataEvents.Concat(oldRampMetadataEvents).Distinct())
        {
            foreach (var track in _chart.Tracks)
                track.Events.Remove(metadataEvent);
            _chart.Events.Remove(metadataEvent);
        }
        foreach (var tempoEvent in oldGroupTempoEvents)
        {
            if (tempoEvent.Tick == 0 || ReferenceEquals(tempoEvent, reusedStartTempoEvent))
                continue;
            foreach (var track in _chart.Tracks)
                track.Events.Remove(tempoEvent);
            _chart.Events.Remove(tempoEvent);
        }
        if (editingGroup is not null && oldGroupTempoEvents.Any(ev => ev.Tick == 0))
        {
            _chart.InitialTempo = restoreBpm;
            foreach (var tickZeroTempo in _chart.Tracks.SelectMany(track => track.Events)
                         .Where(ev => ev.RawType == 3 && ev.Tick == 0))
                tickZeroTempo.Value = (float)restoreBpm;
        }

        // Remap every playable note and its long-note endpoint through the same
        // piecewise map. The BPM profile below then makes the new tick positions
        // land at exactly the old note timestamps.
        var remappedNoteEvents = noteRecords.Select(record => record.Event).ToHashSet();
        foreach (var record in noteRecords)
        {
            var ev = record.Event;
            var oldEndTick = ev.Duration > 6 ? ev.EndTick : ev.Tick;
            var oldEndSeconds = oldTempo.TickToSeconds(oldEndTick);
            var sourceEnd = isEditingPattern ? GetSourceTickAtSeconds(oldEndSeconds) : oldEndTick;
            var roundedSourceEnd = (int)Math.Clamp(Math.Round(sourceEnd, MidpointRounding.AwayFromZero),
                sourceOriginTick, int.MaxValue);
            var newTick = MapSourceTick(record.SourceTick);
            ev.Tick = newTick;
            if (record.Event.Duration > 6)
            {
                var newEndTick = Math.Max(newTick + 1, MapSourceTick(roundedSourceEnd));
                ev.Duration = Math.Max(1, newEndTick - newTick);
            }
        }
        foreach (var holdEnd in holdEndRecords)
        {
            if (remappedNoteEvents.Contains(holdEnd.Event))
                continue;

            var sourceEnd = GetSourceTick(holdEnd.EndTick);
            var roundedSourceEnd = (int)Math.Clamp(
                Math.Round(sourceEnd, MidpointRounding.AwayFromZero), sourceOriginTick, int.MaxValue);
            var mappedHoldEndTick = MapSourceTick(roundedSourceEnd);
            if (mappedHoldEndTick <= holdEnd.Event.Tick)
            {
                _statusMessage = "Note-Driven generation cancelled: an included hold end would move to or before its note head.";
                RestoreEditorChartSnapshot(undoSnapshot);
                RefreshAfterEditorMutation();
                return;
            }
            holdEnd.Event.Duration = mappedHoldEndTick - holdEnd.Event.Tick;
        }
        foreach (var allNoteEvent in _chart.Tracks.SelectMany(track => track.Events).Distinct()
                     .Where(ev => ev.RawType == 1 && ev.Kind == "Note" && ev.Track is >= 0 and <= 15 &&
                         ev.NoteType == NoteType.End && ev.Tick >= currentSourceRangeStart && ev.Tick <= currentSourceRangeEnd))
        {
            var sourceTick = (int)Math.Clamp(Math.Round(GetSourceTick(allNoteEvent.Tick), MidpointRounding.AwayFromZero),
                sourceOriginTick, int.MaxValue);
            allNoteEvent.Tick = MapSourceTick(sourceTick);
        }
        var remainingEvents = _chart.Tracks.SelectMany(track => track.Events).ToHashSet();
        foreach (var link in _chart.Links)
        {
            if (remainingEvents.Contains(link.Head) && remainingEvents.Contains(link.Tail))
                link.Head.Duration = Math.Max(6, link.Tail.Tick - link.Head.Tick);
        }

        var tempoTrackIndex = allTempoEvents.FirstOrDefault()?.Track ?? 0;
        var tempoTrack = _chart.FindTrack(tempoTrackIndex);
        if (tempoTrack is null)
        {
            tempoTrack = new ChartTrack { TrackIndex = tempoTrackIndex };
            _chart.Tracks.Add(tempoTrack);
        }
        _chart.AresTrackCount = Math.Max(_chart.AresTrackCount, 31);
        var createdTempoEvents = new Dictionary<int, ChartEvent>();
        var lastGeneratedBpm = restoreBpm;
        void AddPatternTempo(int tick, double bpm)
        {
            if (!double.IsFinite(bpm) || bpm < 1.0 || bpm > float.MaxValue)
                throw new InvalidOperationException("A generated pattern BPM is outside the chart's numeric range.");
            if (tick == outputStartTick && reusedStartTempoEvent is not null)
            {
                reusedStartTempoEvent.Value = (float)bpm;
                createdTempoEvents[tick] = reusedStartTempoEvent;
                if (tick == 0)
                {
                    _chart.InitialTempo = bpm;
                    foreach (var tickZeroTempo in _chart.Tracks.SelectMany(track => track.Events)
                                 .Where(ev => ev.RawType == 3 && ev.Tick == 0))
                        tickZeroTempo.Value = (float)bpm;
                }
                lastGeneratedBpm = bpm;
                return;
            }
            if (createdTempoEvents.TryGetValue(tick, out var existing))
            {
                existing.Value = (float)bpm;
                lastGeneratedBpm = bpm;
                return;
            }
            var nextEventIndex = tempoTrack.Events.Count == 0 ? 0 : tempoTrack.Events.Max(ev => ev.EventIndex) + 1;
            var tempoEvent = new ChartEvent
            {
                Tick = tick,
                Track = tempoTrack.TrackIndex,
                RawType = 3,
                TypeIndex = -1,
                EventIndex = nextEventIndex,
                Kind = "Tempo",
                Value = (float)bpm
            };
            tempoTrack.Events.Add(tempoEvent);
            _chart.Events.Add(tempoEvent);
            createdTempoEvents.Add(tick, tempoEvent);
            lastGeneratedBpm = bpm;
            if (tick == 0)
            {
                _chart.InitialTempo = bpm;
                foreach (var tickZeroTempo in _chart.Tracks.SelectMany(track => track.Events)
                             .Where(ev => ev.RawType == 3 && ev.Tick == 0))
                    tickZeroTempo.Value = (float)bpm;
            }
        }

        var highestGeneratedBpm = _editorPatternHighBpm;
        var uncappedIntervals = 0;
        void AddTempoProfile(int fromTick, int toTick, double fromSeconds, double toSeconds,
            bool applyEffect, bool denseEqualSpacing = false)
        {
            var spanTicks = toTick - fromTick;
            var spanSeconds = toSeconds - fromSeconds;
            if (spanTicks <= 0 || !double.IsFinite(spanSeconds) || spanSeconds <= 0)
                return;
            var effectiveBpm = spanTicks / ticksPerBeat * 60.0 / spanSeconds;
            if (!double.IsFinite(effectiveBpm) || effectiveBpm < 1.0 || effectiveBpm > float.MaxValue)
                throw new InvalidOperationException("The hit-time-preserving BPM exceeds the chart's numeric range.");

            if (!applyEffect)
            {
                // Adaptive intervals at or below the configured gap are already
                // authored at the desired density. Keep them free of generated BPM
                // points, except when returning from a preceding slowdown/high phase.
                if (Math.Abs(lastGeneratedBpm - restoreBpm) > 0.01)
                    AddPatternTempo(fromTick, restoreBpm);
                highestGeneratedBpm = Math.Max(highestGeneratedBpm, effectiveBpm);
                return;
            }

            // The intended motion is a slowdown immediately after the note, followed
            // by the configured High Speed near the next note.
            var highTicks = Math.Min(highDurationTicks, Math.Max(1, spanTicks - 1));
            var slowTicks = spanTicks - highTicks;
            var highSeconds = highTicks / ticksPerBeat * 60.0 / _editorPatternHighBpm;
            var slowSeconds = spanSeconds - highSeconds;
            if (slowTicks > 0 && slowSeconds > 0)
            {
                var slowBpm = slowTicks / ticksPerBeat * 60.0 / slowSeconds;
                if (double.IsFinite(slowBpm) && slowBpm >= 1.0 && slowBpm < _editorPatternHighBpm)
                {
                    if (_editorPatternStartHigh)
                    {
                        AddPatternTempo(fromTick, _editorPatternHighBpm);
                        AddPatternTempo(fromTick + highTicks, slowBpm);
                    }
                    else
                    {
                        AddPatternTempo(fromTick, slowBpm);
                        AddPatternTempo(fromTick + slowTicks, _editorPatternHighBpm);
                    }
                    highestGeneratedBpm = Math.Max(highestGeneratedBpm, _editorPatternHighBpm);
                    return;
                }
            }

            // Some remapped intervals cannot fit both phases at the requested High
            // Speed. Use the exact average BPM instead of changing either hit time.
            // In Equal mode this is deliberately uncapped for denser source intervals:
            // snapping them to the larger visual gap can require a higher BPM.
            AddPatternTempo(fromTick, effectiveBpm);
            highestGeneratedBpm = Math.Max(highestGeneratedBpm, effectiveBpm);
            if (denseEqualSpacing && effectiveBpm > _editorPatternHighBpm + 0.01)
                uncappedIntervals++;
        }

        try
        {
            // Establish the underlying chart BPM at the generator boundary. Later
            // adaptive intervals can then remain event-free unless a reset is needed.
            AddPatternTempo(outputStartTick, restoreBpm);
            var firstAnchor = mappedAnchors[0];
            var firstPrefixTicks = firstAnchor.OutputTick - outputStartTick;
            if (firstPrefixTicks > 0)
                AddTempoProfile(outputStartTick, firstAnchor.OutputTick, originSeconds, firstAnchor.Seconds, applyEffect: false);

            for (var index = 0; index + 1 < mappedAnchors.Count; index++)
            {
                var current = mappedAnchors[index];
                var next = mappedAnchors[index + 1];
                var originalGap = next.SourceTick - current.SourceTick;
                var outputGap = next.OutputTick - current.OutputTick;
                var shouldStutter = _editorPatternEqualSpacing || originalGap > gapTicks;
                AddTempoProfile(current.OutputTick, next.OutputTick, current.Seconds, next.Seconds,
                    shouldStutter, denseEqualSpacing: _editorPatternEqualSpacing && originalGap < gapTicks);
            }

            var lastAnchor = mappedAnchors[^1];
            if (mappedEndTick > lastAnchor.OutputTick)
                AddTempoProfile(lastAnchor.OutputTick, mappedEndTick, lastAnchor.Seconds, requestedEndSeconds,
                    applyEffect: _editorPatternEqualSpacing || sourceEndTick - lastAnchor.SourceTick > gapTicks);
            AddPatternTempo(mappedEndTick, restoreBpm);
        }
        catch (InvalidOperationException exception)
        {
            _statusMessage = "Note-Driven generation cancelled: " + exception.Message;
            // The chart has already been mutated. Restore the snapshot before returning.
            RestoreEditorChartSnapshot(undoSnapshot);
            RefreshAfterEditorMutation();
            return;
        }

        ChartEvent groupEvent;
        if (editingGroup is not null)
        {
            groupEvent = editingGroup;
            groupEvent.Tick = outputStartTick;
            groupEvent.Track = 30;
            groupEvent.RawType = 1;
            groupEvent.Attr = 20;
            groupEvent.Duration = (int)outputDurationLong;
            groupEvent.NoteType = NoteType.Single;
            groupEvent.Kind = "Note";
        }
        else
        {
            var groupTrack = _chart.FindTrack(30);
            if (groupTrack is null)
            {
                groupTrack = new ChartTrack { TrackIndex = 30 };
                _chart.Tracks.Add(groupTrack);
            }
            groupEvent = new ChartEvent
            {
                Tick = outputStartTick,
                Track = 30,
                Attr = 20,
                RawType = 1,
                TypeIndex = -1,
                Duration = (int)outputDurationLong,
                NoteType = NoteType.Single,
                EventIndex = groupTrack.Events.Count == 0 ? 0 : groupTrack.Events.Max(ev => ev.EventIndex) + 1,
                Kind = "Note"
            };
            groupTrack.Events.Add(groupEvent);
            _chart.Events.Add(groupEvent);
        }

        // A next generator at this endpoint owns its start tempo. Keep this
        // generator's restore BPM as a disabled backup, just like existing groups.
        if (groupStartingAtNewEnd is not null && createdTempoEvents.TryGetValue(mappedEndTick, out var endingTempo))
        {
            endingTempo.RawType = 30;
            endingTempo.Kind = "DisabledTempo";
            endingTempo.TypeIndex = -1;
        }

        var groupTrackForMetadata = _chart.FindTrack(30)!;
        void AddPatternMetadata(int attr, uint storedValue)
        {
            var safeValue = unchecked((int)storedValue);
            var metadata = new ChartEvent
            {
                Tick = outputStartTick,
                Track = 30,
                Attr = attr,
                RawType = 1,
                TypeIndex = -1,
                EventIndex = groupTrackForMetadata.Events.Count == 0 ? 0 : groupTrackForMetadata.Events.Max(ev => ev.EventIndex) + 1,
                Duration = 1,
                Velocity = (safeValue >> 8) & 0xFF,
                Pan = safeValue & 0xFF,
                NoteType = NoteType.Single,
                Kind = "Note"
            };
            groupTrackForMetadata.Events.Add(metadata);
            _chart.Events.Add(metadata);
        }
        var highBpmBits = unchecked((uint)BitConverter.SingleToInt32Bits((float)_editorPatternHighBpm));
        var restoreBpmBits = unchecked((uint)BitConverter.SingleToInt32Bits((float)restoreBpm));
        AddPatternMetadata(21, (uint)gapTicks);
        AddPatternMetadata(22, highBpmBits & 0xFFFF);
        AddPatternMetadata(23, highBpmBits >> 16);
        AddPatternMetadata(24, unchecked((uint)highDurationTicks) & 0xFFFF);
        AddPatternMetadata(25, unchecked((uint)highDurationTicks) >> 16);
        AddPatternMetadata(26, _editorPatternEqualSpacing ? 1u : 0u);
        AddPatternMetadata(27, restoreBpmBits & 0xFFFF);
        AddPatternMetadata(28, restoreBpmBits >> 16);
        AddPatternMetadata(29, unchecked((uint)sourceEndTick) & 0xFFFF);
        AddPatternMetadata(30, unchecked((uint)sourceEndTick) >> 16);
        AddPatternMetadata(31, unchecked((uint)sourceOriginTick) & 0xFFFF);
        AddPatternMetadata(32, unchecked((uint)sourceOriginTick) >> 16);
        AddPatternMetadata(33, _editorPatternIncludeHoldEnds ? 1u : 0u);
        AddPatternMetadata(34, _editorPatternStartHigh ? 1u : 0u);
        AddPatternMetadata(35, restoreBpmBits & 0xFFFF);
        AddPatternMetadata(36, restoreBpmBits >> 16);
        AddPatternMetadata(37, startTempoWasExisting ? 1u : 0u);

        RebuildChartTempoEventsFromTracks();
        if (_editorAutoAdjustBpm && timelinePoints.Count > 0)
        {
            AutoAdjustEditorTimelineAfterStutterMutation(
                Math.Max(0, currentSourceRangeEnd), timelinePoints, mappedEndTick);
            // A following tempo point or generator may have moved onto our mapped
            // endpoint. In that case it owns the active BPM; preserve our restore
            // BPM as the group's disabled endpoint backup.
            if (createdTempoEvents.TryGetValue(mappedEndTick, out var adjustedEndingTempo) &&
                _chart.Tracks.SelectMany(track => track.Events).Any(ev =>
                    ev.RawType == 3 && ev.Tick == mappedEndTick && !ReferenceEquals(ev, adjustedEndingTempo)))
            {
                adjustedEndingTempo.RawType = 30;
                adjustedEndingTempo.Kind = "DisabledTempo";
                adjustedEndingTempo.TypeIndex = -1;
            }
        }
        CommitEditorUndoSnapshot(undoSnapshot);
        _editorStutterEditingGroup = groupEvent;
        _editorStutterStartTick = outputStartTick;
        _editorStutterEndTick = mappedEndTick;
        _editorStutterStartPlacementPending = false;
        _editorStutterEndPlacementPending = false;
        _editorSelectedTempoEvent = _chart.Tracks.SelectMany(track => track.Events)
            .Where(ev => ev.RawType == 3 && ev.Tick == outputStartTick)
            .OrderBy(ev => ev.EventIndex)
            .FirstOrDefault();
        _editorStutterInputField = EditorStutterInputField.None;
        _editorStutterInputReplaceOnNextKey = false;
        _editorStutterInputText = string.Empty;
        _selectedEventKey = null;
        _selectedBeatTick = outputStartTick;
        _selectedBeatTrack = null;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = false;
        ClearEditorMultiSelection();
        RefreshAfterEditorMutation();
        _editorHoverCacheValid = false;

        var spacingLabel = _editorPatternEqualSpacing ? "Equal" : "Adaptive";
        var overflowLabel = uncappedIntervals > 0
            ? $"; dense-section speed raised to {highestGeneratedBpm:0.##} BPM ({uncappedIntervals} interval(s))"
            : string.Empty;
        var autoLabel = _editorAutoAdjustBpm
            ? "later event times auto-adjusted"
            : "later event ticks unchanged";
        var cleanupLabel = staleGroups.Count > 0 || orphanedMetadata.Count > 0
            ? $" Recovered {staleGroups.Count} stale generator marker(s) and {orphanedMetadata.Count} orphaned metadata record(s)."
            : string.Empty;
        _statusMessage = $"Note-Driven { (editingGroup is null ? "generated" : "updated") }: {spacingLabel} spacing, {FormatEditorBeatFraction(_editorPatternGapBeats)} gap, {_editorPatternHighBpm:0.##} BPM for {_editorPatternHighTimeBeats:0.####} beats{overflowLabel}; ticks {outputStartTick}–{mappedEndTick}; hit times preserved inside the selected range; {autoLabel}.{cleanupLabel}";
    }

    private void GenerateEditorStutter()
    {
        if (_editorStutterPattern)
        {
            GenerateEditorPatternStutter();
            return;
        }
        if (!_chartEditorMode || _chart is null || _tempo is null)
        {
            _statusMessage = "Tempo generation is available only while editing a chart.";
            return;
        }
        if (_editorStutterInputField != EditorStutterInputField.None)
        {
            _statusMessage = "Press Enter or Escape to finish the current generator value edit first.";
            return;
        }
        if (_editorStutterStartPlacementPending || _editorStutterEndPlacementPending)
        {
            _statusMessage = "Finish or cancel the pending stutter boundary placement first.";
            return;
        }

        var allExistingGroups = GetEditorStutterGroups();
        var staleGroups = FindEditorStaleStutterGroups(allExistingGroups);
        var staleGroupSet = staleGroups.ToHashSet();
        var retainedGroups = allExistingGroups.Where(group => !staleGroupSet.Contains(group)).ToList();
        var orphanedMetadata = FindEditorOrphanedStutterMetadataEvents(retainedGroups);
        var staleEndingBackups = GetEditorStaleGroupEndingBackups(staleGroups, retainedGroups);
        var staleCleanupEvents = staleGroups.Concat(orphanedMetadata).Concat(staleEndingBackups.Remove).ToHashSet();

        var editingGroup = _editorStutterEditingGroup;
        if (editingGroup is not null && (!allExistingGroups.Contains(editingGroup) || staleGroupSet.Contains(editingGroup)))
        {
            editingGroup = null;
            _editorStutterEditingGroup = null;
            _editorSelectedTempoEvent = null;
        }
        if (editingGroup is not null && editingGroup.Attr == 20)
        {
            _statusMessage = "This is a Note-Driven group. Delete it to restore the original note grid before switching to Pulse, Alternate, or Ramp.";
            return;
        }
        if (editingGroup is not null && IsEditorStutterEndingTempoOverridden(editingGroup))
        {
            _statusMessage = "This generator has an overriding tempo at its ending tick. Delete that override before editing the generator, so its saved ending tempo stays attached to the group.";
            return;
        }
        if (_editorStutterStartTick < 0)
        {
            _statusMessage = "Click SET START TICK, then choose a tick on a visible lane.";
            return;
        }

        var ticksPerBeat = _tempo.TicksPerBeat;
        if (!double.IsFinite(ticksPerBeat) || ticksPerBeat <= 0)
        {
            _statusMessage = "Tempo generation cancelled: the chart tick grid is invalid.";
            return;
        }
        var startTick = Math.Max(0, _editorStutterStartTick);
        if (_editorStutterEndTick <= startTick)
        {
            _statusMessage = "Click SET END TICK, then choose a later tick before generating the tempo effect.";
            return;
        }
        var durationTicksDouble = _editorStutterEndTick - startTick;
        if (!double.IsFinite(durationTicksDouble) || durationTicksDouble < 1 ||
            durationTicksDouble > ushort.MaxValue || durationTicksDouble > int.MaxValue - (double)startTick)
        {
            _statusMessage = "Tempo generation cancelled: the duration must fit the chart's 16-bit event duration.";
            return;
        }
        var durationTicks = (int)durationTicksDouble;
        var endTick = startTick + durationTicks;
        var oldTempo = _tempo;
        var originalEndSeconds = oldTempo.TickToSeconds(endTick);
        var requestedEndSeconds = _editorAutoAdjustBpm ? originalEndSeconds : double.NaN;
        var oldGroupEndTick = editingGroup is null ? -1 : GetEditorStutterEndTick(editingGroup);
        var oldGroupTempoEvents = editingGroup is null
            ? new List<ChartEvent>()
            : GetEditorStutterTempoEvents(editingGroup).ToList();
        var oldGroupTempoSet = oldGroupTempoEvents.ToHashSet();
        var oldGroupRampMetadataEvents = editingGroup is null
            ? new List<ChartEvent>()
            : GetEditorStutterMetadataEvents(editingGroup).ToList();

        // When editing within the old group, use its stored restore BPM as the
        // normal speed. If the group is moved outside its old range, use the BPM
        // active at the new start in the original chart. Keep the old group base
        // separately because moving a group that began at tick 0 must restore the
        // chart's original tick-0 BPM, even when another tempo event lies before
        // the group's new start.
        var oldGroupBaseBpm = editingGroup is not null
            ? GetEditorStutterBaseBpm(editingGroup)
            : double.NaN;
        var restoreBpm = editingGroup is not null && startTick >= editingGroup.Tick && startTick <= oldGroupEndTick
            ? oldGroupBaseBpm
            : oldTempo.BpmAt(startTick);
        // Ramp start BPM is user-editable. The chart's original BPM is still kept
        // separately as restoreBpm so deleting/replacing a ramp restores the chart.
        var startingBpm = _editorStutterRamp ? _editorRampStartBpm : restoreBpm;
        if (!double.IsFinite(restoreBpm) || restoreBpm < 1.0 || restoreBpm > float.MaxValue ||
            !double.IsFinite(startingBpm) || startingBpm < 1.0 || startingBpm > float.MaxValue)
        {
            _statusMessage = "Tempo generation cancelled: the BPM active at the start is invalid.";
            return;
        }

        var fastTicks = 1;
        var slowTicks = 1;
        var intervalTicks = 1;
        if (!_editorStutterRamp)
        {
            var fastTicksDouble = Math.Round(_editorStutterFastTimeBeats * ticksPerBeat, MidpointRounding.AwayFromZero);
            var slowTicksDouble = Math.Round(_editorStutterSlowTimeBeats * ticksPerBeat, MidpointRounding.AwayFromZero);
            var intervalTicksDouble = Math.Round(_editorStutterPulseIntervalBeats * ticksPerBeat, MidpointRounding.AwayFromZero);
            if (!double.IsFinite(fastTicksDouble) || fastTicksDouble < 1 || fastTicksDouble > int.MaxValue ||
                !double.IsFinite(slowTicksDouble) || slowTicksDouble < 1 || slowTicksDouble > int.MaxValue ||
                !double.IsFinite(intervalTicksDouble) || intervalTicksDouble < 1 || intervalTicksDouble > int.MaxValue)
            {
                _statusMessage = "Stutter generation cancelled: a phase is shorter than one chart tick. Increase its beat length.";
                return;
            }
            fastTicks = (int)fastTicksDouble;
            slowTicks = (int)slowTicksDouble;
            intervalTicks = (int)intervalTicksDouble;
        }

        if (_editorStutterRamp)
        {
            if (!double.IsFinite(_editorRampTargetBpm) || _editorRampTargetBpm < 1.0 || _editorRampTargetBpm > float.MaxValue)
            {
                _statusMessage = "Ramp BPM values must be at least 1 and fit the chart's numeric format.";
                return;
            }
        }
        else
        {
            if (_editorStutterFastBpm <= _editorStutterSlowBpm)
            {
                _statusMessage = "Stutter requires Fast BPM to be greater than Slow BPM.";
                return;
            }
            if (_editorStutterAlternate)
            {
                if (fastTicks >= durationTicks)
                {
                    _statusMessage = "Alternate stutter length must be longer than Fast Time so a Slow phase can begin.";
                    return;
                }
            }
            else
            {
                if (fastTicks >= intervalTicks)
                {
                    _statusMessage = "Pulse fast time must be shorter than its interval so each pulse has a gap.";
                    return;
                }
                if (intervalTicks >= durationTicks)
                {
                    _statusMessage = "Pulse interval must be shorter than the stutter length so the pulse pattern repeats.";
                    return;
                }
            }
        }

        (double Fast, double Slow) CalculateStutterBpmPair(int spanTicks)
        {
            if (_editorStutterRamp)
                return (startingBpm, _editorRampTargetBpm);
            if (!_editorStutterBalanced)
                return (_editorStutterFastBpm, _editorStutterSlowBpm);

            var fastBeatCount = 0.0;
            var slowBeatCount = 0.0;
            if (_editorStutterAlternate)
            {
                long phaseStart = 0;
                var isFast = true;
                while (phaseStart < spanTicks)
                {
                    var phaseLength = isFast ? fastTicks : slowTicks;
                    var usedTicks = Math.Min((long)phaseLength, spanTicks - phaseStart);
                    if (isFast)
                        fastBeatCount += usedTicks / ticksPerBeat;
                    else
                        slowBeatCount += usedTicks / ticksPerBeat;
                    phaseStart += phaseLength;
                    isFast = !isFast;
                }
            }
            else
            {
                long pulseStart = 0;
                while (pulseStart < spanTicks)
                {
                    var fastUsed = Math.Min((long)fastTicks, spanTicks - pulseStart);
                    fastBeatCount += fastUsed / ticksPerBeat;
                    slowBeatCount += (Math.Min((long)intervalTicks, spanTicks - pulseStart) - fastUsed) / ticksPerBeat;
                    pulseStart += intervalTicks;
                }
            }

            var spanBeats = spanTicks / ticksPerBeat;
            var targetSeconds = spanBeats * 60.0 / startingBpm;
            var inputSeconds = fastBeatCount * 60.0 / _editorStutterFastBpm +
                               slowBeatCount * 60.0 / _editorStutterSlowBpm;
            if (!double.IsFinite(targetSeconds) || targetSeconds <= 0 ||
                !double.IsFinite(inputSeconds) || inputSeconds <= 0)
                return (double.NaN, double.NaN);

            // Restore the original Balanced behavior from before TSC-048:
            // scale Fast and Slow BPM together to match the starting BPM's
            // average duration. This can raise a very low Slow BPM substantially.
            var scale = inputSeconds / targetSeconds;
            return (_editorStutterFastBpm * scale, _editorStutterSlowBpm * scale);
        }

        var (generatedFastBpm, generatedSlowBpm) = CalculateStutterBpmPair(durationTicks);
        if (!double.IsFinite(generatedFastBpm) || !double.IsFinite(generatedSlowBpm) ||
            generatedFastBpm < 1.0 || generatedFastBpm > float.MaxValue ||
            generatedSlowBpm < 1.0 || generatedSlowBpm > float.MaxValue)
        {
            _statusMessage = _editorStutterRamp
                ? "Ramp BPM values must be at least 1 and fit the chart's numeric format."
                : _editorStutterBalanced
                    ? "Balanced timing could not produce valid BPM values. The requested values may be outside the chart format's numeric range."
                    : "Stutter BPM must be at least 1 and fit the chart's numeric format.";
            return;
        }

        var otherGroups = retainedGroups.Where(group => !ReferenceEquals(group, editingGroup)).ToList();
        // Treat group ranges as half-open for overlap checks: a group may start at
        // another group's end, or end at another group's start, without overlapping.
        var overlappingGroup = otherGroups.FirstOrDefault(group =>
            group.Tick < endTick && GetEditorStutterEndTick(group) > startTick);
        if (overlappingGroup is not null)
        {
            _statusMessage = $"Generator not applied: its range overlaps the group at tick {overlappingGroup.Tick}.";
            return;
        }

        var groupEndingAtNewStart = otherGroups.FirstOrDefault(group => GetEditorStutterEndTick(group) == startTick);
        var groupEndingAtOldStart = editingGroup is null
            ? null
            : otherGroups.FirstOrDefault(group => GetEditorStutterEndTick(group) == editingGroup.Tick);
        var oldSharedStartBackup = groupEndingAtOldStart is null
            ? null
            : FindEditorDisabledTempoEndingEvent(groupEndingAtOldStart);
        var restoreOldSharedStartBackup = editingGroup is not null &&
            startTick != editingGroup.Tick && oldSharedStartBackup is not null &&
            oldGroupTempoEvents.Any(ev => ev.Tick == editingGroup.Tick && ev.RawType == 3);
        var groupStartingAtOldEnd = editingGroup is null
            ? null
            : otherGroups.FirstOrDefault(group => group.Tick == oldGroupEndTick);
        var canStartAtExistingGroupEnd = groupEndingAtNewStart is not null &&
            FindEditorDisabledTempoEndingEvent(groupEndingAtNewStart) is null;
        var existingTempoAtStartBoundary = canStartAtExistingGroupEnd
            ? GetEditorStutterTempoEvents(groupEndingAtNewStart!).FirstOrDefault(ev => ev.Tick == startTick)
            : null;
        var groupStartingAtNewEnd = otherGroups.FirstOrDefault(group => group.Tick == endTick);
        var groupStartingTempoAtNewEnd = groupStartingAtNewEnd is null
            ? null
            : GetEditorStutterTempoEvents(groupStartingAtNewEnd).FirstOrDefault(ev => ev.Tick == endTick);

        var allTempoEvents = _chart.Tracks.SelectMany(track => track.Events)
            .Where(ev => ev.RawType == 3).Concat(staleEndingBackups.Promote)
            .Distinct().ToList();
        var oldGroupStartTempoEvent = editingGroup is null
            ? null
            : oldGroupTempoEvents.LastOrDefault(ev => ev.Tick == editingGroup.Tick && ev.RawType == 3);
        var oldGroupStartWasReused = editingGroup is not null && EditorStutterStartTempoWasReused(editingGroup);
        var reuseOldGroupStart = editingGroup is not null && startTick == editingGroup.Tick
            ? oldGroupStartTempoEvent
            : null;
        var existingIndependentStartTempo = startTick > 0 && groupEndingAtNewStart is null
            ? allTempoEvents.Where(ev => ev.Tick == startTick && !oldGroupTempoSet.Contains(ev))
                .OrderBy(ev => ev.EventIndex).LastOrDefault()
            : null;
        var reusedStartTempoEvent = reuseOldGroupStart ?? existingIndependentStartTempo;
        var startTempoWasExisting = reuseOldGroupStart is not null
            ? oldGroupStartWasReused
            : existingIndependentStartTempo is not null;

        // Moving an old group away from a manually-authored starting BPM restores
        // that marker at its old tick; it must not be deleted with the old profile.
        if (editingGroup is not null && startTick != editingGroup.Tick &&
            oldGroupStartTempoEvent is not null && oldGroupStartWasReused)
        {
            oldGroupStartTempoEvent.Value = (float)oldGroupBaseBpm;
            oldGroupTempoEvents.Remove(oldGroupStartTempoEvent);
            oldGroupTempoSet.Remove(oldGroupStartTempoEvent);
        }

        var conflictingTempo = allTempoEvents.FirstOrDefault(ev =>
            ev.Tick >= startTick && ev.Tick <= endTick &&
            !(startTick == 0 && ev.Tick == 0) && !oldGroupTempoSet.Contains(ev) &&
            !ReferenceEquals(ev, existingTempoAtStartBoundary) &&
            !ReferenceEquals(ev, groupStartingTempoAtNewEnd) &&
            !ReferenceEquals(ev, reusedStartTempoEvent));
        if (conflictingTempo is not null)
        {
            _statusMessage = $"Generator not applied: an existing tempo change is at tick {conflictingTempo.Tick} in the requested range. Move it or edit that group first.";
            return;
        }

        var undoSnapshot = CaptureEditorChartSnapshot();
        ApplyEditorStaleStutterCleanup(
            staleGroups, orphanedMetadata, staleEndingBackups.Promote, staleEndingBackups.Remove);

        // When this group starts at an existing group's end, preserve that prior
        // ending BPM in type 30 and let the new group's start tempo own the shared tick.
        if (canStartAtExistingGroupEnd && existingTempoAtStartBoundary is not null)
        {
            existingTempoAtStartBoundary.RawType = 30;
            existingTempoAtStartBoundary.Kind = "DisabledTempo";
            existingTempoAtStartBoundary.TypeIndex = -1;
        }

        // A type-30 ending may mean that the group currently meets another group's
        // start, rather than that a user override exists. Remove this old backup while
        // rebuilding the group; a new one is written if its new endpoint still meets.
        if (editingGroup is not null &&
            otherGroups.Any(group => group.Tick == oldGroupEndTick) &&
            FindEditorDisabledTempoEndingEvent(editingGroup) is not null)
            RemoveEditorDisabledTempoEndingEvent(editingGroup);

        // Moving an existing group later also removes its old tempo effect before
        // the new start, so auto-adjust must begin at the earlier of the two starts.
        var autoAdjustAnchorTick = editingGroup is null ? startTick : Math.Min(editingGroup.Tick, startTick);
        var fixedBoundaryEvents = new HashSet<ChartEvent>();
        void KeepBoundaryGroupFixed(ChartEvent? boundaryGroup)
        {
            if (boundaryGroup is null)
                return;
            fixedBoundaryEvents.Add(boundaryGroup);
            foreach (var tempoEvent in GetEditorStutterTempoEvents(boundaryGroup))
                fixedBoundaryEvents.Add(tempoEvent);
            foreach (var metadataEvent in GetEditorStutterMetadataEvents(boundaryGroup))
                fixedBoundaryEvents.Add(metadataEvent);
            var hiddenEnd = FindEditorDisabledTempoEndingEvent(boundaryGroup);
            if (hiddenEnd is not null)
                fixedBoundaryEvents.Add(hiddenEnd);
        }
        if (groupEndingAtNewStart is not null)
            KeepBoundaryGroupFixed(groupEndingAtNewStart);
        if (groupStartingAtNewEnd is not null)
            KeepBoundaryGroupFixed(groupStartingAtNewEnd);
        if (groupEndingAtOldStart is not null)
            KeepBoundaryGroupFixed(groupEndingAtOldStart);
        if (groupStartingAtOldEnd is not null)
            KeepBoundaryGroupFixed(groupStartingAtOldEnd);

        var timelinePoints = _editorAutoAdjustBpm
            ? CaptureEditorTimelinePoints(oldTempo, autoAdjustAnchorTick, editingGroup)
                .Where(point => !oldGroupTempoSet.Contains(point.Event) &&
                    !oldGroupRampMetadataEvents.Contains(point.Event) &&
                    !fixedBoundaryEvents.Contains(point.Event) &&
                    !staleCleanupEvents.Contains(point.Event) &&
                    !ReferenceEquals(point.Event, existingTempoAtStartBoundary))
                .ToList()
            : new List<EditorTimelinePoint>();

        // Remove only tempo points that belong to the old group. Track 30 stores
        // the group's type and duration; its tempo members remain ordinary tempo
        // events on the chart's normal tempo track.
        foreach (var oldRampMetadataEvent in oldGroupRampMetadataEvents)
        {
            foreach (var track in _chart.Tracks)
                track.Events.Remove(oldRampMetadataEvent);
            _chart.Events.Remove(oldRampMetadataEvent);
        }

        foreach (var oldTempoEvent in oldGroupTempoEvents)
        {
            if (oldTempoEvent.Tick == 0 || ReferenceEquals(oldTempoEvent, reusedStartTempoEvent))
                continue; // Keep tick zero or the selected start marker as the group's start point.
            foreach (var track in _chart.Tracks)
                track.Events.Remove(oldTempoEvent);
            _chart.Events.Remove(oldTempoEvent);
        }

        if (restoreOldSharedStartBackup && oldSharedStartBackup is not null)
        {
            oldSharedStartBackup.RawType = 3;
            oldSharedStartBackup.Kind = "Tempo";
            oldSharedStartBackup.TypeIndex = -1;
        }

        if (startTick > 0 && oldGroupTempoEvents.Any(ev => ev.Tick == 0))
        {
            foreach (var tickZeroTempo in _chart.Tracks.SelectMany(track => track.Events).Where(ev => ev.RawType == 3 && ev.Tick == 0))
                tickZeroTempo.Value = (float)oldGroupBaseBpm;
            _chart.InitialTempo = oldGroupBaseBpm;
        }

        var tempoTrackIndex = allTempoEvents.FirstOrDefault()?.Track ?? 0;
        var tempoTrack = _chart.FindTrack(tempoTrackIndex);
        if (tempoTrack is null)
        {
            tempoTrack = new ChartTrack { TrackIndex = tempoTrackIndex };
            _chart.Tracks.Add(tempoTrack);
        }
        _chart.AresTrackCount = Math.Max(_chart.AresTrackCount, 31);
        var createdStutterTempoEvents = new List<ChartEvent>();
        ChartEvent AddTempoEvent(int tick, double bpm)
        {
            if (tick == startTick && reusedStartTempoEvent is not null)
            {
                reusedStartTempoEvent.Value = (float)bpm;
                if (!createdStutterTempoEvents.Contains(reusedStartTempoEvent))
                    createdStutterTempoEvents.Add(reusedStartTempoEvent);
                return reusedStartTempoEvent;
            }
            var nextEventIndex = tempoTrack.Events.Count == 0 ? 0 : tempoTrack.Events.Max(ev => ev.EventIndex) + 1;
            var tempoEvent = new ChartEvent
            {
                Tick = tick,
                Track = tempoTrack.TrackIndex,
                RawType = 3,
                TypeIndex = -1,
                EventIndex = nextEventIndex,
                Kind = "Tempo",
                Value = (float)bpm
            };
            tempoTrack.Events.Add(tempoEvent);
            _chart.Events.Add(tempoEvent);
            createdStutterTempoEvents.Add(tempoEvent);
            return tempoEvent;
        }

        void RemoveCreatedStutterTempoEvents()
        {
            foreach (var tempoEvent in createdStutterTempoEvents)
            {
                if (ReferenceEquals(tempoEvent, reusedStartTempoEvent))
                    continue;
                foreach (var track in _chart.Tracks)
                    track.Events.Remove(tempoEvent);
                _chart.Events.Remove(tempoEvent);
            }
            createdStutterTempoEvents.Clear();
        }

        void DisableGeneratedEndingAtSharedStart(int endpointTick)
        {
            if (!otherGroups.Any(group => group.Tick == endpointTick))
                return;

            var generatedEnding = createdStutterTempoEvents.LastOrDefault(ev =>
                ev.Tick == endpointTick && ev.RawType == 3);
            if (generatedEnding is null)
                return;

            // The next group's start point wins at a shared tick. Keep this group's
            // generated endpoint as a type-30 backup so its BPM can be restored later.
            generatedEnding.RawType = 30;
            generatedEnding.Kind = "DisabledTempo";
            generatedEnding.TypeIndex = -1;
        }

        // Place ramp tempo points on the selected beat subdivision. For very long
        // ramps, sample every whole-number multiple of the selected grid. The ramp
        // boundary itself remains the exact tick selected by the user.
        (int Count, double StepTicks) GetRampSampling(int spanTicks)
        {
            if (spanTicks <= 0)
                return (0, 1.0);

            var sampleBeats = EditorRampResolutionBeats[Math.Clamp(_editorRampResolutionIndex, 0, EditorRampResolutionBeats.Length - 1)];
            var resolutionStepTicks = Math.Max(1.0, Math.Round(sampleBeats * ticksPerBeat, MidpointRounding.AwayFromZero));
            var requestedCount = Math.Max(1.0, Math.Round(spanTicks / resolutionStepTicks, MidpointRounding.AwayFromZero));
            var gridStride = Math.Max(1.0, Math.Ceiling(requestedCount / 4096.0));
            var stepTicks = resolutionStepTicks * gridStride;
            var count = (int)Math.Clamp(Math.Round(spanTicks / stepTicks, MidpointRounding.AwayFromZero), 1.0, 4096.0);
            return (count, stepTicks);
        }

        static int GetRampSampleTick(int spanTicks, int sample, int sampleCount, double stepTicks)
        {
            if (sample >= sampleCount)
                return spanTicks;

            var offset = (int)Math.Round(sample * stepTicks, MidpointRounding.AwayFromZero);
            // The final sample always owns the exact end tick. Keep internal samples
            // distinct from it even if rounding lands very close to the endpoint.
            return Math.Clamp(offset, 1, Math.Max(1, spanTicks - 1));
        }

        void GenerateStutterTempoEvents(int patternEndTick)
        {
            RemoveCreatedStutterTempoEvents();
            if (startTick == 0)
            {
                var tickZeroTempos = _chart.Tracks.SelectMany(track => track.Events)
                    .Where(ev => ev.RawType == 3 && ev.Tick == 0).ToList();
                if (tickZeroTempos.Count == 0)
                    EnsureEditorTickZeroTempoEvent(_chart, generatedFastBpm);
                foreach (var tickZeroTempo in _chart.Tracks.SelectMany(track => track.Events).Where(ev => ev.RawType == 3 && ev.Tick == 0))
                    tickZeroTempo.Value = (float)generatedFastBpm;
                _chart.InitialTempo = generatedFastBpm;
            }
            else
            {
                AddTempoEvent(startTick, generatedFastBpm);
            }

            if (_editorStutterRamp)
            {
                var spanTicks = patternEndTick - startTick;
                var (sampleCount, sampleStepTicks) = GetRampSampling(spanTicks);
                var previousSampleTick = startTick;
                for (var sample = 1; sample <= sampleCount; sample++)
                {
                    var sampleTick = startTick + GetRampSampleTick(spanTicks, sample, sampleCount, sampleStepTicks);
                    if (sampleTick <= previousSampleTick)
                        continue;

                    // Stock charts use a constant BPM change per equally spaced
                    // tempo sample (for example, +0.09375 BPM every 6 ticks).
                    // Interpolate by sample index so the change per line is stable.
                    var progress = sample / (double)sampleCount;
                    var bpm = generatedFastBpm + (generatedSlowBpm - generatedFastBpm) * progress;
                    if (sampleTick == patternEndTick)
                        bpm = generatedSlowBpm;
                    AddTempoEvent(sampleTick, bpm);
                    previousSampleTick = sampleTick;
                }
            }
            else if (_editorStutterAlternate)
            {
                var phaseStart = (long)startTick;
                var isFast = true;
                while (phaseStart < patternEndTick)
                {
                    if (phaseStart != startTick)
                        AddTempoEvent((int)phaseStart, isFast ? generatedFastBpm : generatedSlowBpm);
                    var phaseTicks = isFast ? fastTicks : slowTicks;
                    var nextPhase = phaseStart + phaseTicks;
                    if (nextPhase >= patternEndTick)
                        break;
                    phaseStart = nextPhase;
                    isFast = !isFast;
                }
                AddTempoEvent(patternEndTick, startingBpm);
            }
            else
            {
                var pulseStart = (long)startTick;
                while (pulseStart < patternEndTick)
                {
                    if (pulseStart != startTick)
                        AddTempoEvent((int)pulseStart, generatedFastBpm);
                    var fastEnd = pulseStart + fastTicks;
                    if (fastEnd < patternEndTick)
                        AddTempoEvent((int)fastEnd, generatedSlowBpm);
                    pulseStart += intervalTicks;
                }
                AddTempoEvent(patternEndTick, startingBpm);
            }

            DisableGeneratedEndingAtSharedStart(patternEndTick);
        }

        // The clicked end tick represents the original playback time of the ramp
        // boundary. With Auto Adjust enabled, a gradual BPM change alters how many
        // chart ticks fit before that time. The ramp must therefore grow or shrink
        // in tick space until its endpoint lands at the original time. Its endpoint
        // stays aligned to the selected ramp subdivision, like stock chart ramps.

        GenerateStutterTempoEvents(endTick);

        ChartEvent groupEvent;
        if (editingGroup is not null)
        {
            groupEvent = editingGroup;
            groupEvent.Tick = startTick;
            groupEvent.Track = 30;
            groupEvent.Attr = _editorStutterRamp ? 3 : _editorStutterAlternate ? 2 : 1;
            groupEvent.Duration = durationTicks;
            groupEvent.NoteType = NoteType.Single;
        }
        else
        {
            var newGroupTrack = _chart.FindTrack(30);
            if (newGroupTrack is null)
            {
                newGroupTrack = new ChartTrack { TrackIndex = 30 };
                _chart.Tracks.Add(newGroupTrack);
            }
            groupEvent = new ChartEvent
            {
                Tick = startTick,
                Track = 30,
                Attr = _editorStutterRamp ? 3 : _editorStutterAlternate ? 2 : 1,
                RawType = 1,
                TypeIndex = -1,
                Duration = durationTicks,
                NoteType = NoteType.Single,
                EventIndex = newGroupTrack.Events.Count == 0 ? 0 : newGroupTrack.Events.Max(ev => ev.EventIndex) + 1,
                Kind = "Note"
            };
            newGroupTrack.Events.Add(groupEvent);
            _chart.Events.Add(groupEvent);
        }

        RebuildChartTempoEventsFromTracks();
        if (_editorAutoAdjustBpm)
        {
            if (groupStartingAtNewEnd is not null)
            {
                // The neighbouring group's start is a fixed boundary. Keep it and its
                // generated BPM points at the shared tick, while adjusting the remaining chart.
                var minimumFutureTempoTick = _editorStutterRamp
                    ? (int)Math.Min(int.MaxValue, (long)endTick + 1L)
                    : 0;
                AutoAdjustEditorTimelineAfterStutterMutation(
                    autoAdjustAnchorTick,
                    timelinePoints,
                    minimumFutureTempoTick);
            }
            else
            {
                // Re-map the original later events on every pass. For ramps, later tempo
                // points are kept after the current ramp end so they cannot cut the ramp
                // short. The end point is then solved again from the original playback time.
                // A ramp endpoint must use the same beat subdivision as its samples; otherwise
                // the final interval would be an unsnapped exception to the regular ramp grid.
                var rampGridTicks = _editorStutterRamp
                    ? Math.Max(1, (int)Math.Round(
                        EditorRampResolutionBeats[Math.Clamp(_editorRampResolutionIndex, 0, EditorRampResolutionBeats.Length - 1)] * ticksPerBeat,
                        MidpointRounding.AwayFromZero))
                    : 1;
                var maxTickSpan = Math.Max(1L, Math.Min((long)ushort.MaxValue, (long)int.MaxValue - startTick));
                var maxRampGridSteps = _editorStutterRamp
                    ? Math.Max(1, (int)(maxTickSpan / rampGridTicks))
                    : 1;
                var maxRampDuration = _editorStutterRamp
                    ? (int)Math.Min(maxTickSpan, (long)maxRampGridSteps * rampGridTicks)
                    : ushort.MaxValue;
                var maxPasses = _editorStutterRamp ? 24 : 8;
                var rampNeedsFinalTimelinePass = false;

                for (var pass = 0; pass < maxPasses; pass++)
                {
                    var minimumFutureTempoTick = _editorStutterRamp
                        ? (int)Math.Min(int.MaxValue, (long)endTick + 1L)
                        : 0;
                    AutoAdjustEditorTimelineAfterStutterMutation(
                        autoAdjustAnchorTick,
                        timelinePoints,
                        minimumFutureTempoTick);

                    var adjustedTempo = new TempoMap(_chart);
                    var projectedEndTick = adjustedTempo.SecondsToTick(requestedEndSeconds);
                    if (!double.IsFinite(projectedEndTick))
                        break;

                    int mappedEnd;
                    if (_editorStutterRamp)
                    {
                        // Snap the adjusted endpoint to the selected ramp grid. This keeps
                        // both the visual endpoint and each generated tempo sample aligned.
                        var gridSteps = (int)Math.Clamp(
                            Math.Round((projectedEndTick - startTick) / rampGridTicks, MidpointRounding.AwayFromZero),
                            1.0,
                            maxRampGridSteps);
                        mappedEnd = startTick + gridSteps * rampGridTicks;
                    }
                    else
                    {
                        mappedEnd = (int)Math.Clamp(
                            Math.Round(projectedEndTick, MidpointRounding.AwayFromZero),
                            (double)startTick + 1.0,
                            Math.Min((double)int.MaxValue, (double)startTick + ushort.MaxValue));
                    }

                    if (mappedEnd == endTick)
                    {
                        rampNeedsFinalTimelinePass = false;
                        break;
                    }

                    var mappedDuration = mappedEnd - startTick;
                    if (mappedDuration < 1 || mappedDuration > ushort.MaxValue ||
                        (_editorStutterRamp && mappedDuration > maxRampDuration))
                        break;
                    var (mappedFastBpm, mappedSlowBpm) = CalculateStutterBpmPair(mappedDuration);
                    if (!double.IsFinite(mappedFastBpm) || !double.IsFinite(mappedSlowBpm) ||
                        mappedFastBpm < 1.0 || mappedFastBpm > float.MaxValue ||
                        mappedSlowBpm < 1.0 || mappedSlowBpm > float.MaxValue)
                        break;

                    endTick = mappedEnd;
                    durationTicks = mappedDuration;
                    generatedFastBpm = mappedFastBpm;
                    generatedSlowBpm = mappedSlowBpm;
                    _editorStutterEndTick = endTick;
                    GenerateStutterTempoEvents(endTick);
                    groupEvent.Duration = durationTicks;
                    RebuildChartTempoEventsFromTracks();
                    rampNeedsFinalTimelinePass = true;
                }

                // If the final pass changed the ramp boundary, adjust the later chart
                // events once more against the final generated ramp rather than leaving
                // them mapped to the previous iteration's duration.
                if (rampNeedsFinalTimelinePass)
                {
                    var minimumFutureTempoTick = _editorStutterRamp
                        ? (int)Math.Min(int.MaxValue, (long)endTick + 1L)
                        : 0;
                    AutoAdjustEditorTimelineAfterStutterMutation(
                        autoAdjustAnchorTick,
                        timelinePoints,
                        minimumFutureTempoTick);
                }
            }
        }
        groupEvent.Tick = startTick;
        groupEvent.Duration = durationTicks;
        groupEvent.Attr = _editorStutterRamp ? 3 : _editorStutterAlternate ? 2 : 1;
        _editorStutterEndTick = endTick;

        var groupTrack = _chart.FindTrack(30);
        if (groupTrack is null)
        {
            groupTrack = new ChartTrack { TrackIndex = 30 };
            _chart.Tracks.Add(groupTrack);
        }
        int AddRampMetadata(int attr, uint storedValue)
        {
            var nextEventIndex = groupTrack.Events.Count == 0 ? 0 : groupTrack.Events.Max(ev => ev.EventIndex) + 1;
            var metadata = new ChartEvent
            {
                Tick = startTick,
                Track = 30,
                Attr = attr,
                RawType = 1,
                TypeIndex = -1,
                EventIndex = nextEventIndex,
                Duration = 1,
                Velocity = (int)((storedValue >> 8) & 0xFF),
                Pan = (int)(storedValue & 0xFF),
                NoteType = NoteType.Single,
                Kind = "Note"
            };
            groupTrack.Events.Add(metadata);
            _chart.Events.Add(metadata);
            return nextEventIndex;
        }

        if (_editorStutterRamp)
        {
            AddRampMetadata(6, (uint)_editorRampResolutionIndex);
            var rampRestoreBits = unchecked((uint)BitConverter.SingleToInt32Bits((float)restoreBpm));
            AddRampMetadata(7, rampRestoreBits & 0xFFFF);
            AddRampMetadata(8, rampRestoreBits >> 16);
        }
        var originalStartBpmBits = unchecked((uint)BitConverter.SingleToInt32Bits((float)restoreBpm));
        AddRampMetadata(10, originalStartBpmBits & 0xFFFF);
        AddRampMetadata(11, originalStartBpmBits >> 16);
        AddRampMetadata(12, startTempoWasExisting ? 1u : 0u);

        RebuildChartTempoEventsFromTracks();
        CommitEditorUndoSnapshot(undoSnapshot);
        _editorStutterEditingGroup = groupEvent;
        _editorStutterStartTick = groupEvent.Tick;
        _editorStutterStartPlacementPending = false;
        _editorStutterEndPlacementPending = false;
        _editorSelectedTempoEvent = _chart.Tracks.SelectMany(track => track.Events)
            .Where(ev => ev.RawType == 3 && ev.Tick == startTick)
            .OrderBy(ev => ev.EventIndex)
            .FirstOrDefault();
        _editorBpmPlacementPending = false;
        _editorBpmInputFocused = false;
        _editorBpmInputReplaceOnNextKey = false;
        _editorStutterInputField = EditorStutterInputField.None;
        _editorStutterInputReplaceOnNextKey = false;
        _editorStutterInputText = string.Empty;
        _selectedEventKey = null;
        _selectedBeatTick = startTick;
        _selectedBeatTrack = null;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = false;
        ClearEditorMultiSelection();
        RefreshAfterEditorMutation();
        _editorHoverCacheValid = false;

        var action = editingGroup is null ? "generated" : "updated";
        var autoLabel = _editorAutoAdjustBpm
            ? groupStartingAtNewEnd is not null
                ? "shared endpoint kept fixed; later event times auto-adjusted"
                : _editorStutterRamp
                    ? "ramp length and later event times auto-adjusted"
                    : "later events and end tick auto-adjusted"
            : "later event ticks unchanged";
        var cleanupLabel = staleGroups.Count > 0 || orphanedMetadata.Count > 0
            ? $" Recovered {staleGroups.Count} stale generator marker(s) and {orphanedMetadata.Count} orphaned metadata record(s)."
            : string.Empty;
        if (_editorStutterRamp)
        {
            _statusMessage = $"Ramp {action}: {generatedFastBpm:0.##}→{generatedSlowBpm:0.##} BPM, linear, ticks {startTick}–{endTick}; {autoLabel}.{cleanupLabel}";
        }
        else
        {
            var patternDescription = _editorStutterAlternate
                ? $"alternate, fast/slow {_editorStutterFastTimeBeats:0.####}/{_editorStutterSlowTimeBeats:0.####} beats"
                : $"pulse interval {_editorStutterPulseIntervalBeats:0.####} beats, fast for {_editorStutterFastTimeBeats:0.####} beats";
            var timingDescription = _editorStutterBalanced
                ? $"Balanced BPMs {generatedFastBpm:0.##}/{generatedSlowBpm:0.##}"
                : $"Free BPMs {generatedFastBpm:0.##}/{generatedSlowBpm:0.##}";
            _statusMessage = $"Stutter {action}: {patternDescription}, ticks {startTick}–{endTick}; {timingDescription}; {autoLabel}.{cleanupLabel}";
        }
    }

    private void DeleteEditorPatternStutterGroup(ChartEvent group)
    {
        if (_chart is null || _tempo is null)
        {
            _statusMessage = "No chart is open.";
            return;
        }

        var oldTempo = _tempo;
        var startTick = group.Tick;
        var endTick = GetEditorStutterEndTick(group);
        var baseBpm = GetEditorStutterBaseBpm(group);
        var ticksPerBeat = oldTempo.TicksPerBeat;
        var sourceOrigin = GetEditorPatternMetadataUInt(
            FindEditorPatternMetadata(group, 31), FindEditorPatternMetadata(group, 32));
        var sourceEnd = GetEditorPatternMetadataUInt(
            FindEditorPatternMetadata(group, 29), FindEditorPatternMetadata(group, 30));
        if (sourceOrigin > int.MaxValue || sourceEnd > int.MaxValue || sourceEnd <= sourceOrigin ||
            !double.IsFinite(baseBpm) || baseBpm < 1.0 || !double.IsFinite(ticksPerBeat) || ticksPerBeat <= 0)
        {
            _statusMessage = "Cannot delete this Note-Driven group safely: its saved source timing metadata is missing or invalid.";
            return;
        }

        var sourceOriginTick = (int)sourceOrigin;
        var sourceEndTick = (int)sourceEnd;
        var originSeconds = oldTempo.TickToSeconds(startTick);
        int RestoreSourceTick(int currentTick)
        {
            var seconds = oldTempo.TickToSeconds(currentTick);
            var sourceTick = sourceOriginTick + (seconds - originSeconds) * baseBpm * ticksPerBeat / 60.0;
            return (int)Math.Clamp(Math.Round(sourceTick, MidpointRounding.AwayFromZero), 0.0, int.MaxValue);
        }

        var allPlayableNotes = _chart.Tracks.SelectMany(track => track.Events).Distinct()
            .Where(ev => ev.RawType == 1 && ev.Kind == "Note" && ev.Track is >= 0 and <= 15 &&
                ev.NoteType != NoteType.End)
            .ToList();
        var patternNotes = allPlayableNotes
            .Where(ev => ev.Tick >= startTick && ev.Tick <= endTick)
            .ToList();
        var patternNoteSet = patternNotes.ToHashSet();
        // Hold heads outside the generated range are intentionally left at their
        // original ticks, but their endpoints may have been remapped when
        // INCLUDE HOLD-END was enabled. Remember those endpoints so deleting the
        // group restores the original hold duration as well as the in-range notes.
        var linkEvents = _chart.Links
            .SelectMany(link => new[] { link.Head, link.Tail })
            .ToHashSet();
        var crossingHoldEnds = allPlayableNotes
            .Where(ev => ev.Tick < startTick && ev.Duration > 6 && !linkEvents.Contains(ev))
            .Select(ev => (Event: ev, EndTick: GetEditorNoteHitEndTick(ev)))
            .Where(item => item.EndTick >= startTick && item.EndTick <= endTick && item.EndTick > item.Event.Tick)
            .ToList();
        var groupTempoEvents = GetEditorStutterTempoEvents(group, includeEnd: true).ToList();
        var groupTempoSet = groupTempoEvents.ToHashSet();
        var metadataEvents = GetEditorPatternMetadataEvents(group);

        var previousEndingGroup = GetEditorStutterGroups().FirstOrDefault(candidate =>
            !ReferenceEquals(candidate, group) && GetEditorStutterEndTick(candidate) == startTick);
        var previousDisabledEnding = previousEndingGroup is null
            ? null
            : FindEditorDisabledTempoEndingEvent(previousEndingGroup);
        var removesSharedBoundaryStart = groupTempoEvents.Any(ev => ev.Tick == startTick && ev.RawType == 3);

        var futureGroups = GetEditorStutterGroups()
            .Where(candidate => !ReferenceEquals(candidate, group) && candidate.Tick >= endTick)
            .Select(candidate => (
                Group: candidate,
                Metadata: GetEditorStutterMetadataEvents(candidate)))
            .ToList();

        var timelinePoints = _editorAutoAdjustBpm
            ? CaptureEditorTimelinePoints(oldTempo, Math.Max(0, endTick), group)
                .Where(point => !groupTempoSet.Contains(point.Event) && !patternNoteSet.Contains(point.Event) &&
                    !metadataEvents.Contains(point.Event))
                .ToList()
            : new List<EditorTimelinePoint>();
        var undoSnapshot = CaptureEditorChartSnapshot();

        // Reconstruct the original note grid from the exact old playback times.
        // A Note-Driven group's source region has one constant restore BPM, so the
        // inverse tick mapping is deterministic (with nearest-tick rounding).
        foreach (var ev in patternNotes)
        {
            var oldEndTick = ev.Duration > 6 ? ev.EndTick : ev.Tick;
            var restoredStart = RestoreSourceTick(ev.Tick);
            var restoredEnd = ev.Duration > 6 ? RestoreSourceTick(oldEndTick) : restoredStart;
            ev.Tick = restoredStart;
            if (ev.Duration > 6)
                ev.Duration = Math.Max(1, restoredEnd - restoredStart);
        }

        foreach (var endEvent in _chart.Tracks.SelectMany(track => track.Events).Distinct()
                     .Where(ev => ev.RawType == 1 && ev.Kind == "Note" && ev.Track is >= 0 and <= 15 &&
                         ev.NoteType == NoteType.End && ev.Tick >= startTick && ev.Tick <= endTick))
            endEvent.Tick = RestoreSourceTick(endEvent.Tick);
        foreach (var hold in crossingHoldEnds)
        {
            var restoredEndTick = RestoreSourceTick(hold.EndTick);
            if (restoredEndTick > hold.Event.Tick)
                hold.Event.Duration = Math.Max(1, restoredEndTick - hold.Event.Tick);
        }

        var presentEvents = _chart.Tracks.SelectMany(track => track.Events).ToHashSet();
        foreach (var link in _chart.Links)
        {
            if (presentEvents.Contains(link.Head) && presentEvents.Contains(link.Tail))
                link.Head.Duration = Math.Max(6, link.Tail.Tick - link.Head.Tick);
        }

        var preserveExistingStartTempo = EditorStutterStartTempoWasReused(group);
        foreach (var tempoEvent in groupTempoEvents)
        {
            if (tempoEvent.Tick == 0 || (preserveExistingStartTempo && tempoEvent.Tick == startTick))
            {
                tempoEvent.Value = (float)baseBpm;
                continue;
            }
            foreach (var track in _chart.Tracks)
                track.Events.Remove(tempoEvent);
            _chart.Events.Remove(tempoEvent);
        }
        foreach (var metadataEvent in metadataEvents)
        {
            foreach (var track in _chart.Tracks)
                track.Events.Remove(metadataEvent);
            _chart.Events.Remove(metadataEvent);
        }
        RemoveEditorDisabledTempoEndingEvent(group);
        foreach (var track in _chart.Tracks)
            track.Events.Remove(group);
        _chart.Events.Remove(group);

        if (removesSharedBoundaryStart && previousDisabledEnding is not null)
        {
            previousDisabledEnding.RawType = 3;
            previousDisabledEnding.Kind = "Tempo";
            previousDisabledEnding.TypeIndex = -1;
        }

        if (startTick == 0)
        {
            _chart.InitialTempo = baseBpm;
            foreach (var tempoEvent in _chart.Tracks.SelectMany(track => track.Events)
                         .Where(ev => ev.RawType == 3 && ev.Tick == 0))
                tempoEvent.Value = (float)baseBpm;
        }

        RebuildChartTempoEventsFromTracks();
        if (_editorAutoAdjustBpm && timelinePoints.Count > 0)
        {
            AutoAdjustEditorTimelineAfterStutterMutation(Math.Max(0, endTick), timelinePoints, sourceEndTick);
            // Track-30 generator settings are attached to their marker tick. Move
            // those metadata notes whenever a following generator marker is moved.
            foreach (var (futureGroup, futureMetadata) in futureGroups)
            {
                foreach (var metadataEvent in futureMetadata)
                    metadataEvent.Tick = futureGroup.Tick;
            }
        }

        RebuildChartTempoEventsFromTracks();
        CommitEditorUndoSnapshot(undoSnapshot);
        _editorStutterEditingGroup = null;
        _editorSelectedTempoEvent = null;
        _editorStutterStartTick = -1;
        _editorStutterEndTick = -1;
        _editorStutterStartPlacementPending = false;
        _editorStutterEndPlacementPending = false;
        _editorSelectedLinkRoot = null;
        _selectedEventKey = null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        RefreshAfterEditorMutation();
        _editorHoverCacheValid = false;
        _statusMessage = $"Deleted Note-Driven group at tick {startTick}–{endTick}; original note spacing restored and hit times preserved inside the group; {(_editorAutoAdjustBpm ? "later events auto-adjusted" : "later event ticks unchanged")}.";
    }

    private void DeleteEditorStutterGroup()
    {
        if (_chart is null || _tempo is null)
        {
            _statusMessage = "No chart is open.";
            return;
        }
        var group = _editorStutterEditingGroup;
        if (group is null || !GetEditorStutterGroups().Contains(group))
        {
            _statusMessage = "Select a tempo change inside a generator group first.";
            return;
        }
        if (group.Attr == 20)
        {
            DeleteEditorPatternStutterGroup(group);
            return;
        }

        var oldTempo = _tempo;
        var startTick = group.Tick;
        var endTick = GetEditorStutterEndTick(group);
        var baseBpm = GetEditorStutterBaseBpm(group);
        var groupTempoEvents = GetEditorStutterTempoEvents(group).ToList();
        var groupTempoSet = groupTempoEvents.ToHashSet();
        var neighboringGroups = GetEditorStutterGroups()
            .Where(candidate => !ReferenceEquals(candidate, group) &&
                (GetEditorStutterEndTick(candidate) == startTick || candidate.Tick == endTick))
            .ToList();
        var previousEndingGroup = neighboringGroups.FirstOrDefault(candidate =>
            GetEditorStutterEndTick(candidate) == startTick);
        var previousDisabledEnding = previousEndingGroup is null
            ? null
            : FindEditorDisabledTempoEndingEvent(previousEndingGroup);
        var removesSharedBoundaryStart = groupTempoEvents.Any(ev => ev.Tick == startTick && ev.RawType == 3);
        var fixedBoundaryEvents = new HashSet<ChartEvent>();
        foreach (var neighboringGroup in neighboringGroups)
        {
            fixedBoundaryEvents.Add(neighboringGroup);
            foreach (var tempoEvent in GetEditorStutterTempoEvents(neighboringGroup))
                fixedBoundaryEvents.Add(tempoEvent);
            foreach (var metadataEvent in GetEditorStutterMetadataEvents(neighboringGroup))
                fixedBoundaryEvents.Add(metadataEvent);
            var hiddenEnd = FindEditorDisabledTempoEndingEvent(neighboringGroup);
            if (hiddenEnd is not null)
                fixedBoundaryEvents.Add(hiddenEnd);
        }
        var timelinePoints = _editorAutoAdjustBpm
            ? CaptureEditorTimelinePoints(oldTempo, startTick, group)
                .Where(point => !groupTempoSet.Contains(point.Event) && !fixedBoundaryEvents.Contains(point.Event))
                .ToList()
            : new List<EditorTimelinePoint>();
        var undoSnapshot = CaptureEditorChartSnapshot();

        var preserveExistingStartTempo = EditorStutterStartTempoWasReused(group);
        foreach (var tempoEvent in groupTempoEvents)
        {
            if (tempoEvent.Tick == 0 || (preserveExistingStartTempo && tempoEvent.Tick == startTick))
            {
                tempoEvent.Value = (float)baseBpm;
                continue;
            }
            foreach (var track in _chart.Tracks)
                track.Events.Remove(tempoEvent);
            _chart.Events.Remove(tempoEvent);
        }
        foreach (var rampMetadataEvent in GetEditorRampMetadataEvents(group))
        {
            foreach (var track in _chart.Tracks)
                track.Events.Remove(rampMetadataEvent);
            _chart.Events.Remove(rampMetadataEvent);
        }
        RemoveEditorDisabledTempoEndingEvent(group);
        foreach (var track in _chart.Tracks)
            track.Events.Remove(group);
        _chart.Events.Remove(group);

        // If this group's start was taking priority over a preceding group's
        // disabled ending, deleting the group also removes its start tempo. Restore
        // the preceding endpoint so the earlier group still ends at its own BPM.
        if (removesSharedBoundaryStart && previousDisabledEnding is not null)
        {
            previousDisabledEnding.RawType = 3;
            previousDisabledEnding.Kind = "Tempo";
            previousDisabledEnding.TypeIndex = -1;
        }

        if (startTick == 0)
        {
            _chart.InitialTempo = baseBpm;
            foreach (var tempoEvent in _chart.Tracks.SelectMany(track => track.Events).Where(ev => ev.RawType == 3 && ev.Tick == 0))
                tempoEvent.Value = (float)baseBpm;
        }

        RebuildChartTempoEventsFromTracks();
        if (_editorAutoAdjustBpm)
            AutoAdjustEditorTimelineAfterStutterMutation(startTick, timelinePoints);
        CommitEditorUndoSnapshot(undoSnapshot);
        _editorStutterEditingGroup = null;
        _editorSelectedTempoEvent = null;
        _editorStutterStartTick = -1;
        _editorStutterEndTick = -1;
        _editorStutterStartPlacementPending = false;
        _editorStutterEndPlacementPending = false;
        _editorSelectedLinkRoot = null;
        _selectedEventKey = null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        RefreshAfterEditorMutation();
        _editorHoverCacheValid = false;
        _statusMessage = $"Deleted {(group.Attr == 3 ? "ramp" : "stutter")} group at tick {startTick}–{endTick}; {(_editorAutoAdjustBpm ? "later events auto-adjusted" : "later event ticks unchanged")}.";
    }

    private void UngroupEditorStutterGroup()
    {
        if (_chart is null)
        {
            _statusMessage = "No chart is open.";
            return;
        }
        var group = _editorStutterEditingGroup;
        if (group is null || !GetEditorStutterGroups().Contains(group))
        {
            _statusMessage = "Select a tempo change inside a generator group first.";
            return;
        }
        var snapshot = CaptureEditorChartSnapshot();
        var groupMetadataEvents = group.Attr == 20
            ? GetEditorPatternMetadataEvents(group)
            : GetEditorRampMetadataEvents(group);
        foreach (var metadataEvent in groupMetadataEvents)
        {
            foreach (var track in _chart.Tracks)
                track.Events.Remove(metadataEvent);
            _chart.Events.Remove(metadataEvent);
        }
        RemoveEditorDisabledTempoEndingEvent(group);
        foreach (var track in _chart.Tracks)
            track.Events.Remove(group);
        _chart.Events.Remove(group);
        var startTick = group.Tick;
        _editorStutterEditingGroup = null;
        _editorSelectedTempoEvent = null;
        _editorStutterStartTick = -1;
        _editorStutterEndTick = -1;
        _editorStutterStartPlacementPending = false;
        _editorStutterEndPlacementPending = false;
        CommitEditorUndoSnapshot(snapshot);
        RefreshAfterEditorMutation();
        _editorHoverCacheValid = false;
        _statusMessage = $"Ungrouped {(group.Attr == 20 ? "Note-Driven" : group.Attr == 3 ? "ramp" : "stutter")} changes at tick {startTick}; the BPM points are now ordinary tempo changers.";
    }

    private void FlattenEditorBpmChanges()
    {
        if (!_chartEditorMode || _chart is null || _tempo is null)
        {
            _statusMessage = "No chart is open to flatten.";
            return;
        }

        var oldTempo = _tempo;
        var tempoChanges = _chart.Tracks.SelectMany(track => track.Events)
            .Where(ev => ev.RawType == 3 && ev.Tick != 0)
            .Distinct()
            .ToList();
        var disabledTempoBackups = _chart.Tracks.SelectMany(track => track.Events)
            .Where(ev => ev.RawType == 30).Distinct().ToList();
        var stutterGroups = GetEditorStutterGroups();
        if (tempoChanges.Count == 0 && stutterGroups.Count == 0 && disabledTempoBackups.Count == 0)
        {
            _statusMessage = "No BPM changes to flatten; the tick 0 tempo is already the only tempo.";
            return;
        }

        // Freeze the current playback-time mapping before removing any tempo markers.
        // All positions are converted from old ticks -> seconds -> ticks at the
        // chart's effective tick-0 BPM. This keeps authored hit times stable.
        var baseBpm = oldTempo.BpmAt(0);
        if (!double.IsFinite(baseBpm) || baseBpm <= 0)
        {
            _statusMessage = "Flatten BPM cancelled: the tick 0 BPM is invalid.";
            return;
        }

        var ticksPerBeat = oldTempo.TicksPerBeat;
        int ToFlatTick(int oldTick)
        {
            var seconds = oldTempo.TickToSeconds(oldTick);
            var tick = seconds * baseBpm * ticksPerBeat / 60.0;
            if (!double.IsFinite(tick) || tick <= 0)
                return 0;
            return (int)Math.Clamp(Math.Round(tick, MidpointRounding.AwayFromZero), 0.0, int.MaxValue);
        }

        var undoSnapshot = CaptureEditorChartSnapshot();
        var removedSet = tempoChanges.ToHashSet();
        removedSet.UnionWith(disabledTempoBackups);
        removedSet.UnionWith(stutterGroups);
        foreach (var stutterGroup in stutterGroups.Where(group => group.Attr is 1 or 2 or 3))
            removedSet.UnionWith(GetEditorRampMetadataEvents(stutterGroup));
        foreach (var patternGroup in stutterGroups.Where(group => group.Attr == 20))
            removedSet.UnionWith(GetEditorPatternMetadataEvents(patternGroup));
        var linkEdges = _chart.Links
            .Select(link => (Head: link.Head, Tail: link.Tail))
            .ToList();
        var eventsToRemap = _chart.Tracks.SelectMany(track => track.Events)
            .Distinct()
            .Where(ev => !removedSet.Contains(ev))
            .Select(ev => new
            {
                Event = ev,
                OldTick = ev.Tick,
                OldEndTick = ev.RawType == 1 && ev.Duration > 6 ? ev.EndTick : ev.Tick,
                HasMovableEnd = ev.RawType == 1 && ev.Duration > 6
            })
            .ToList();

        foreach (var track in _chart.Tracks)
            track.Events.RemoveAll(ev => removedSet.Contains(ev));

        foreach (var item in eventsToRemap)
        {
            var newTick = ToFlatTick(item.OldTick);
            item.Event.Tick = newTick;
            if (item.HasMovableEnd)
            {
                var newEndTick = Math.Max(newTick, ToFlatTick(item.OldEndTick));
                item.Event.Duration = Math.Max(1, newEndTick - newTick);
            }
        }

        // Link bodies must end exactly at their next node after tick rounding.
        // Otherwise independent endpoint rounding can break a chain by one tick.
        var remainingEvents = _chart.Tracks.SelectMany(track => track.Events).ToHashSet();
        foreach (var (head, tail) in linkEdges)
        {
            if (!remainingEvents.Contains(head) || !remainingEvents.Contains(tail) ||
                head.NoteType is not (NoteType.LinkHead or NoteType.LinkTail) ||
                tail.NoteType != NoteType.LinkTail)
                continue;
            head.Duration = Math.Max(6, tail.Tick - head.Tick);
        }

        _chart.InitialTempo = baseBpm;
        _chart.PlayTick = ToFlatTick(_chart.PlayTick);
        _chart.AudioOriginTick = ToFlatTick(_chart.AudioOriginTick);

        var tickZeroTempos = _chart.Tracks.SelectMany(track => track.Events)
            .Where(ev => ev.RawType == 3 && ev.Tick == 0)
            .ToList();
        if (tickZeroTempos.Count > 0)
        {
            foreach (var tickZeroTempo in tickZeroTempos)
                tickZeroTempo.Value = (float)baseBpm;
        }
        else
        {
            EnsureEditorTickZeroTempoEvent(_chart, baseBpm);
        }

        CommitEditorUndoSnapshot(undoSnapshot);
        _editorSelectedTempoEvent = null;
        _editorStutterEditingGroup = null;
        _editorStutterStartTick = -1;
        _editorStutterEndTick = -1;
        _editorStutterStartPlacementPending = false;
        _editorStutterEndPlacementPending = false;
        _editorBpmPlacementPending = false;
        _editorBpmInputFocused = false;
        _editorBpmInputReplaceOnNextKey = false;
        _editorBpmInputText = baseBpm.ToString("0.##", CultureInfo.InvariantCulture);
        _selectedEventKey = null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorSelectedLinkRoot = null;
        _editorSelectedHoldEnd = false;
        ClearEditorMultiSelection();
        RefreshAfterEditorMutation();
        _editorHoverCacheValid = false;
        _statusMessage = $"Flattened BPM: removed {tempoChanges.Count} tempo change(s) and {stutterGroups.Count} generator group(s); notes and chart markers were time-adjusted to {baseBpm:0.##} BPM.";
    }

    private void EditSelectedEditorTempoChanger(double bpm)
    {
        if (_chart is null || _tempo is null || _editorSelectedTempoEvent is null ||
            !_chart.Tracks.Any(track => track.Events.Contains(_editorSelectedTempoEvent)))
        {
            _editorSelectedTempoEvent = null;
            return;
        }

        var ev = _editorSelectedTempoEvent;
        var targetTick = ev.Tick;

        // A generated group endpoint owns its authored ending BPM. Editing that
        // selected line creates an independent tempo override at the same tick;
        // the original generated endpoint is retained as the pink disabled backup.
        var endingGroup = FindEditorStutterGroupEndingAtTick(targetTick);
        if (endingGroup is not null && FindEditorDisabledTempoEndingEvent(endingGroup) is null)
        {
            PlaceEditorTempoChanger(targetTick, bpm);
            return;
        }

        var oldTempo = _tempo;
        var undoSnapshot = CaptureEditorChartSnapshot();
        var timelinePoints = _editorAutoAdjustBpm
            ? CaptureEditorTimelinePoints(oldTempo, targetTick, ev)
            : new List<EditorTimelinePoint>();
        ev.Value = (float)bpm;
        if (targetTick == 0)
        {
            // Tick 0 defines the chart's initial BPM. Keep every tick-0 tempo event
            // consistent if a chart already contains duplicate events at that tick.
            foreach (var tickZeroTempo in _chart.Tracks.SelectMany(track => track.Events)
                         .Where(tempoEvent => tempoEvent.RawType == 3 && tempoEvent.Tick == 0))
                tickZeroTempo.Value = ev.Value;
            _chart.InitialTempo = ev.Value;
        }
        RebuildChartTempoEventsFromTracks();
        if (_editorAutoAdjustBpm)
            AutoAdjustEditorTimelineAfterTempoChange(targetTick, timelinePoints);
        CommitEditorUndoSnapshot(undoSnapshot);
        RefreshAfterEditorMutation();
        _editorSelectedTempoEvent = ev;
        _editorBpmPlacementPending = false;
        _editorBpmInputText = bpm.ToString("0.##", CultureInfo.InvariantCulture);
        _editorHoverCacheValid = false;
    }

    private void PlaceEditorTempoChanger(int tick, double bpm)
    {
        if (!_chartEditorMode || _chart is null || _tempo is null)
            return;

        tick = Math.Max(0, tick);
        var groupAtTick = FindEditorStutterGroupForTempoTick(tick);
        var endingGroup = FindEditorStutterGroupEndingAtTick(tick);
        if (groupAtTick is not null && endingGroup is null)
        {
            _statusMessage = "This tick is inside a generator group. Only the exact ending tick can have an overriding tempo change.";
            return;
        }

        var existing = _chart.Tracks.SelectMany(track => track.Events)
            .FirstOrDefault(ev => ev.RawType == 3 && ev.Tick == tick);
        // At a group boundary, convert the generated ending tempo to a disabled
        // type-30 backup before placing the independent type-3 override. If a
        // type-30 backup already exists, the current type-3 event is already the
        // override, so a click should select it rather than create a duplicate.
        var shouldCreateOverride = existing is not null && endingGroup is not null &&
            FindEditorDisabledTempoEndingEvent(endingGroup) is null;
        if (existing is not null && !shouldCreateOverride)
        {
            // A click is a selection operation, never an edit. The user commits
            // a BPM change explicitly by focusing the BPM field and pressing Enter.
            _editorSelectedTempoEvent = existing;
            _selectedEventKey = null;
            _selectedBeatTick = tick;
            _selectedBeatTrack = null;
            _editorSelectedHoldEnd = false;
            _editorSelectedLinkRoot = null;
            ClearEditorMultiSelection();
            _editorBpmPlacementPending = false;
            _editorBpmInputFocused = false;
            _editorBpmInputReplaceOnNextKey = false;
            _editorBpmInputText = existing.Value.ToString("0.##", CultureInfo.InvariantCulture);
            _statusMessage = $"Selected tempo change: tick {tick}, {existing.Value:0.##} BPM. Open BPM and press Enter to apply an edit.";
            return;
        }

        var oldTempo = _tempo;
        var undoSnapshot = CaptureEditorChartSnapshot();
        var timelinePoints = _editorAutoAdjustBpm
            ? CaptureEditorTimelinePoints(oldTempo, tick)
            : new List<EditorTimelinePoint>();

        if (shouldCreateOverride && existing is not null)
        {
            existing.RawType = 30;
            existing.Kind = "DisabledTempo";
            existing.TypeIndex = -1;
        }

        var tempoTrackIndex = existing?.Track ?? _chart.Tracks.SelectMany(track => track.Events)
            .FirstOrDefault(ev => ev.RawType == 3)?.Track ?? 0;
        var track = _chart.FindTrack(tempoTrackIndex);
        if (track is null)
        {
            track = new ChartTrack { TrackIndex = tempoTrackIndex };
            _chart.Tracks.Add(track);
        }
        var eventIndex = track.Events.Count == 0 ? 0 : track.Events.Max(ev => ev.EventIndex) + 1;
        var tempoEvent = new ChartEvent
        {
            Tick = tick,
            Track = tempoTrackIndex,
            RawType = 3,
            TypeIndex = -1,
            EventIndex = eventIndex,
            Kind = "Tempo",
            Value = (float)bpm
        };
        track.Events.Add(tempoEvent);
        if (!_chart.Events.Contains(tempoEvent))
            _chart.Events.Add(tempoEvent);
        if (tick == 0)
        {
            foreach (var tickZeroTempo in _chart.Tracks.SelectMany(track => track.Events)
                         .Where(existingTempo => existingTempo.RawType == 3 && existingTempo.Tick == 0))
                tickZeroTempo.Value = tempoEvent.Value;
            _chart.InitialTempo = tempoEvent.Value;
        }
        RebuildChartTempoEventsFromTracks();
        if (_editorAutoAdjustBpm)
            AutoAdjustEditorTimelineAfterTempoChange(tick, timelinePoints);
        CommitEditorUndoSnapshot(undoSnapshot);
        RefreshAfterEditorMutation();
        _editorSelectedTempoEvent = tempoEvent;
        _editorBpmPlacementPending = false;
        _editorBpmInputText = bpm.ToString("0.##", CultureInfo.InvariantCulture);
        _selectedEventKey = null;
        _selectedBeatTick = tick;
        _selectedBeatTrack = null;
        _statusMessage = shouldCreateOverride
            ? $"Placed tempo override at tick {tick}: {bpm:0.##} BPM. The generator's ending tempo is saved as a disabled event."
            : $"Placed tempo change: tick {tick}, {bpm:0.##} BPM.";
    }

    private void DeleteSelectedEditorTempoChanger()
    {
        if (_chart is null || _editorSelectedTempoEvent is null)
        {
            _statusMessage = "Select a tempo changer before deleting it.";
            return;
        }

        var ev = _editorSelectedTempoEvent;
        var disabledTempoBackup = FindEditorDisabledTempoBackupForOverride(ev);
        var isEndingOverride = disabledTempoBackup is not null;
        if (FindEditorStutterGroupForTempoTick(ev.Tick) is not null && !isEndingOverride)
        {
            _statusMessage = "Tempo changes inside a generator group cannot be deleted one at a time. Edit/delete the group or choose UNGROUP first.";
            return;
        }
        if (ev.Tick <= 0)
        {
            _statusMessage = "The tick 0 tempo event cannot be deleted. Edit it with the BPM tool instead.";
            return;
        }
        var snapshot = CaptureEditorChartSnapshot();
        var targetTick = ev.Tick;
        var oldTempo = _tempo;
        var timelinePoints = _editorAutoAdjustBpm && oldTempo is not null
            ? CaptureEditorTimelinePoints(oldTempo, targetTick, ev)
            : new List<EditorTimelinePoint>();
        foreach (var track in _chart.Tracks)
            track.Events.Remove(ev);
        _chart.Events.Remove(ev);

        if (isEndingOverride && disabledTempoBackup is not null)
        {
            // Restore the exact saved endpoint value; no group recalculation or
            // BPM inference is needed. It becomes a normal active type-3 tempo.
            disabledTempoBackup.RawType = 3;
            disabledTempoBackup.Kind = "Tempo";
            disabledTempoBackup.TypeIndex = -1;
        }

        _editorSelectedTempoEvent = null;
        _editorBpmPlacementPending = false;
        RebuildChartTempoEventsFromTracks();
        if (_editorAutoAdjustBpm && timelinePoints.Count > 0)
            AutoAdjustEditorTimelineAfterTempoChange(targetTick, timelinePoints);
        CommitEditorUndoSnapshot(snapshot);
        RefreshAfterEditorMutation();
        SetEditorBpmInputFromCurrentTick();
        _statusMessage = isEndingOverride
            ? $"Deleted tempo override at tick {ev.Tick}; restored the generator's ending tempo."
            : $"Deleted tempo change at tick {ev.Tick}.";
    }

    private bool HandleEditorTempoLaneClick(Vector2 point, double currentTick, GearState currentState)
    {
        if (_tempo is null)
            return false;

        var clickedTempo = FindClickedEditorTempoChanger(point, currentTick, currentState);
        if (clickedTempo is not null)
        {
            if (_editorBpmPlacementPending && TryParseEditorBpmInput(out var pendingBpm) &&
                FindEditorStutterGroupEndingAtTick(clickedTempo.Tick) is not null &&
                FindEditorDisabledTempoBackupForOverride(clickedTempo) is null)
            {
                PlaceEditorTempoChanger(clickedTempo.Tick, pendingBpm);
                _editorBpmPlacementPending = false;
                _editorBpmInputFocused = false;
                _editorBpmInputReplaceOnNextKey = false;
                return true;
            }
            // BPM mode owns tempo-marker clicks. Do not route a marker at a
            // generator boundary to the generator editor here: users must be
            // able to select/edit the current tempo or place an override on
            // the exact ending tick while the BPM tool is active. Generator
            // editing remains available through the dedicated generator mode.
            _editorSelectedTempoEvent = clickedTempo;
            _selectedEventKey = null;
            _selectedBeatTick = clickedTempo.Tick;
            _selectedBeatTrack = null;
            _editorSelectedHoldEnd = false;
            _editorSelectedLinkRoot = null;
            ClearEditorMultiSelection();
            _editorBpmPlacementPending = false;
            _editorBpmInputText = clickedTempo.Value.ToString("0.##", CultureInfo.InvariantCulture);
            _editorBpmInputFocused = false;
            _editorBpmInputReplaceOnNextKey = false;
            _statusMessage = $"Selected tempo change: tick {clickedTempo.Tick}, {clickedTempo.Value:0.##} BPM. Open the BPM field to edit it.";
            return true;
        }

        if (!TryParseEditorBpmInput(out var bpm))
        {
            _statusMessage = "Enter a BPM of at least 1 that fits the chart's numeric format before placing a tempo change.";
            return true;
        }
        var tick = FindClickedQuarterBeat(point, currentTick, currentState, out _);
        if (tick is null)
        {
            _statusMessage = "Tap inside a visible lane to place a tempo change.";
            return true;
        }
        var groupAtTick = FindEditorStutterGroupForTempoTick(tick.Value);
        if (groupAtTick is not null && FindEditorStutterGroupEndingAtTick(tick.Value) is null)
        {
            _statusMessage = "This tick belongs to a generator group. Only its exact ending tick can have an overriding tempo change.";
            return true;
        }

        PlaceEditorTempoChanger(tick.Value, bpm);
        _editorBpmPlacementPending = false;
        _editorBpmInputFocused = false;
        _editorBpmInputReplaceOnNextKey = false;
        return true;
    }

    private ChartEvent? FindClickedEditorTempoChanger(Vector2 point, double currentTick, GearState state)
    {
        if (_chart is null || _tempo is null)
            return null;

        // The rendered tempo marker is a full bank-spanning polyline. Use the
        // closest visible marker rather than returning the first one within a
        // small threshold; at high BPM, two markers can be close together.
        const float markerTolerance = 18f;
        var bestDistance = markerTolerance;
        ChartEvent? bestEvent = null;
        var edges = _projectedBankLineEdges;
        for (var segmentIndex = 1; segmentIndex < _tempo.Segments.Count; segmentIndex++)
        {
            var segment = _tempo.Segments[segmentIndex];
            var travel = (float)_projection.ScrollPixelsAtTicks(segment.Tick, currentTick);
            if (!_projection.WithinRenderDistance(travel))
                continue;

            CollectVisibleBankLineEdges(edges, travel, state);
            var lineDistance = float.MaxValue;
            for (var i = 1; i < edges.Count; i++)
                lineDistance = Math.Min(lineDistance, PointToSegmentDistance(point, edges[i - 1], edges[i]));
            if (lineDistance >= bestDistance)
                continue;

            var tempoEvent = _chart.Events
                .Where(ev => ev.RawType == 3 && ev.Tick == segment.Tick)
                .OrderByDescending(ev => ev.EventIndex)
                .FirstOrDefault();
            if (tempoEvent is null)
                continue;

            bestDistance = lineDistance;
            bestEvent = tempoEvent;
        }
        return bestEvent;
    }

    private void AddEditorNote()
    {
        if (!_chartEditorMode || _chart is null || _tempo is null)
            return;
        if (_editorPanelsViewEnabled)
        {
            _statusMessage = "Use the Panels attribute buttons to place animation events on tracks 17–20.";
            return;
        }
        if (_editorTrack is < 0 or > 15)
        {
            _statusMessage = "Gameplay notes can only be placed on tracks 0–15.";
            return;
        }
        if (!IsEditorTrackAllowedForNoteType(_editorTrack, _editorNoteType))
        {
            _statusMessage = "In 1K, L1/L3/R1/R3 are reserved for link tails. Place other notes on L2/R2.";
            return;
        }
        if (_editorAttr is >= 101 and <= 108)
        {
            _statusMessage = "Animation attributes 101–108 can only be placed on tracks 17–20 in Panels view.";
            return;
        }

        var snap = GetEditorSnapTicks();
        var currentTick = _tempo.SecondsToTick(_playSeconds);
        var selectedNoteTick = TryGetEditorEvent(_selectedEventKey)?.Tick;
        var tick = _selectedBeatTick ?? selectedNoteTick ?? (int)(Math.Round(currentTick / snap, MidpointRounding.AwayFromZero) * snap);
        tick = Math.Max(0, tick);
        if (_editorSuperFlickTool == EditorSuperFlickTool.Place)
        {
            _statusMessage = _editorSuperFlickPlacementPending
                ? "Choose a target bank to finish SuperFlick placement."
                : "Click a source tick/track first, then choose the target bank.";
            return;
        }
        var placementAttr = _editorAttr;
        var placementNoteType = _editorNoteType;
        var undoSnapshot = CaptureEditorNoteEditSnapshot(
            Array.Empty<ChartEvent>(), new[] { _editorTrack },
            rebuildTwinPairing: placementNoteType is NoteType.SingleLong or NoteType.Vibrato,
            rebuildLinkGraph: placementNoteType is NoteType.LinkHead or NoteType.LinkTail);

        var track = _chart.FindTrack(_editorTrack);
        if (track is null)
        {
            track = new ChartTrack { TrackIndex = _editorTrack };
            _chart.Tracks.Add(track);
        }
        var eventIndex = track.Events.Count == 0 ? 0 : track.Events.Max(e => e.EventIndex) + 1;
        var ev = new ChartEvent
        {
            Tick = tick,
            Track = _editorTrack,
            Attr = placementAttr,
            RawType = 1,
            TypeIndex = -1,
            Duration = _editorDuration,
            NoteType = _editorNoteType,
            EventIndex = eventIndex,
            LinePair = -1,
            Kind = "Note",
            Instrument = 0,
            Velocity = 127,
            Pan = 64
        };
        track.Events.Add(ev);
        RegisterEditorEventDeltaAdditions(undoSnapshot, ev);
        CommitEditorUndoSnapshot(undoSnapshot);
        RefreshAfterEditorNoteSnapshot(undoSnapshot,
            rebuildTwinPairing: placementNoteType is NoteType.SingleLong or NoteType.Vibrato,
            rebuildLinkGraph: placementNoteType is NoteType.LinkHead or NoteType.LinkTail);
        _selectedEventKey = KeyOf(ev);
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorSelectedLinkRoot = null;
        _statusMessage = $"Added {_editorNoteType} note: tick {tick}, track {_editorTrack}, attr {placementAttr}";
    }

    private static bool IsLinkPairOccupied(AresChart chart, string candidateFamily, int pair,
        int startTick, int targetTick, HashSet<ChartEvent>? ignoredEvents = null,
        bool hasLinkTailAtStart = false, GearTimeline? routeTimelineOverride = null,
        IReadOnlyCollection<string>? linkFamiliesOverride = null,
        IReadOnlyDictionary<(string Family, int Pair), List<ChartEvent>>? linkPairNodesOverride = null)
    {
        if (targetTick < startTick)
            return false;

        // A pair can be shared unless the candidate and existing families can
        // be active together on opposite sides. Reached cross-side route states
        // register those combinations, which remain possible for the rest of
        // the chart. Different banks on the same side are mutually exclusive.
        var families = linkFamiliesOverride ?? chart.Events
            .Where(ev => ignoredEvents is null || !ignoredEvents.Contains(ev))
            .Select(ev => LinkBuilder.Family(ev.Track))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var routeCheckEnd = targetTick > startTick
            ? targetTick
            : startTick < int.MaxValue ? startTick + 1 : startTick;
        var routeTimeline = routeTimelineOverride ?? new GearTimeline(chart);
        foreach (var existingFamily in families)
        {
            if (!EditorLinkFamiliesCanSharePair(routeTimeline, candidateFamily, existingFamily, startTick, routeCheckEnd))
                continue;

            IReadOnlyList<ChartEvent>? cachedNodes = null;
            if (linkPairNodesOverride is not null)
                cachedNodes = linkPairNodesOverride.TryGetValue((existingFamily, pair), out var indexedNodes)
                    ? indexedNodes
                    : Array.Empty<ChartEvent>();
            if (IsLinkPairOccupiedInFamily(chart, candidateFamily, existingFamily, pair, startTick, targetTick,
                    ignoredEvents, hasLinkTailAtStart, cachedNodes))
                return true;
        }
        return false;
    }

    private static bool IsLinkPairOccupiedInFamily(AresChart chart, string candidateFamily, string family, int pair,
        int startTick, int targetTick, HashSet<ChartEvent>? ignoredEvents = null,
        bool hasLinkTailAtStart = false, IReadOnlyList<ChartEvent>? preorderedNodes = null)
    {
        IReadOnlyList<ChartEvent> nodes = preorderedNodes is not null &&
            (ignoredEvents is null || ignoredEvents.Count == 0)
                ? preorderedNodes
                : chart.Events
                    .Where(ev => ev.Kind == "Note" &&
                                 (ignoredEvents is null || !ignoredEvents.Contains(ev)) &&
                                 (ev.NoteType is NoteType.LinkHead or NoteType.LinkTail) &&
                                 ev.LinePair == pair &&
                                 string.Equals(LinkBuilder.Family(ev.Track), family, StringComparison.Ordinal))
                    .OrderBy(ev => ev.Tick)
                    .ThenBy(ev => ev.Track)
                    .ThenBy(ev => ev.EventIndex)
                    .ToList();

        var active = false;
        long expiry = long.MinValue;
        // LinkBuilder supports a same-tick horizontal segment even when the
        // LinkTail sorts before its LinkHead by track number. Keep those tails
        // pending until their same-tick head is reached, so occupancy uses the
        // tail's duration no matter which direction the connector travels.
        var pendingSameTickTails = new List<ChartEvent>();
        var pendingTwinTails = new Dictionary<int, ChartEvent>();
        // Be conservative if malformed data contains overlapping chains that
        // reuse one pair: a later head must not erase the earlier chain's longer
        // occupied interval while the allocator is deciding whether to reuse it.
        // The interval is half-open, so an ID may be handed off exactly at
        // startTick. A same-bank LinkTail is still ambiguous with the previous
        // chain's end; cross-bank terminal-tail hand-offs at the exact tick are
        // handled separately below.
        long occupiedUntil = long.MinValue;
        var sameBank = string.Equals(candidateFamily, family, StringComparison.Ordinal);

        // A terminal LinkTail can be the endpoint of a horizontal link path.
        // A new LinkHead on another bank at that exact tick is a hand-off, not
        // an overlap: the LinkTail's own duration metadata must not keep the old
        // chain's pair occupied at the hand-off point. A LinkTail that continues
        // into another segment is not terminal and does not qualify.
        var linkHeads = chart.Links.Select(link => link.Head).ToHashSet();
        var incomingLinksAtStart = !sameBank
            ? chart.Links.Where(link => nodes.Contains(link.Tail) && link.Tail.Tick == startTick).ToList()
            : new List<LinkSegment>();
        var terminalTailsAtStart = incomingLinksAtStart
            .Select(link => link.Tail)
            .Where(tail => !linkHeads.Contains(tail))
            .ToHashSet();
        var sameTickHeadsForTerminalTails = terminalTailsAtStart.Count > 0
            ? incomingLinksAtStart
                .Where(link => terminalTailsAtStart.Contains(link.Tail) && link.Head.Tick == startTick)
                .Select(link => link.Head).ToHashSet()
            : new HashSet<ChartEvent>();
        var allowedHandoffEventsAtStart = terminalTailsAtStart
            .Concat(sameTickHeadsForTerminalTails)
            .ToHashSet();
        var hasUnrelatedEventAtStart = terminalTailsAtStart.Count > 0 && nodes.Any(ev =>
            ev.Tick == startTick && !allowedHandoffEventsAtStart.Contains(ev));
        var hasCrossBankTerminalTailHandoff = terminalTailsAtStart.Count > 0 && !hasUnrelatedEventAtStart;

        for (var i = 0; i < nodes.Count; i++)
        {
            var ev = nodes[i];
            if (active && ev.Tick > expiry)
                active = false;

            // Treat the requested range as start-inclusive and end-exclusive. A
            // point at targetTick is on the boundary, not inside the requested
            // span, so two chains may hand off the same ID there. Same-tick
            // connector operations still check that tick. At an exact duration
            // end, only a same-bank hand-off remains ambiguous.
            if (ev.Tick >= startTick)
            {
                if (ev.Tick == startTick && hasCrossBankTerminalTailHandoff)
                {
                    // The terminal LinkTail is the actual endpoint of this
                    // chain. Its duration metadata (and the duration inherited
                    // from the preceding horizontal segment) must not keep the
                    // ID occupied beyond the endpoint when another bank starts
                    // a new chain at this exact tick. Clear only the chain that
                    // ends here, then keep scanning for later chains that may
                    // still block the requested range.
                    active = false;
                    expiry = startTick;
                    occupiedUntil = startTick;
                    continue;
                }

                var pointIsInsideRange = targetTick > startTick
                    ? ev.Tick < targetTick
                    : ev.Tick == startTick;
                var anExistingChainExtendsIntoRange = targetTick > startTick
                    ? occupiedUntil > startTick
                    : occupiedUntil > startTick || (sameBank && occupiedUntil >= startTick);
                var sameTickTailConflictsWithBoundary = sameBank && hasLinkTailAtStart && occupiedUntil == startTick;
                return pointIsInsideRange || anExistingChainExtendsIntoRange ||
                       sameTickTailConflictsWithBoundary;
            }

            if (ev.NoteType == NoteType.LinkHead)
            {
                ChartEvent? sameTickTail = null;
                if (ev.TwinPairId.HasValue && pendingTwinTails.Remove(ev.TwinPairId.Value, out var twinTail))
                    sameTickTail = twinTail;
                else
                {
                    var pendingIndex = pendingSameTickTails.FindIndex(tail => tail.Tick == ev.Tick);
                    if (pendingIndex >= 0)
                    {
                        sameTickTail = pendingSameTickTails[pendingIndex];
                        pendingSameTickTails.RemoveAt(pendingIndex);
                    }
                }

                // If a same-tick tail appeared earlier in sort order, it is
                // still the end of this horizontal segment. Using only the head's
                // EndTick was the direction-dependent bug: R2 -> R1 then looked
                // free as soon as the head duration expired, even when the R1
                // tail's duration endpoint was much later.
                active = true;
                expiry = sameTickTail?.EndTick ?? ev.EndTick;
                occupiedUntil = Math.Max(occupiedUntil, expiry);
                continue;
            }

            if (active)
            {
                if (ev.NoteType == NoteType.LinkTail)
                {
                    expiry = ev.EndTick;
                    occupiedUntil = Math.Max(occupiedUntil, expiry);
                }
                continue;
            }

            if (ev.NoteType != NoteType.LinkTail)
                continue;

            // Mirror LinkBuilder's pending-tail behavior for a tail with no
            // active predecessor. Twin-paired tails are queued by pair ID;
            // otherwise only queue one when a same-tick LinkHead follows.
            if (ev.TwinPairId.HasValue)
            {
                pendingTwinTails[ev.TwinPairId.Value] = ev;
            }
            else
            {
                for (var j = i + 1; j < nodes.Count && nodes[j].Tick == ev.Tick; j++)
                {
                    if (nodes[j].NoteType != NoteType.LinkHead)
                        continue;
                    pendingSameTickTails.Add(ev);
                    break;
                }
            }
        }

        var requestedRangeOccupied = targetTick > startTick
            ? occupiedUntil > startTick
            : occupiedUntil > startTick || (sameBank && occupiedUntil >= startTick);
        return requestedRangeOccupied || (sameBank && hasLinkTailAtStart && occupiedUntil == startTick);
    }

    private bool TryCreateEditorConnectorSplitPath(
        ChartEvent root,
        int targetTick,
        int targetTrack,
        out List<ChartEvent> selectedNotes,
        out ChartEvent virtualTap,
        out HashSet<ChartEvent> durationSplitEvents,
        out string? error)
    {
        selectedNotes = new List<ChartEvent>();
        virtualTap = null!;
        durationSplitEvents = new HashSet<ChartEvent>();
        error = null;
        if (_chart is null || root.NoteType is not (NoteType.LinkHead or NoteType.SingleLong))
            return false;

        // A regular hold is a one-point path. A link starts with its complete
        // logical chain. If that path ends in a duration, materialize its end as
        // an explicit tap-like endpoint while the path is rebuilt.
        var chainNodes = root.NoteType == NoteType.LinkHead
            ? GetEditorLinkChainNodes(root)
            : new List<ChartEvent> { root };
        if (chainNodes.Count == 0 ||
            (root.NoteType == NoteType.LinkHead && chainNodes.Count < 2))
            return false;

        var terminalNode = chainNodes[^1];
        var hasDurationEndpoint = terminalNode.Duration > 6;
        var terminalEndTick = hasDurationEndpoint ? terminalNode.EndTick : terminalNode.Tick;
        if (targetTick <= chainNodes[0].Tick || targetTick >= terminalEndTick)
            return false;

        var family = LinkBuilder.Family(root.Track);
        if (family is null || !string.Equals(family, LinkBuilder.Family(targetTrack), StringComparison.Ordinal))
        {
            error = "A split point must stay within the source path's track family.";
            return true;
        }
        if (root.NoteType == NoteType.SingleLong &&
            !IsEditorTrackAllowedForNoteType(root.Track, NoteType.LinkHead))
        {
            error = "The hold's starting lane cannot become a link head under the current track rules.";
            return true;
        }
        if (!IsEditorTrackAllowedForNoteType(targetTrack, NoteType.LinkTail))
        {
            error = "That lane cannot accept a link tail under the current track rules.";
            return true;
        }
        if (FindEditorNoteAtGridCell(targetTick, targetTrack) is not null)
        {
            error = $"Cannot split the path: tick {targetTick}, track {targetTrack} is already occupied.";
            return true;
        }

        var hasGroupIdentity = chainNodes.Any(node => node.NoteGroupId.HasValue ||
            node.NoteGroupInstanceId.HasValue || node.NoteGroupMemberId.HasValue);
        int? activeGroupId = null;
        int? activeInstanceId = null;
        if (hasGroupIdentity)
        {
            if (!_editorNoteGroupEditMode || _editorEditingNoteGroupId is not int editingGroupId ||
                _editorEditingNoteGroupInstanceId is not int editingInstanceId ||
                root.NoteGroupId != editingGroupId || root.NoteGroupInstanceId != editingInstanceId)
            {
                error = "Enter EDIT GROUP for this instance before splitting a grouped link.";
                return true;
            }

            foreach (var candidate in chainNodes)
            {
                var isUngrouped = candidate.NoteGroupId is null && candidate.NoteGroupInstanceId is null &&
                                  candidate.NoteGroupMemberId is null;
                var isSameInstance = candidate.NoteGroupId == editingGroupId &&
                                     candidate.NoteGroupInstanceId == editingInstanceId;
                if (!isUngrouped && !isSameInstance)
                {
                    error = "Cannot split a link that crosses another group or group instance while EDIT GROUP is active.";
                    return true;
                }
            }
            activeGroupId = editingGroupId;
            activeInstanceId = editingInstanceId;
        }

        var nextEventIndex = _chart.Events.Select(ev => ev.EventIndex).DefaultIfEmpty(-1).Max() + 1;
        virtualTap = new ChartEvent
        {
            Tick = targetTick,
            Track = targetTrack,
            Attr = 0,
            RawType = 1,
            TypeIndex = -1,
            Duration = 6,
            NoteType = NoteType.Single,
            EventIndex = nextEventIndex,
            LinePair = -1,
            TwinPairId = null,
            NoteGroupId = activeGroupId,
            NoteGroupInstanceId = activeInstanceId,
            NoteGroupMemberId = null,
            Kind = "Note",
            Instrument = 0,
            Velocity = 127,
            Pan = 64
        };

        ChartEvent? terminalEndpoint = null;
        if (hasDurationEndpoint)
        {
            terminalEndpoint = _chart.Events.FirstOrDefault(ev =>
                !chainNodes.Contains(ev) && ev.Kind == "Note" && ev.RawType == 1 &&
                ev.Tick == terminalEndTick && ev.Track == terminalNode.Track);
            if (terminalEndpoint is not null)
            {
                if (terminalEndpoint.NoteType is not (NoteType.Single or NoteType.SingleLong) ||
                    terminalEndpoint.IsFlick || terminalEndpoint.IsSuperFlick)
                {
                    error = $"Cannot split the hold: its duration end at tick {terminalEndTick}, track {terminalNode.Track} is occupied by another note type.";
                    return true;
                }

                var endpointHasGroupIdentity = terminalEndpoint.NoteGroupId.HasValue ||
                    terminalEndpoint.NoteGroupInstanceId.HasValue || terminalEndpoint.NoteGroupMemberId.HasValue;
                var endpointIsUngrouped = !endpointHasGroupIdentity;
                var endpointIsSameInstance = activeGroupId.HasValue &&
                    terminalEndpoint.NoteGroupId == activeGroupId &&
                    terminalEndpoint.NoteGroupInstanceId == activeInstanceId;
                if ((endpointHasGroupIdentity && !endpointIsSameInstance) ||
                    (activeGroupId.HasValue && !endpointIsUngrouped && !endpointIsSameInstance))
                {
                    error = "Cannot split the hold at its duration end because the endpoint belongs to another group instance.";
                    return true;
                }
            }
            else
            {
                terminalEndpoint = new ChartEvent
                {
                    Tick = terminalEndTick,
                    Track = terminalNode.Track,
                    Attr = 0,
                    RawType = 1,
                    TypeIndex = -1,
                    Duration = 6,
                    NoteType = NoteType.Single,
                    EventIndex = nextEventIndex + 1,
                    LinePair = -1,
                    TwinPairId = null,
                    NoteGroupId = activeGroupId,
                    NoteGroupInstanceId = activeInstanceId,
                    NoteGroupMemberId = null,
                    LoopReconstructed = terminalNode.LoopReconstructed,
                    LoopPhase = terminalNode.LoopPhase,
                    Kind = "Note",
                    Value = terminalNode.Value,
                    Instrument = terminalNode.Instrument,
                    Velocity = terminalNode.Velocity,
                    Pan = terminalNode.Pan
                };
            }

            // Only the source hold (for a regular hold) or terminal LinkTail may
            // be cut by the synthetic split point. Its former duration end is now
            // an explicit tap-like endpoint for the LINK Y/X rebuild.
            durationSplitEvents.Add(terminalNode);
        }

        selectedNotes = terminalEndpoint is null
            ? chainNodes.Append(virtualTap).ToList()
            : chainNodes.Append(virtualTap).Append(terminalEndpoint).ToList();
        return true;
    }

    private bool TryRebuildEditorLinkWithSplitPoint(ChartEvent root, int targetTick, int targetTrack)
    {
        if (!TryCreateEditorConnectorSplitPath(root, targetTick, targetTrack,
                out var selectedNotes, out _, out var durationSplitEvents, out var error))
            return false;
        if (error is not null)
        {
            _statusMessage = error;
            return true;
        }

        // Use precisely the existing LINK Y or LINK X path builder, with the
        // inserted point and explicit hold-end tap included in the selected path.
        if (KeybindSettings.IsModifierBindingDown("editor_connector_horizontal_first"))
            LinkSelectedEditorNotesHorizontalFirst(selectedNotes, durationSplitEvents: durationSplitEvents);
        else
            LinkSelectedEditorNotes(selectedNotes, durationSplitEvents: durationSplitEvents);
        return true;
    }

    private bool TryPrepareEditorConnectorSplitPreview()
    {
        _editorConnectorSplitPreviewRoot = null;
        _editorConnectorSplitPreviewNodes = null;
        _editorConnectorSplitPreviewMarkerNode = null;
        if (!_chartEditorMode || !_editorConnectorMode || !_editorMouseHoverActive ||
            _chart is null || !_selectedEventKey.HasValue || !_hoverBeatTick.HasValue ||
            !_hoverTrack.HasValue || _editorDraggedEvent is not null || _editorRectSelecting)
            return false;

        var selected = TryGetEditorEvent(_selectedEventKey);
        if (selected is null)
            return false;
        var root = selected.NoteType switch
        {
            NoteType.LinkHead => selected,
            NoteType.LinkTail => GetEditorLinkRoot(selected),
            NoteType.SingleLong => selected,
            _ => null
        };
        if (root is null || root.NoteType is not (NoteType.LinkHead or NoteType.SingleLong))
            return false;

        var targetTick = Math.Max(0, _hoverBeatTick.Value);
        var targetTrack = Math.Clamp(_hoverTrack.Value, 0, 15);
        var horizontalFirst = KeybindSettings.IsModifierBindingDown("editor_connector_horizontal_first");
        // Link-pair availability can inspect the full chart. Cache the result for
        // this hovered cell so the preview does not rebuild the LINK Y/X plan on
        // every frame while the pointer is stationary.
        var cacheMatches = _editorConnectorSplitPreviewCacheResolved &&
            ReferenceEquals(_editorConnectorSplitPreviewCacheChart, _chart) &&
            ReferenceEquals(_editorConnectorSplitPreviewCacheRoot, root) &&
            _editorConnectorSplitPreviewCacheRootTick == root.Tick &&
            _editorConnectorSplitPreviewCacheRootTrack == root.Track &&
            _editorConnectorSplitPreviewCacheRootEventIndex == root.EventIndex &&
            _editorConnectorSplitPreviewCacheTick == targetTick &&
            _editorConnectorSplitPreviewCacheTrack == targetTrack &&
            _editorConnectorSplitPreviewCacheHorizontalFirst == horizontalFirst &&
            _editorConnectorSplitPreviewCacheGroupEditMode == _editorNoteGroupEditMode &&
            _editorConnectorSplitPreviewCacheGroupId == _editorEditingNoteGroupId &&
            _editorConnectorSplitPreviewCacheInstanceId == _editorEditingNoteGroupInstanceId;

        if (!cacheMatches)
        {
            _editorConnectorSplitPreviewCacheChart = _chart;
            _editorConnectorSplitPreviewCacheRoot = root;
            _editorConnectorSplitPreviewCacheRootTick = root.Tick;
            _editorConnectorSplitPreviewCacheRootTrack = root.Track;
            _editorConnectorSplitPreviewCacheRootEventIndex = root.EventIndex;
            _editorConnectorSplitPreviewCacheTick = targetTick;
            _editorConnectorSplitPreviewCacheTrack = targetTrack;
            _editorConnectorSplitPreviewCacheHorizontalFirst = horizontalFirst;
            _editorConnectorSplitPreviewCacheGroupEditMode = _editorNoteGroupEditMode;
            _editorConnectorSplitPreviewCacheGroupId = _editorEditingNoteGroupId;
            _editorConnectorSplitPreviewCacheInstanceId = _editorEditingNoteGroupInstanceId;
            _editorConnectorSplitPreviewCacheResolved = true;
            _editorConnectorSplitPreviewCacheValid = false;
            _editorConnectorSplitPreviewCacheInsertedEventIndex = int.MinValue;
            _editorConnectorSplitPreviewCacheNodes.Clear();

            if (TryCreateEditorConnectorSplitPath(root, targetTick, targetTrack,
                    out var selectedNotes, out var virtualTap, out var durationSplitEvents, out var error) && error is null)
            {
                _editorConnectorSplitPreviewCacheInsertedEventIndex = virtualTap.EventIndex;
                var priorStatus = _statusMessage;
                try
                {
                    if (horizontalFirst)
                        LinkSelectedEditorNotesHorizontalFirst(selectedNotes, _editorConnectorSplitPreviewCacheNodes,
                            durationSplitEvents);
                    else
                        LinkSelectedEditorNotes(selectedNotes, _editorConnectorSplitPreviewCacheNodes,
                            durationSplitEvents);
                }
                finally
                {
                    _statusMessage = priorStatus;
                }

                _editorConnectorSplitPreviewCacheValid =
                    _editorConnectorSplitPreviewCacheNodes.Count > 1 &&
                    _editorConnectorSplitPreviewCacheNodes[0].Tick == root.Tick &&
                    _editorConnectorSplitPreviewCacheNodes[0].Track == root.Track;
            }
        }

        if (!_editorConnectorSplitPreviewCacheValid)
            return false;

        _editorConnectorSplitPreviewRoot = root;
        _editorConnectorSplitPreviewNodes = _editorConnectorSplitPreviewCacheNodes;
        if (_editorConnectorSplitPreviewCacheInsertedEventIndex != int.MinValue)
        {
            _editorConnectorSplitPreviewMarkerNode = _editorConnectorSplitPreviewCacheNodes.FirstOrDefault(
                node => node.EventIndex == _editorConnectorSplitPreviewCacheInsertedEventIndex);
        }
        return true;
    }

    private void InvalidateEditorConnectorSplitPreviewCache()
    {
        _editorConnectorSplitPreviewCacheChart = null;
        _editorConnectorSplitPreviewCacheRoot = null;
        _editorConnectorSplitPreviewCacheRootTick = int.MinValue;
        _editorConnectorSplitPreviewCacheRootTrack = -1;
        _editorConnectorSplitPreviewCacheRootEventIndex = -1;
        _editorConnectorSplitPreviewCacheTick = int.MinValue;
        _editorConnectorSplitPreviewCacheTrack = -1;
        _editorConnectorSplitPreviewCacheInsertedEventIndex = int.MinValue;
        _editorConnectorSplitPreviewCacheHorizontalFirst = false;
        _editorConnectorSplitPreviewCacheGroupEditMode = false;
        _editorConnectorSplitPreviewCacheGroupId = null;
        _editorConnectorSplitPreviewCacheInstanceId = null;
        _editorConnectorSplitPreviewCacheResolved = false;
        _editorConnectorSplitPreviewCacheValid = false;
        _editorConnectorSplitPreviewCacheNodes.Clear();
    }

    private void AddEditorConnector(int targetTick, int targetTrack, ChartEvent? existingTarget = null)
    {
        if (!_chartEditorMode || _chart is null || _tempo is null || !_selectedEventKey.HasValue)
        {
            _statusMessage = "Select an editable tap, hold, or link point before placing a connector.";
            return;
        }

        var source = TryGetEditorEvent(_selectedEventKey);
        if (source is not { Kind: "Note", RawType: 1 })
            source = null;
        if (source is null)
        {
            _statusMessage = "Select an editable tap, hold, or link point first.";
            return;
        }

        // A click before the selected chain/hold's terminal end is a split:
        // feed the existing path, a virtual tap, and (for holds) its duration-end
        // tap into LINK Y/X. At or after the terminal end, use normal extension.
        var selectedRoot = GetEditorLinkRoot(source);
        var splitRoot = selectedRoot is { NoteType: NoteType.LinkHead }
            ? selectedRoot
            : source.NoteType == NoteType.SingleLong ? source : null;
        if (existingTarget is null && splitRoot is not null &&
            TryRebuildEditorLinkWithSplitPoint(splitRoot, targetTick, targetTrack))
            return;

        // A chain is one connector source. If any of its points was selected,
        // continue from its actual ending instead of forcing another click on the
        // final tail first.
        if (selectedRoot is not null && selectedRoot.NoteType == NoteType.LinkHead)
        {
            source = GetEditorLinkChainEnd(source);
            _selectedEventKey = KeyOf(source);
            _editorSelectedLinkRoot = selectedRoot;
        }

        var activeEditGroupId = _editorNoteGroupEditMode &&
            _editorEditingNoteGroupId is int editingGroupId &&
            _editorEditingNoteGroupInstanceId is int editingInstanceId &&
            source.NoteGroupId == editingGroupId && source.NoteGroupInstanceId == editingInstanceId
                ? editingGroupId : (int?)null;
        var activeEditInstanceId = activeEditGroupId.HasValue ? _editorEditingNoteGroupInstanceId : null;
        var existingTargetChainNodes = new List<ChartEvent>();
        var sourceHasGroupIdentity = source.NoteGroupId.HasValue ||
            source.NoteGroupInstanceId.HasValue || source.NoteGroupMemberId.HasValue;
        if (sourceHasGroupIdentity && !activeEditGroupId.HasValue)
        {
            _statusMessage = "Enter EDIT GROUP for this instance before editing a grouped link.";
            return;
        }

        targetTick = Math.Max(0, targetTick);
        targetTrack = Math.Clamp(targetTrack, 0, 15);
        if (existingTarget is not null)
        {
            var targetRootForValidation = GetEditorLinkRoot(existingTarget);
            if (targetRootForValidation is not null)
            {
                if (ReferenceEquals(targetRootForValidation, selectedRoot))
                {
                    _statusMessage = "That note belongs to the source link chain. Choose a note from a different chain.";
                    return;
                }

                // A link is a chain, not an arbitrary graph node. Clicking any of its
                // points targets that chain's head, allowing a tap/hold/link to join
                // an existing chain without creating a second incoming branch.
                if (!ReferenceEquals(targetRootForValidation, existingTarget))
                {
                    if (targetRootForValidation.Tick < source.Tick)
                    {
                        _statusMessage = "That link chain starts before the selected source. Choose a later link chain to join.";
                        return;
                    }
                    existingTarget = targetRootForValidation;
                    targetTick = existingTarget.Tick;
                    targetTrack = existingTarget.Track;
                }
                if (targetRootForValidation.NoteType == NoteType.LinkHead)
                    existingTargetChainNodes = GetEditorLinkChainNodes(targetRootForValidation)
                        .Where(node => !ReferenceEquals(node, source)).ToList();
            }

            var targetParticipants = existingTargetChainNodes.Append(existingTarget).Distinct().ToList();
            var hasGroupedTarget = targetParticipants.Any(candidate => candidate.NoteGroupId.HasValue ||
                candidate.NoteGroupInstanceId.HasValue || candidate.NoteGroupMemberId.HasValue);
            if (hasGroupedTarget && !activeEditGroupId.HasValue)
            {
                _statusMessage = "Enter EDIT GROUP for the target's group instance before editing a grouped link.";
                return;
            }

            if (activeEditGroupId.HasValue)
            {
                foreach (var candidate in targetParticipants)
                {
                    var isCompletelyUngrouped = candidate.NoteGroupId is null &&
                        candidate.NoteGroupInstanceId is null && candidate.NoteGroupMemberId is null;
                    var isSameInstanceMember = candidate.NoteGroupId == activeEditGroupId &&
                        candidate.NoteGroupInstanceId == activeEditInstanceId && candidate.NoteGroupMemberId.HasValue;
                    var isPendingMember = candidate.NoteGroupId == activeEditGroupId &&
                        candidate.NoteGroupInstanceId == activeEditInstanceId && candidate.NoteGroupMemberId is null;
                    if (!isCompletelyUngrouped && !isSameInstanceMember && !isPendingMember)
                    {
                        _statusMessage = "Cannot connect to a note from another group or group instance while EDIT GROUP is active. Finish that group's edit first.";
                        return;
                    }
                }
            }

            if (ReferenceEquals(existingTarget, source) || existingTarget.Tick != targetTick || existingTarget.Track != targetTrack)
            {
                _statusMessage = "Choose a different note as the connector target.";
                return;
            }
            if (targetTrack == source.Track &&
                existingTarget.NoteType is not (NoteType.Single or NoteType.SingleLong))
            {
                _statusMessage = "A same-track connector can use a tap or hold as its duration endpoint.";
                return;
            }
            if (existingTarget.NoteType is not (NoteType.Single or NoteType.SingleLong or NoteType.LinkHead or NoteType.LinkTail))
            {
                _statusMessage = "Connector targets must be taps, holds, or a point in another link chain.";
                return;
            }
        }
        if (targetTrack != source.Track)
        {
            var sourceTypeAfterConnector = source.NoteType is NoteType.Single or NoteType.SingleLong
                ? NoteType.LinkHead
                : source.NoteType;
            if (!IsEditorTrackAllowedForNoteType(source.Track, sourceTypeAfterConnector))
            {
                _statusMessage = "In 1K, a connector head must be on L2/R2; only link tails may use L1/L3/R1/R3.";
                return;
            }
            if (!IsEditorTrackAllowedForNoteType(targetTrack, NoteType.LinkTail))
            {
                _statusMessage = "That lane cannot accept a link tail under the current track rules.";
                return;
            }
        }
        if (targetTick < source.Tick || (targetTick == source.Tick && targetTrack == source.Track))
        {
            _statusMessage = "Choose a later tick, or use the same tick on a different track for a horizontal connector.";
            return;
        }

        // Holding the horizontal-first modifier creates the lane change at the
        // source point (or at the end of an existing hold), then keeps the new
        // destination-lane point alive until the clicked tick.
        var horizontalFirst = targetTrack != source.Track &&
            KeybindSettings.IsModifierBindingDown("editor_connector_horizontal_first");
        var connectionTick = horizontalFirst &&
            (source.NoteType == NoteType.SingleLong ||
             (source.NoteType == NoteType.LinkTail && source.Duration > 6))
                ? source.EndTick
                : source.Tick;
        if (horizontalFirst && targetTick < connectionTick)
        {
            _statusMessage = $"Choose a target at or after the hold end at tick {connectionTick} for a horizontal-first connector.";
            return;
        }

        if (targetTrack == source.Track)
        {
            // Shift-clicking an existing note on the same track uses that note as
            // the duration endpoint. A target hold contributes its full end tick,
            // so the resulting duration contains both notes without overlapping a
            // second head at the new endpoint.
            if (existingTarget is not null &&
                existingTarget.NoteType is not (NoteType.Single or NoteType.SingleLong))
            {
                _statusMessage = "A same-track connector can use a tap or hold as its duration endpoint.";
                return;
            }

            if ((source.NoteType is NoteType.SingleLong or NoteType.LinkTail) && targetTick < source.EndTick)
            {
                _statusMessage = $"Choose a target at or after the current hold end at tick {source.EndTick}.";
                return;
            }

            var durationEndTick = existingTarget?.NoteType == NoteType.SingleLong
                ? existingTarget.EndTick
                : targetTick;
            var duration = durationEndTick - source.Tick;
            if (duration <= 6)
            {
                _statusMessage = "Choose a hold-end at least 6 ticks after the selected point.";
                return;
            }

            if ((source.NoteType is NoteType.LinkHead or NoteType.LinkTail) &&
                GetEditorNextLinkPoint(source) is not null)
            {
                _statusMessage = "Select the last link tail to add a same-track hold end.";
                return;
            }

            var undoSnapshot = CaptureEditorNoteEditSnapshot(
                existingTarget is null ? new[] { source } : new[] { source, existingTarget },
                existingTarget is null ? new[] { source.Track } : new[] { source.Track, existingTarget.Track },
                rebuildTwinPairing: true, rebuildLinkGraph: false);
            if (source.NoteType == NoteType.Single && source.Attr == 0)
            {
                source.NoteType = NoteType.SingleLong;
                source.Attr = 0;
                source.LinePair = -1;
            }
            else if (source.NoteType is not (NoteType.SingleLong or NoteType.Vibrato or NoteType.LinkHead or NoteType.LinkTail))
            {
                _statusMessage = "A same-track connector needs a tap, hold, or link point.";
                return;
            }

            source.Duration = duration;
            if (existingTarget is not null)
                RemoveEditorEventsFromTrackLists(new[] { existingTarget });
            if (!CommitEditorUndoSnapshot(undoSnapshot))
                return;
            RefreshAfterEditorNoteSnapshot(undoSnapshot, rebuildTwinPairing: true);
            _selectedEventKey = KeyOf(source);
            _selectedBeatTick = null;
            _selectedBeatTrack = source.Track;
            _editorSelectedLinkRoot = GetEditorLinkRoot(source);
            _statusMessage = existingTarget is not null
                ? $"Connected the same-track note into a duration ending at tick {source.EndTick}, track {source.Track}."
                : $"Set hold end: tick {source.EndTick}, track {source.Track}.";
            return;
        }

        var sourceFamily = LinkBuilder.Family(source.Track);
        var targetFamily = LinkBuilder.Family(targetTrack);
        if (sourceFamily is null || !string.Equals(sourceFamily, targetFamily, StringComparison.Ordinal))
        {
            _statusMessage = "Link chains can only connect tracks in the same native track family.";
            return;
        }

        if (!horizontalFirst && existingTarget is null && source.NoteType == NoteType.LinkTail && targetTick == source.Tick)
        {
            var previousTrack = source.Track;
            var moveAffectedEvents = selectedRoot is { NoteType: NoteType.LinkHead }
                ? GetEditorLinkChainNodes(selectedRoot)
                : new List<ChartEvent> { source };
            var moveUndoSnapshot = CaptureEditorNoteEditSnapshot(moveAffectedEvents,
                new[] { source.Track, targetTrack }, rebuildTwinPairing: true, rebuildLinkGraph: true);
            RemoveEditorEventsFromTrackLists(new[] { source }, new[] { previousTrack });

            var destinationTrack = GetOrCreateEditorTrack(targetTrack);
            source.Track = targetTrack;
            source.EventIndex = destinationTrack.Events.Select(candidate => candidate.EventIndex).DefaultIfEmpty(-1).Max() + 1;
            destinationTrack.Events.Add(source);
            AresLoader.FinalizeEvents(_chart);
            if (!activeEditGroupId.HasValue)
            {
                LinkBuilder.Build(_chart);
                RebuildLinkRootMap();
            }
            var movedRoot = selectedRoot ?? GetEditorLinkRoot(source);
            if (movedRoot is not null)
                SyncEditorLinkChainDurations(movedRoot);
            if (!CommitEditorUndoSnapshot(moveUndoSnapshot))
                return;
            RefreshAfterEditorNoteSnapshot(moveUndoSnapshot, rebuildTwinPairing: true, rebuildLinkGraph: true);
            _selectedEventKey = KeyOf(source);
            _selectedBeatTick = null;
            _selectedBeatTrack = targetTrack;
            _editorTrack = targetTrack;
            _editorSelectedLinkRoot = GetEditorLinkRoot(source) ?? movedRoot;
            _statusMessage = $"Moved same-tick LinkTail from track {previousTrack} to track {targetTrack}; the previous horizontal point was replaced.";
            return;
        }

        var sourceChainNodesForPair = selectedRoot is { NoteType: NoteType.LinkHead }
            ? GetEditorLinkChainNodes(selectedRoot).ToHashSet()
            : new HashSet<ChartEvent> { source };
        var ignoredChainEventsForPair = new HashSet<ChartEvent>(sourceChainNodesForPair);
        if (activeEditGroupId is int pairAllocationGroupId)
        {
            // The final group synchronization assigns pair IDs to every logical
            // chain in every instance as one batch. Existing physical IDs on those
            // chains must not block the source edit from being created, because
            // they are all candidates for reassignment in that same transaction.
            ignoredChainEventsForPair.UnionWith(_chart.Events.Where(candidate =>
                candidate.NoteGroupId == pairAllocationGroupId &&
                candidate.NoteType is NoteType.LinkHead or NoteType.LinkTail));
        }
        var pairAllocationStartTick = sourceChainNodesForPair.Min(node => node.Tick);
        var candidateHasLinkTailAtStart = targetTick == pairAllocationStartTick ||
            sourceChainNodesForPair.Any(node => node.NoteType == NoteType.LinkTail &&
                                                node.Tick == pairAllocationStartTick);
        if (existingTarget is not null)
        {
            var targetRootForPair = GetEditorLinkRoot(existingTarget) ??
                                    (existingTarget.NoteType == NoteType.LinkHead ? existingTarget : null);
            if (targetRootForPair is { NoteType: NoteType.LinkHead })
                ignoredChainEventsForPair.UnionWith(GetEditorLinkChainNodes(targetRootForPair));
            else if (existingTarget.NoteType is NoteType.LinkHead or NoteType.LinkTail)
                ignoredChainEventsForPair.Add(existingTarget);
        }

        // LINK X also creates a real point on the destination lane at the
        // horizontal-connection tick. Do not place that point over an unrelated
        // tap or hold already occupying the lane.
        if (horizontalFirst && targetTick > connectionTick)
        {
            var occupiedAtConnection = _chart.Events.FirstOrDefault(ev =>
                ev.Kind == "Note" && ev.RawType == 1 && ev.Track == targetTrack &&
                !ignoredChainEventsForPair.Contains(ev) &&
                (ev.Tick == connectionTick ||
                 ((ev.IsHoldNote || ev.NoteType is NoteType.LinkHead or NoteType.LinkTail) &&
                  ev.Tick < connectionTick &&
                  connectionTick <= (GetEditorNextLinkPoint(ev)?.Tick ?? ev.EndTick))));
            if (occupiedAtConnection is not null)
            {
                _statusMessage = $"Cannot place horizontal-first connector: track {targetTrack} is occupied at tick {connectionTick}.";
                return;
            }
        }

        var connectorAffectedEvents = sourceChainNodesForPair
            .Concat(existingTargetChainNodes)
            .Append(source);
        if (existingTarget is not null)
            connectorAffectedEvents = connectorAffectedEvents.Append(existingTarget);
        var connectorAffectedTrackIndices = sourceChainNodesForPair.Select(node => node.Track)
            .Concat(existingTargetChainNodes.Select(node => node.Track))
            .Append(source.Track).Append(targetTrack).Distinct().ToArray();
        var connectorUndoSnapshot = CaptureEditorNoteEditSnapshot(connectorAffectedEvents,
            connectorAffectedTrackIndices, rebuildTwinPairing: true, rebuildLinkGraph: true);
        int pair;
        if (source.NoteType == NoteType.Single && source.Attr == 0)
        {
            // Pair IDs are shared across route combinations reached by the chart.
            // Alternate banks remain separate until the starting gear or a valid
            // SuperFlick transition makes their combination possible. Ignore the
            // target chain because it will be merged into this chain below.
            var usedPairs = new HashSet<int>();
            foreach (var candidatePair in new[] { 1, 3, 5, 7 })
            {
                if (IsLinkPairOccupied(_chart, sourceFamily, candidatePair, pairAllocationStartTick, targetTick,
                        ignoredChainEventsForPair, candidateHasLinkTailAtStart))
                    usedPairs.Add(candidatePair);
            }
            pair = new[] { 1, 3, 5, 7 }.FirstOrDefault(candidate => !usedPairs.Contains(candidate));
            if (pair == 0)
            {
                _statusMessage = "No safe link line pair is available across that time range. Choose another interval or remove an existing chain.";
                return;
            }

            source.NoteType = NoteType.LinkHead;
            source.Attr = pair;
            source.LinePair = pair;
            source.TwinPairId = null;
            // This segment lasts until its first LinkTail. Keep the duration in
            // sync with that endpoint even though the renderer uses the link map.
            source.Duration = Math.Max(6, (horizontalFirst ? connectionTick : targetTick) - source.Tick);
        }
        else if (source.NoteType == NoteType.SingleLong)
        {
            // A hold's vertical endpoint is represented by its duration, not by
            // inserting another LinkTail on the same track. Keep the original
            // start event and extend its body directly to the track-change tick.
            var holdEndTick = source.EndTick;
            if (targetTick < holdEndTick)
            {
                _statusMessage = $"Choose a target at or after the hold end at tick {holdEndTick}; linking cannot shorten the existing hold.";
                return;
            }

            var usedPairs = new HashSet<int>();
            foreach (var candidatePair in new[] { 1, 3, 5, 7 })
            {
                if (IsLinkPairOccupied(_chart, sourceFamily, candidatePair, pairAllocationStartTick, targetTick,
                        ignoredChainEventsForPair, candidateHasLinkTailAtStart))
                    usedPairs.Add(candidatePair);
            }
            pair = new[] { 1, 3, 5, 7 }.FirstOrDefault(candidate => !usedPairs.Contains(candidate));
            if (pair == 0)
            {
                _statusMessage = "No safe link line pair is available across that time range. Choose another interval or remove an existing chain.";
                return;
            }

            source.NoteType = NoteType.LinkHead;
            source.Attr = pair;
            source.LinePair = pair;
            source.TwinPairId = null;
            source.Duration = Math.Max(6, (horizontalFirst ? connectionTick : targetTick) - source.Tick);
        }
        else if (source.NoteType is NoteType.LinkHead or NoteType.LinkTail)
        {
            // This format stores a chain as an ordered sequence, not a branching
            // graph. Continue from the terminal point rather than branching from an
            // intermediate point.
            if (GetEditorNextLinkPoint(source) is not null)
            {
                _statusMessage = "Select the last link tail to continue the chain.";
                return;
            }

            var orphanHead = source.NoteType == NoteType.LinkHead &&
                             GetEditorNextLinkPoint(source) is null;
            if (orphanHead)
            {
                // An orphan head may retain an ID from a chain that has since
                // ended or been damaged. Give it the first genuinely free pair
                // for this interval instead of blindly reusing that stale ID.
                pair = new[] { 1, 3, 5, 7 }.FirstOrDefault(candidate =>
                    !IsLinkPairOccupied(_chart, sourceFamily, candidate, pairAllocationStartTick, targetTick,
                        ignoredChainEventsForPair, candidateHasLinkTailAtStart));
                if (pair == 0)
                {
                    _statusMessage = "No safe link line pair is available across that time range. Choose another interval or remove an existing chain.";
                    return;
                }
                source.LinePair = pair;
                source.Attr = pair;
                source.TwinPairId = null;
            }
            else
            {
                pair = source.LinePair;
                if (pair is not (1 or 3 or 5 or 7))
                {
                    var ones = source.Attr % 10;
                    pair = source.NoteType == NoteType.LinkHead ? ones : ones - 1;
                }
                if (pair is not (1 or 3 or 5 or 7))
                {
                    _statusMessage = "The selected link point has no valid line-pair ID.";
                    return;
                }

                // Pair IDs are shared across route combinations reached by the chart.
                // An existing chain may have reused its ID in a bank that is still
                // route-incompatible, so only reassign when the accumulated route
                // combinations now make the pair unsafe. Reassign the full chain.
                if (IsLinkPairOccupied(_chart, sourceFamily, pair, pairAllocationStartTick, targetTick,
                        ignoredChainEventsForPair, candidateHasLinkTailAtStart))
                {
                    var replacementPair = new[] { 1, 3, 5, 7 }.FirstOrDefault(candidate =>
                        !IsLinkPairOccupied(_chart, sourceFamily, candidate, pairAllocationStartTick, targetTick,
                            ignoredChainEventsForPair, candidateHasLinkTailAtStart));
                    if (replacementPair == 0)
                    {
                        _statusMessage = "No safe link line pair is available across that time range. Choose another interval or remove an existing chain.";
                        return;
                    }
                    pair = replacementPair;
                    foreach (var chainNode in sourceChainNodesForPair)
                    {
                        if (chainNode.NoteType is not (NoteType.LinkHead or NoteType.LinkTail))
                            continue;
                        chainNode.LinePair = pair;
                        chainNode.Attr = chainNode.NoteType == NoteType.LinkHead ? pair : pair + 1;
                        chainNode.TwinPairId = null;
                    }
                }
            }
            // LinkHead and LinkTail can both be terminal while a connector is being
            // placed. Update their segment duration before the derived link map is
            // rebuilt, including a valid same-tick horizontal connection.
            source.Duration = Math.Max(6, (horizontalFirst ? connectionTick : targetTick) - source.Tick);
        }
        else
        {
            _statusMessage = "Start a link from a regular tap/hold or continue from an existing link point.";
            return;
        }

        var destination = _chart.FindTrack(targetTrack);
        if (destination is null)
        {
            destination = new ChartTrack { TrackIndex = targetTrack };
            _chart.Tracks.Add(destination);
        }

        ChartEvent newTail;
        ChartEvent? horizontalTailForGroup = null;
        var absorbedTargetIntoHorizontalDuration = false;
        if (existingTarget is not null)
        {
            if (ReferenceEquals(existingTarget, source) || existingTarget.Tick != targetTick || existingTarget.Track != targetTrack)
            {
                _statusMessage = "Choose a different note as the connector target.";
                return;
            }

            var targetRoot = GetEditorLinkRoot(existingTarget);
            if (targetRoot is not null && targetRoot.NoteType == NoteType.LinkHead)
            {
                if (!ReferenceEquals(targetRoot, existingTarget))
                {
                    _statusMessage = "Choose the head of the other link chain as the connector target.";
                    return;
                }
                existingTargetChainNodes = GetEditorLinkChainNodes(targetRoot)
                    .Where(node => !ReferenceEquals(node, source)).ToList();
                if (existingTargetChainNodes.Any(node => node.Tick < targetTick))
                {
                    _statusMessage = "The target chain has a point before its head and cannot be joined safely.";
                    return;
                }
            }

            if (existingTarget.NoteType is not (NoteType.Single or NoteType.SingleLong or NoteType.LinkHead or NoteType.LinkTail))
            {
                _statusMessage = "Connector targets must be taps, holds, or a point in another link chain.";
                return;
            }

            // A simple note used as a horizontal-first target becomes the duration
            // endpoint of the destination-lane LinkTail. Move that existing event to
            // the connection tick instead of leaving a second LinkTail at the old
            // head position. If the target was already a hold, retain its old end
            // tick so the new duration combines the horizontal segment and that hold.
            var targetOriginalType = existingTarget.NoteType;
            var targetOriginalEndTick = targetOriginalType == NoteType.SingleLong
                ? existingTarget.EndTick
                : existingTarget.Tick;
            absorbedTargetIntoHorizontalDuration = horizontalFirst && targetTick > connectionTick &&
                (targetOriginalType is NoteType.Single or NoteType.SingleLong);

            if (absorbedTargetIntoHorizontalDuration)
            {
                existingTarget.Tick = connectionTick;
                existingTarget.Duration = Math.Max(6, targetOriginalEndTick - connectionTick);
                existingTarget.EventIndex = _chart.Events.Select(ev => ev.EventIndex).DefaultIfEmpty(-1).Max() + 1;
            }
            else if (horizontalFirst && source.NoteType == NoteType.LinkTail && targetTick == connectionTick)
            {
                // The link builder uses EventIndex to resolve same-tick tails across lanes.
                existingTarget.EventIndex = _chart.Events.Select(ev => ev.EventIndex).DefaultIfEmpty(-1).Max() + 1;
            }

            newTail = existingTarget;
            newTail.NoteType = NoteType.LinkTail;
            newTail.Attr = pair + 1;
            newTail.LinePair = pair;
            newTail.TwinPairId = null;
            // For ordinary direct connections, the target keeps its authored
            // duration. Horizontal-first simple targets were already converted to
            // one combined duration above. Internal link-point durations are
            // synchronized below after the chain is rebuilt.

            // If the target was the head of another chain, fold its remaining
            // points into this chain by assigning them the source pair and making
            // them continuation tails.
            foreach (var continuation in existingTargetChainNodes.Where(node => !ReferenceEquals(node, newTail)))
            {
                continuation.NoteType = NoteType.LinkTail;
                continuation.Attr = pair + 1;
                continuation.LinePair = pair;
                continuation.TwinPairId = null;
            }
        }
        else
        {
            var nextEventIndex = horizontalFirst
                ? _chart.Events.Select(ev => ev.EventIndex).DefaultIfEmpty(-1).Max() + 1
                : destination.Events.Select(ev => ev.EventIndex).DefaultIfEmpty(-1).Max() + 1;
            newTail = new ChartEvent
            {
                Tick = horizontalFirst ? connectionTick : targetTick,
                Track = targetTrack,
                Attr = pair + 1,
                RawType = 1,
                TypeIndex = -1,
                Duration = horizontalFirst ? Math.Max(6, targetTick - connectionTick) : _editorDuration,
                NoteType = NoteType.LinkTail,
                EventIndex = nextEventIndex,
                LinePair = pair,
                Kind = "Note",
                Instrument = source.Instrument,
                Velocity = source.Velocity,
                Pan = source.Pan
            };
            destination.Events.Add(newTail);
        }

        // When joining an existing link chain horizontally first, retain the
        // existing chain head at its tick and add a destination-lane point at the
        // source/hold-end tick. Standalone taps/holds are instead absorbed into
        // the duration of the new destination-lane point above.
        if (horizontalFirst && existingTarget is not null && targetTick > connectionTick &&
            !absorbedTargetIntoHorizontalDuration)
        {
            var horizontalTail = new ChartEvent
            {
                Tick = connectionTick,
                Track = targetTrack,
                Attr = pair + 1,
                RawType = 1,
                TypeIndex = -1,
                Duration = Math.Max(6, targetTick - connectionTick),
                NoteType = NoteType.LinkTail,
                EventIndex = _chart.Events.Select(ev => ev.EventIndex).DefaultIfEmpty(-1).Max() + 1,
                LinePair = pair,
                TwinPairId = null,
                Kind = "Note",
                Instrument = source.Instrument,
                Velocity = source.Velocity,
                Pan = source.Pan
            };
            destination.Events.Add(horizontalTail);
            horizontalTailForGroup = horizontalTail;
        }

        // An existing note is already part of the pre-edit snapshot, so the normal
        // "new event" scan cannot discover it after it becomes a LinkTail. Adopt
        // the complete absorbed chain into the active source instance; group sync
        // will assign member IDs and create its counterparts in every other copy.
        if (activeEditGroupId is int activeGroupId && activeEditInstanceId is int activeInstanceId)
        {
            if (existingTarget is not null)
            {
                foreach (var candidate in existingTargetChainNodes.Append(existingTarget).Distinct())
                {
                    if (candidate.NoteGroupId is null && candidate.NoteGroupInstanceId is null &&
                        candidate.NoteGroupMemberId is null)
                    {
                        candidate.NoteGroupId = activeGroupId;
                        candidate.NoteGroupInstanceId = activeInstanceId;
                    }
                }
            }

            var connectorPoints = new List<ChartEvent> { newTail };
            if (horizontalTailForGroup is not null)
                connectorPoints.Add(horizontalTailForGroup);
            foreach (var connectorPoint in connectorPoints)
            {
                if (connectorPoint.NoteGroupId is null && connectorPoint.NoteGroupInstanceId is null &&
                    connectorPoint.NoteGroupMemberId is null)
                {
                    connectorPoint.NoteGroupId = activeGroupId;
                    connectorPoint.NoteGroupInstanceId = activeInstanceId;
                }
            }
        }

        // Normalize immediately when a just-placed point would create a second
        // horizontal connector at the same endpoint tick. For example, extending
        // L1@10 -> L2@20 with L3@20 keeps only L3@20, while the L1 head retains
        // its duration end at tick 20. Existing malformed charts remain visible to
        // diagnostics and can be repaired with QUICK FIX.
        AresLoader.FinalizeEvents(_chart);
        if (!activeEditGroupId.HasValue)
        {
            LinkBuilder.Build(_chart);
            RebuildLinkRootMap();
        }
        var chainRootForNormalization = selectedRoot ?? GetEditorLinkRoot(newTail) ??
            (source.NoteType == NoteType.LinkHead ? source : null);
        var normalizedRepeatedPoints = 0;
        var finalSelectedLinkPoint = newTail;
        if (chainRootForNormalization is not null)
        {
            var activeChain = activeEditGroupId is int normalizeGroupId && activeEditInstanceId is int normalizeInstanceId
                ? GetEditorNoteGroupLinkChainInfos(normalizeGroupId, normalizeInstanceId)
                    .Where(chain => ReferenceEquals(chain.Root, chainRootForNormalization)).ToList()
                : GetEditorLinkChainInfos()
                    .Where(chain => ReferenceEquals(chain.Root, chainRootForNormalization)).ToList();
            normalizedRepeatedPoints = NormalizeEditorRepeatedHorizontalLinkPoints(activeChain);
            if (normalizedRepeatedPoints > 0)
            {
                AresLoader.FinalizeEvents(_chart);
                if (!activeEditGroupId.HasValue)
                {
                    LinkBuilder.Build(_chart);
                    RebuildLinkRootMap();
                }
                SyncEditorLinkChainDurations(chainRootForNormalization);
                finalSelectedLinkPoint = GetEditorLinkChainNodes(chainRootForNormalization).LastOrDefault() ?? newTail;
            }
            else
            {
                SyncEditorLinkChainDurations(chainRootForNormalization);
            }
        }
        else
        {
            SyncEditorLinkChainDurations(source.NoteType == NoteType.LinkHead ? source : GetEditorLinkRoot(source));
        }

        if (horizontalTailForGroup is null)
            RegisterEditorEventDeltaAdditions(connectorUndoSnapshot, newTail);
        else
            RegisterEditorEventDeltaAdditions(connectorUndoSnapshot, newTail, horizontalTailForGroup);
        if (!CommitEditorUndoSnapshot(connectorUndoSnapshot))
            return;
        RefreshAfterEditorNoteSnapshot(connectorUndoSnapshot, rebuildTwinPairing: true, rebuildLinkGraph: true);
        _selectedEventKey = KeyOf(finalSelectedLinkPoint);
        _selectedBeatTick = null;
        _selectedBeatTrack = finalSelectedLinkPoint.Track;
        _editorTrack = finalSelectedLinkPoint.Track;
        _editorSelectedLinkRoot = GetEditorLinkRoot(finalSelectedLinkPoint) ?? (source.NoteType == NoteType.LinkHead ? source : null);
        _statusMessage = normalizedRepeatedPoints > 0
            ? $"Added link tail at tick {finalSelectedLinkPoint.Tick}, track {finalSelectedLinkPoint.Track}; removed {normalizedRepeatedPoints} redundant same-tick link point(s)."
            : existingTarget is not null
                ? horizontalFirst
                    ? absorbedTargetIntoHorizontalDuration
                        ? $"Connected existing note with a combined duration from tick {newTail.Tick} to tick {newTail.EndTick}, track {newTail.Track}."
                        : $"Connected existing note at tick {newTail.Tick}, track {newTail.Track} with a horizontal-first route."
                    : $"Connected existing note at tick {newTail.Tick}, track {newTail.Track} into the link chain."
                : horizontalFirst
                    ? $"Added horizontal-first connector at tick {connectionTick}, track {targetTrack}; destination hold ends at tick {targetTick}."
                    : $"Added link tail: tick {newTail.Tick}, track {newTail.Track}. Select Connector and tap another tick to continue the chain.";
    }

    private void ConvertEditorLinkPointToStandaloneNote(ChartEvent ev)
    {
        // Keep an authored hold duration where one exists. Link points with no
        // meaningful duration become ordinary taps; long ones become SingleLong.
        var duration = Math.Max(1, ev.Duration);
        ev.NoteType = duration > 6 ? NoteType.SingleLong : NoteType.Single;
        ev.Attr = 0;
        ev.LinePair = -1;
        ev.Duration = duration > 6 ? duration : 1;
        MoveEditorNoteToAllowedTrack(ev);
    }

    private void MoveEditorNoteToAllowedTrack(ChartEvent ev)
    {
        if (_chart is null)
            return;
        var targetTrackIndex = GetEditorAllowedTrackForNoteType(ev.Track, ev.NoteType);
        if (targetTrackIndex == ev.Track)
            return;

        var sourceTrack = _chart.FindTrack(ev.Track);
        sourceTrack?.Events.Remove(ev);
        var targetTrack = _chart.FindTrack(targetTrackIndex);
        if (targetTrack is null)
        {
            targetTrack = new ChartTrack { TrackIndex = targetTrackIndex };
            _chart.Tracks.Add(targetTrack);
        }

        ev.Track = targetTrackIndex;
        ev.EventIndex = targetTrack.Events.Count == 0
            ? 0
            : targetTrack.Events.Max(candidate => candidate.EventIndex) + 1;
        targetTrack.Events.Add(ev);
    }

    private void DeleteSelectedEditorNoteFamily()
    {
        if (!_chartEditorMode || _chart is null || _editorSelectedTempoEvent is not null ||
            (!_selectedEventKey.HasValue && _editorMultiSelectedEvents.Count == 0))
        {
            _statusMessage = "Select a note before deleting its family.";
            return;
        }

        // Unlike normal Delete, family deletion expands every selected link point
        // to its full chain and never treats a duration-end selection as a request
        // to shorten the note. A regular long note is removed as one complete event.
        var selected = GetSelectedEditorNotes(expandLinkFamilies: true);
        if (selected.Count == 0)
        {
            _statusMessage = "The selected event is not an editable note.";
            return;
        }
        if (selected.Any(ev => ev.RawType != 1))
        {
            _statusMessage = "A selected note is reconstructed; select its original source note to delete it.";
            return;
        }

        var linkPointCount = selected.Count(ev => GetEditorLinkRoot(ev) is { NoteType: NoteType.LinkHead });
        var affectedEvents = GetEditorDeleteAffectedEvents(selected);
        var needsTwinRefresh = affectedEvents.Any(EditorEventNeedsTwinPairing);
        var needsLinkRefresh = affectedEvents.Any(EditorEventNeedsLinkGraph);
        var hasPanelEvents = affectedEvents.Any(ev => ev.Track is >= 17 and <= 20 && ev.Attr is >= 101 and <= 108);
        var snapshot = hasPanelEvents
            ? CaptureEditorChartSnapshot()
            : CaptureEditorNoteEditSnapshot(affectedEvents, affectedEvents.Select(ev => ev.Track),
                needsTwinRefresh, needsLinkRefresh);
        var replacement = DeleteEditorEvents(selected.ToHashSet());
        CommitEditorUndoSnapshot(snapshot);
        _selectedEventKey = replacement is not null ? KeyOf(replacement) : null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorSelectedHoldEnd = false;
        ClearEditorMultiSelection();
        _editorSelectedLinkRoot = replacement is not null ? GetEditorLinkRoot(replacement) : null;
        if (hasPanelEvents)
            RefreshAfterEditorMutation();
        else
            RefreshAfterEditorNoteSnapshot(snapshot, needsTwinRefresh, needsLinkRefresh);
        if (replacement is not null && _chart.Events.Any(candidate => ReferenceEquals(candidate, replacement)))
        {
            _selectedEventKey = KeyOf(replacement);
            _editorSelectedLinkRoot = GetEditorLinkRoot(replacement);
        }
        else
        {
            _selectedEventKey = null;
            _editorSelectedLinkRoot = null;
        }

        _statusMessage = linkPointCount > 0
            ? $"Deleted the full note family ({selected.Count} note point(s))."
            : $"Deleted {selected.Count} note(s), including their full durations.";
    }

    private void DeleteEditorNoteAtPointer(ChartEvent note, bool deleteFamily)
    {
        ClearEditorMultiSelection();
        _selectedEventKey = KeyOf(note);
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorSelectedTempoEvent = null;
        _editorSelectedHoldEnd = false;
        _editorSelectedLinkRoot = GetEditorLinkRoot(note);
        _editorRectSelectionArmed = false;
        _editorRectSelecting = false;
        ClearEditorPendingRectangleUndoSnapshot();
        _editorSelectedGridCells.Clear();
        _editorPanelsSelectedEmptyCell = null;
        _editorSelectReferenceLineTick = null;
        _editorSelectReferenceTickOverride = null;
        _editorTrack = note.Track;

        if (deleteFamily)
            DeleteSelectedEditorNoteFamily();
        else
            DeleteSelectedEditorNote();
    }

    private void DeleteSelectedEditorNote()
    {
        if (!_chartEditorMode || _chart is null || (!_selectedEventKey.HasValue && _editorMultiSelectedEvents.Count == 0))
        {
            _statusMessage = "Select a note before deleting it.";
            return;
        }

        var selected = GetSelectedEditorNotes(expandLinkFamilies: false);
        if (selected.Count == 0)
        {
            _statusMessage = "The selected event is not an editable note.";
            return;
        }
        if (selected.Any(ev => ev.RawType != 1))
        {
            _statusMessage = "A selected note is reconstructed; select its original source note to delete it.";
            return;
        }

        // Delete on a selected duration endpoint removes only the duration. This
        // applies to gameplay long notes/vibrato notes and the 17–20 panel cues;
        // deleting a note head or a multi-selection keeps the normal delete behavior.
        if (_editorSelectedHoldEnd && selected.Count == 1)
        {
            var endpointNote = selected[0];
            var isPanelCue = endpointNote.Track is >= 17 and <= 20 && endpointNote.Attr is >= 101 and <= 108;
            var isDurationNote = endpointNote.NoteType is NoteType.SingleLong or NoteType.Vibrato;
            if (isPanelCue || isDurationNote)
            {
                if (endpointNote.Duration > 6 || endpointNote.NoteType != NoteType.Single)
                {
                    var endpointSnapshot = isPanelCue
                        ? CaptureEditorChartSnapshot()
                        : CaptureEditorNoteEditSnapshot(new[] { endpointNote }, new[] { endpointNote.Track },
                            rebuildTwinPairing: true);
                    endpointNote.Duration = 6;
                    endpointNote.NoteType = NoteType.Single;
                    CommitEditorUndoSnapshot(endpointSnapshot);
                    _selectedEventKey = KeyOf(endpointNote);
                    _selectedBeatTick = null;
                    _selectedBeatTrack = null;
                    ClearEditorMultiSelection();
                    _editorSelectedLinkRoot = null;
                    if (isPanelCue)
                        RefreshAfterEditorMutation();
                    else
                        RefreshAfterEditorNoteSnapshot(endpointSnapshot, rebuildTwinPairing: true);
                    _selectedEventKey = KeyOf(endpointNote);
                }
                _editorSelectedHoldEnd = false;
                _statusMessage = $"Removed duration ending; the note at tick {endpointNote.Tick}, track {endpointNote.Track} remains a tap.";
                return;
            }
        }

        var affectedEventsForDelete = GetEditorDeleteAffectedEvents(selected);
        var needsTwinRefreshForDelete = affectedEventsForDelete.Any(EditorEventNeedsTwinPairing);
        var needsLinkRefreshForDelete = affectedEventsForDelete.Any(EditorEventNeedsLinkGraph);
        var containsPanelCue = affectedEventsForDelete.Any(ev => ev.Track is >= 17 and <= 20 && ev.Attr is >= 101 and <= 108);
        var snapshot = containsPanelCue
            ? CaptureEditorChartSnapshot()
            : CaptureEditorNoteEditSnapshot(affectedEventsForDelete, affectedEventsForDelete.Select(ev => ev.Track),
                needsTwinRefreshForDelete, needsLinkRefreshForDelete);
        var replacement = DeleteEditorEvents(selected.ToHashSet());
        CommitEditorUndoSnapshot(snapshot);
        _selectedEventKey = replacement is not null ? KeyOf(replacement) : null;
        _selectedBeatTick = null;
        _selectedBeatTrack = null;
        _editorSelectedHoldEnd = false;
        ClearEditorMultiSelection();
        _editorSelectedLinkRoot = replacement is not null ? GetEditorLinkRoot(replacement) : null;
        if (containsPanelCue)
            RefreshAfterEditorMutation();
        else
            RefreshAfterEditorNoteSnapshot(snapshot, needsTwinRefreshForDelete, needsLinkRefreshForDelete);
        if (replacement is not null && _chart.Events.Any(candidate => ReferenceEquals(candidate, replacement)))
        {
            _selectedEventKey = KeyOf(replacement);
            _editorSelectedLinkRoot = GetEditorLinkRoot(replacement);
            _statusMessage = $"Deleted note. Remaining points now continue from tick {replacement.Tick}, track {replacement.Track}.";
        }
        else
        {
            _selectedEventKey = null;
            _editorSelectedLinkRoot = null;
            _statusMessage = $"Deleted {selected.Count} note(s).";
        }
    }

    // Fast path for ordinary note edits. They do not require a full tempo, gear,
    // or projection rebuild; edits that touch panel tracks refresh the dedicated
    // skin animation data separately below.
    private void RefreshAfterEditorNoteMutation(bool rebuildTwinPairing, bool rebuildLinkGraph,
        IReadOnlyCollection<ChartEvent>? changedEvents = null,
        IReadOnlyCollection<int>? affectedTrackIndices = null,
        bool recalculateLastPlayableTick = true,
        bool incrementalPointRenderUpdate = false)
    {
        if (_chart is null)
            return;

        InvalidateEditorConnectorSplitPreviewCache();
        InvalidateEditorNoteGroupMarkerCache();
        // Refresh the authored route source after this edit, but retain the last
        // visible route while INFO is open. It will rebuild after the overlay closes.
        InvalidateEditorTimelineTraceEventCache();
        // The group-placement preview keeps its own occupancy/event snapshots.
        // A normal point edit can invalidate those without changing any link graph,
        // so do not rely on a later LinkTail rebuild to make the preview catch up.
        InvalidateEditorNoteGroupPlacementPreviewCache();
        InvalidateEditorSelectionRenderCache();
        _editorDiagnosticsDirty = true;

        if (rebuildTwinPairing)
            AresLoader.ReconstructTwinNotes(_chart);

        // Track lists are authoritative. Ordinary note edits update only the
        // touched event references in the flattened list; chart-wide operations
        // continue to use the full finalizer.
        if (changedEvents is not null)
        {
            AresLoader.FinalizeEventsIncremental(_chart, changedEvents, affectedTrackIndices);
            UpdateEditorEventTrackIndex(changedEvents);
        }
        else
            AresLoader.FinalizeEvents(_chart);

        var panelTracksChanged = affectedTrackIndices?.Any(track => track is >= 17 and <= 20) == true ||
            changedEvents?.Any(IsEditorPanelAnimationEvent) == true;
        if (panelTracksChanged && _tempo is not null)
        {
            // Drag/cut/paste use the fast event-delta path. Keep the skin-owned
            // panel_tracks tables in sync without rebuilding tempo, gear, or the
            // gameplay projection; the Lua animation runtime detects the new table
            // and rebuilds its event cursors on the next update.
            _skinRuntime.SetPanelTracks(_chart, _tempo);
            _pauseSkinRuntime.SetPanelTracks(_chart, _tempo);
            _resultSkinRuntime.SetPanelTracks(_chart, _tempo);
        }

        if (rebuildLinkGraph)
        {
            LinkBuilder.Build(_chart);
            RebuildLinkRootMap();
            RebuildLinkAdjacencyCache();
        }

        // Reconcile an inferred chart end only when an edit could have touched
        // the current endpoint. Rechecking the whole chart after every tap was
        // another hidden O(chart size) operation.
        var playRangeAdjusted = _chartEditorMode && recalculateLastPlayableTick &&
            ReconcilePlayTickAndPlayTime();
        if (playRangeAdjusted)
        {
            MarkEditorDirty(recomputeSavedBaseline: false);
            StoreActiveEditorDifficulty();
        }

        InvalidateEditorMetaStatsCache();
        _editorLevelEstimateCache.Clear();
        if (_gear is not null)
            _gameplayState = _gear.Initial;

        // The renderer depends on note events, but panel/SuperFlick lookups do not.
        // Rebuild link chains only when this edit changed the link graph, and refresh
        // occupancy only for the affected gameplay tracks where the cache permits it.
        var renderCacheUpdatedIncrementally = false;
        if (incrementalPointRenderUpdate && changedEvents is { Count: > 0 })
        {
            // Reconcile all point notes on the touched lanes from the authoritative
            // track lists. Updating only the changed references assumes every older
            // note on those lanes already has a valid render entry; one missing entry
            // can otherwise remain invisible and a later move can collide with its
            // stale key. Track-local reconciliation remains bounded to the lanes
            // involved in this edit, not the full chart.
            renderCacheUpdatedIncrementally = RebuildEditorPointNoteRenderCacheForTracks(
                affectedTrackIndices, changedEvents);
        }

        if (renderCacheUpdatedIncrementally && changedEvents is not null &&
            UpdateEditorNoteOccupancyIndexIncremental(changedEvents, affectedTrackIndices))
        {
            // Both render and occupancy indexes now reflect only the touched taps.
        }
        else if (renderCacheUpdatedIncrementally)
            RebuildEditorNoteOccupancyIndex(affectedTrackIndices);
        else
            RebuildRenderEventCache(rebuildAuxiliaryCaches: false,
                rebuildLinkCaches: rebuildLinkGraph, occupancyTrackIndices: affectedTrackIndices);
        _simultaneousCountsCache.Clear();
        // Lane mesh templates depend on viewport/projection settings, not note
        // contents. Clearing them here forced all 16 lanes (and their 3D paths) to
        // be regenerated after every edit despite no geometry change.
        // Score budgets are chart-wide. While the editor is paused they are not
        // consumed, so defer that rebuild until preview playback starts. Editing
        // during active playback still refreshes the model immediately.
        if (_playing)
            BuildScoreModel();
        else
            _scoreModelDirty = true;
        if (recalculateLastPlayableTick)
            _lastPlayableTick = CalculateLastPlayableTick();
    }

    private void RefreshAfterEditorMutation()
    {
        if (_chart is null)
            return;

        InvalidateEditorConnectorSplitPreviewCache();
        InvalidateEditorNoteGroupMarkerCache();
        InvalidateEditorSelectionRenderCache();
        _editorDiagnosticsDirty = true;
        RebuildChartTempoEventsFromTracks();

        // Auto Adjust remaps the track-16 Play End marker along with the later
        // chart events. Adopt its moved tick before synchronizing the marker from
        // the chart header; otherwise SynchronizePlayTickMarker would write the
        // old header tick back over the correctly remapped marker.
        var playEndMarker = _chartEditorMode
            ? _chart.FindTrack(16)?.Events
                .Where(AresLoader.IsPlayTickMarker)
                .OrderByDescending(ev => ev.Tick)
                .ThenByDescending(ev => ev.EventIndex)
                .FirstOrDefault()
            : null;
        var playTickAdjustedFromTimeline = playEndMarker is not null &&
            playEndMarker.Tick != _chart.PlayTick;
        if (playTickAdjustedFromTimeline && playEndMarker is not null)
            _chart.PlayTick = playEndMarker.Tick;

        // Rebuild links and twin-note metadata from the changed native events.
        // Do not rerun callback reconstruction: reconstructed events already in
        // this in-memory chart must not be duplicated by another reconstruction pass.
        AresLoader.FinalizeChart(_chart, reconstructAresCallbacks: false);
        RebuildLinkRootMap();
        RebuildLinkAdjacencyCache();
        _tempo = new TempoMap(_chart);
        var playRangeAdjusted = _chartEditorMode && ReconcilePlayTickAndPlayTime();
        if (_chartEditorMode)
            AresLoader.SynchronizePlayTickMarker(_chart);
        if (playTickAdjustedFromTimeline)
        {
            MarkEditorDirty(recomputeSavedBaseline: false);
            StoreActiveEditorDifficulty();
        }
        if (playRangeAdjusted)
        {
            MarkEditorDirty();
            StoreActiveEditorDifficulty();
        }
        InvalidateEditorMetaStatsCache();
        _editorLevelEstimateCache.Clear();
        _gear = new GearTimeline(_chart);
        _gameplayState = _gear.Initial;
        _skinRuntime.SetPanelTracks(_chart, _tempo);
        _pauseSkinRuntime.SetPanelTracks(_chart, _tempo);
        _resultSkinRuntime.SetPanelTracks(_chart, _tempo);
        RefreshGameplaySkinSongMetadata();
        RebuildRenderEventCache();
        _simultaneousCountsCache.Clear();
        InvalidateLaneMeshCache();
        BuildScoreModel();
        _projection.SetTempo(_tempo);
        _projection.RebuildPrecomputedNoteMotionPaths();
        _lastPlayableTick = CalculateLastPlayableTick();
        _lastPlayableTickReached = false;
    }

    public void ToggleGameplayPause()
    {
        if (!_lockMenuPlayMode || _chart is null)
            return;

        if (_gameplayResultActive)
        {
            // Keep the result screen visible while Game1 runs the global
            // return-to-song-select transition. The result overlay must not
            // disappear and expose gameplay underneath before the transition
            // has covered the screen.
            _pauseBackRequested = true;
            _audio.Stop();
            return;
        }

        if (_gameplayPaused)
            ContinueGameplay();
        else
            OpenGameplayPause();
    }

    private void OpenGameplayPause()
    {
        ReleasePhysicalLaneHighlightsForPause();
        _gameplayPaused = true;
        _pauseSelection = 0;
        _pauseBackRequested = false;
        _audio.Pause();
        RefreshSkinGameState();
        try
        {
            using (new LoadTimingScope("skin_runtime_pause_activation"))
            {
                if (_pauseSkinRuntime.EnsureLoaded() && _pauseSkinRuntime.IsLoaded)
                {
                    _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, true, _pauseSelection);
                    _pauseSkinRuntime.UpdateScreen(_graphics.Viewport.Width, _graphics.Viewport.Height);
                    _pauseSkinRuntime.InvokeOptionalPauseOpen();
                }
            }
        }
        catch (Exception ex)
        {
            Program.LogFatal("GAMEPLAY_PAUSE_SKIN_OPEN", ex);
        }
    }

    private void ContinueGameplay()
    {
        _gameplayPaused = false;

        // If the song has not actually started yet, there is no audio instance
        // to resume. This can happen during the startup warm-up or on the frame
        // where warm-up has just finished but _playbackStartPending is still
        // waiting for the normal startup path. Calling Resume() here would make
        // the audio begin immediately while the chart clock is still at zero,
        // bypassing SyncAudio() and permanently desyncing the run until Retry.
        if (_playbackStartPending || !_audioStartedForCurrentRun)
        {
            // The chart can already be running while the audio is still waiting
            // for a positive audio-origin tick. In that state the SoundEffect
            // instance is stopped, but it is not actually a paused playback.
            // Resume() would therefore start the music immediately from time 0,
            // ahead of the chart. Keep it stopped and let SyncAudio start it when
            // the chart reaches the real audio origin.
            _audio.Stop();
            _audioResyncPending = true;
        }
        else
        {
            // Gameplay pause does not change _playing, so SyncAudio cannot detect
            // the pause/resume edge the way it does for editor playback. Do not
            // resume the source at its old device position: ask SyncAudio to put
            // the source back at the current chart time before playback continues.
            _audioResyncPending = true;
        }

        _pauseSkinRuntime.InvokeOptionalPauseClose();
    }

    public bool ConsumePauseBackRequested()
    {
        if (!_pauseBackRequested)
            return false;

        _pauseBackRequested = false;
        return true;
    }

    public bool ConsumeGameplayRetryTransitionRequest()
    {
        if (!_gameplayRetryTransitionRequested)
            return false;

        _gameplayRetryTransitionRequested = false;
        return true;
    }

    public void RetryGameplayForTransition()
    {
        _holdGameplayIntroUntilTransitionComplete = true;
        _resultSkinRuntime.InvokeOptionalResultClose();
        RetryGameplay();

        // Retry first resets the skin's gameplay state. Re-enter the same hidden
        // preparation lifecycle used by a fresh chart load afterwards; otherwise
        // the Default skin can remain in its "waiting" panel state with
        // prewarm_render_complete=false. StartupWarmupComplete then waits forever
        // because waiting mode deliberately does not render the prewarm frame.
        if (_playbackStartPending)
            OnGameplayPreparing();
        else
            _holdGameplayIntroUntilTransitionComplete = false;
    }

    public void CommitGameplayResultTransition()
    {
        if (_gameplayResultActive)
        {
            _gameplayResultActive = false;
            _resultSkinRuntime.InvokeOptionalResultClose();
        }

        _gameplayResultTransitionPending = false;
        _pauseBackRequested = false;
    }

    public bool ConsumeGameplayResultTransitionRequest()
    {
        if (!_gameplayResultTransitionPending)
            return false;

        // Keep the request pending until Game1 starts the transition and invokes
        // ActivateGameplayResultForTransition().
        return true;
    }

    public bool ActivateGameplayResultForTransition()
    {
        if (!_gameplayResultTransitionPending || _gameplayResultActive || _chart is null)
            return false;

        _gameplayResultTransitionPending = false;
        _gameplayResultActive = true;
        RefreshResultSongInfo();
        using (new LoadTimingScope("skin_runtime_result_activation"))
            _resultSkinRuntime.EnsureLoaded();
        _resultSkinRuntime.SetClearType(IsAutoplayRun ? "AUTOPLAY" : GetClearType());
        _gameplayPaused = false;
        _pauseBackRequested = false;
        RefreshSkinGameState();
        var (virtualWidth, virtualHeight) = GetVirtualResolution(_graphics.Viewport.Width, _graphics.Viewport.Height);
        _resultSkinRuntime.UpdateScreen(virtualWidth, virtualHeight);
        _resultSkinRuntime.InvokeOptionalResultOpen();
        return true;
    }

    public void UpdateResultScreen(GameTime gameTime)
        => UpdateGameplayResult(gameTime);

    private void SaveCompletedScoreIfNeeded()
    {
        if (_scoreSavedForCurrentRun)
            return;

        // Hard-gauge Game Over is an interrupted run, not a submitted score.
        // Regular stage failure still reaches the result flow and is saved below.
        if (_hardGaugeGameOverActive)
        {
            _scoreSavedForCurrentRun = true;
            return;
        }

        // Autoplay can still reach the result screen, but its performance must
        // never overwrite or create a saved score record.
        if (IsAutoplayRun)
        {
            _scoreSavedForCurrentRun = true;
            return;
        }

        if (string.IsNullOrWhiteSpace(_scoreRecordPath) || _chart is null)
            return;

        _scoreSavedForCurrentRun = true;

        var clearType = GetClearType();
        var record = ScoreSaveStore.Shared.Update(
            _scoreRecordPath,
            GetDisplayedScore(),
            GetAccuracyPercent(),
            _maxCombo,
            GetGrade(),
            clearType,
            _perfectPlusCount,
            _perfectCount,
            _goodCount,
            _missCount);

        Program.LogRuntime($"SCORE_SAVED chart={ScoreSaveStore.MakeKey(_scoreRecordPath)} score={GetDisplayedScore()} accuracy={GetAccuracyPercent():0.000} maxCombo={_maxCombo} perfectPlus={_perfectPlusCount} perfect={_perfectCount} good={_goodCount} miss={_missCount} grade={GetGrade()} clear={clearType}");
    }

    private string GetClearType()
    {
        var gaugeType = GameConfig.NormalizeGaugeType(_skin.GameConfig.Gauge);
        var failed = gaugeType == "hard"
            ? _hardGauge <= 0.0
            : _easyGauge < EasyGaugeClear;

        if (failed)
            return "FAILED";
        if (_missCount > 0)
            return "CLEAR";
        if (_goodCount > 0)
            return "FULL COMBO";
        if (_perfectCount > 0)
            return "ALL PERFECT";
        if (_perfectPlusCount > 0)
            return "ALL PERFECT+";
        return "CLEAR";
    }

    private void BeginClearAnimationDebugProbe()
    {
        _debugClearTriggerCount++;
        _debugClearProbeFrames = 120;
        _debugClearMaxFrameMs = 0;
        _debugClearMaxSkinBuildMs = 0;
        _debugClearMaxSkinDrawMs = 0;
        _debugClearMaxAllocBytes = 0;
        _debugClearGc0 = 0;
        _debugClearGc1 = 0;
        _debugClearGc2 = 0;
    }

    private void OpenGameplayResult(bool manualTrigger = false)
    {
        if (!_lockMenuPlayMode || _chart is null || _gameplayResultActive || _gameplayResultTransitionPending)
            return;

        if (manualTrigger)
        {
            // F12 is a normal-play-only test hook. Freeze the current gameplay
            // state exactly where it is and begin the same result transition that
            // would normally run at the authored chart end.
            _playing = false;
            _playbackStartPending = false;
            _audio.Stop();
            _audioResyncPending = false;
            _skinRuntime.OnSongEnd();
        }

        _gameplayResultTransitionPending = true;
    }

    private void UpdateGameplayResult(GameTime gameTime)
    {
        var keyboard = Keyboard.GetState();

        if (Pressed(keyboard, Keys.F10))
        {
            RefreshSkinUiConfig();
            var (refreshWidth, refreshHeight) = GetVirtualResolution(_graphics.Viewport.Width, _graphics.Viewport.Height);
            _resultSkinRuntime.UpdateScreen(refreshWidth, refreshHeight);
            _resultSkinRuntime.InvokeOptionalResultOpen();
            _previousKeyboard = keyboard;
            return;
        }

        if (KeybindSettings.IsPressed("gameplay_result_retry"))
        {
            _gameplayRetryTransitionRequested = true;
            _previousKeyboard = keyboard;
            return;
        }

        if (KeybindSettings.IsPressed("gameplay_result_continue"))
        {
            // Do not close the result screen yet. Game1 will start a global
            // transition and only the transition handoff should remove this
            // screen.
            _pauseBackRequested = true;
            _audio.Stop();
            _previousKeyboard = keyboard;
            return;
        }

        var (virtualWidth, virtualHeight) = GetVirtualResolution(_graphics.Viewport.Width, _graphics.Viewport.Height);
        _resultSkinRuntime.UpdateScreen(virtualWidth, virtualHeight);
        RefreshSkinGameState();
        _resultSkinRuntime.Update((float)gameTime.ElapsedGameTime.TotalSeconds);
        _previousKeyboard = keyboard;
    }

    private void UpdateHardGaugeGameOver(GameTime gameTime)
    {
        var keyboard = Keyboard.GetState();
        if (KeybindSettings.IsPressed("gameplay_result_retry"))
        {
            _gameplayRetryTransitionRequested = true;
            _previousKeyboard = keyboard;
            return;
        }

        if (KeybindSettings.IsPressed("gameplay_result_continue"))
        {
            _pauseBackRequested = true;
            _audio.Stop();
            _previousKeyboard = keyboard;
            return;
        }

        UpdateHardGaugeGameOverVisuals(gameTime);
        _previousKeyboard = keyboard;
    }

    private void UpdateHardGaugeGameOverVisuals(GameTime gameTime)
    {
        var (virtualWidth, virtualHeight) = GetVirtualResolution(_graphics.Viewport.Width, _graphics.Viewport.Height);
        _skinRuntime.UpdateScreen(virtualWidth, virtualHeight);
        RefreshSkinGameState();
        _skinRuntime.Update((float)gameTime.ElapsedGameTime.TotalSeconds);
    }

    private void BeginHardGaugeGameOver()
    {
        if (_hardGaugeGameOverActive || !_lockMenuPlayMode || _chartEditorMode ||
            GameConfig.NormalizeGaugeType(_skin.GameConfig.Gauge) != "hard" || _hardGauge > 0.0)
            return;

        _hardGaugeGameOverActive = true;
        _gameplayPaused = false;
        _gameplayResultActive = false;
        _gameplayResultTransitionPending = false;
        _pauseBackRequested = false;
        _playing = false;
        _playbackStartPending = false;
        _audio.Stop();
        _audioResyncPending = false;
        _skinIntroRemainingSeconds = 0;
        _skinOutroRemainingSeconds = 0;
        _skinIntroStarted = false;
        _skinOutroStarted = false;
        SaveCompletedScoreIfNeeded();
        RefreshSkinGameState();
        _skinRuntime.OnHardGaugeFailure();
        Program.LogRuntime("HARD_GAUGE_GAME_OVER");
    }

    private void RetryGameplay()
    {
        if (_chart is null || _tempo is null)
            return;

        try
        {
            // Restart the current loaded chart from tick 0. Merely changing
            // _playSeconds leaves hit/gauge/hold/superFlick state behind.
            _gameplayResultActive = false;
            _gameplayResultTransitionPending = false;
            _gameplayRetryTransitionRequested = false;
            _hardGaugeGameOverActive = false;
            _pauseBackRequested = false;
            _gameplayPaused = false;
            _audio.Stop();
            _playSeconds = 0;
            _lastPlayableTickReached = false;
            _autoSoundSeconds = 0;
            _autoJudgementSeconds = 0;
            // Retry is a full gameplay restart: clear transient gameplay state
            // and the current results, but keep the precomputed chart score/gauge
            // and accuracy checkpoint counts intact.
            ResetGameplayTransientState();
            ResetGameplayResults();
            _scoreSavedForCurrentRun = false;
            _projection.ScrollSpeedScale = _skin.GameConfig.ScrollSpeedScale;
            _playing = false;
            _playbackStartPending = true;
            BeginGameplayStartupWarmup();
            _audioResyncPending = true;
            _audioStartedForCurrentRun = false;
            // A retry follows the same startup route as a fresh play: warm-up,
            // skin intro, then the audio/chart clock. Reusing the previous intro
            // flags can leave the result->gameplay handoff in a half-started state.
            _skinIntroRemainingSeconds = 0;
            _skinIntroStarted = false;
            _skinOutroRemainingSeconds = 0;
            _skinOutroStarted = false;
            RefreshSkinGameState();
            _skinRuntime.OnGameplayRetry();
            _pauseSkinRuntime.InvokeOptionalPauseClose();
        }
        catch (Exception ex)
        {
            _playing = false;
            _playbackStartPending = false;
            _holdGameplayIntroUntilTransitionComplete = false;
            _audioResyncPending = false;
            _audio.Stop();
            _statusMessage = $"Retry failed: {ex.Message}";
            _gameplayPaused = true;
        }
    }

    private void SetPauseScrollSpeed(double value)
    {
        value = Math.Clamp(value, _pauseScrollSpeedMin, _pauseScrollSpeedMax);
        value = _pauseScrollSpeedMin
              + Math.Round((value - _pauseScrollSpeedMin) / PauseScrollSpeedStep, MidpointRounding.AwayFromZero)
                * PauseScrollSpeedStep;
        value = Math.Clamp(value, _pauseScrollSpeedMin, _pauseScrollSpeedMax);
        _projection.ScrollSpeedScale = (float)value;
        _skin.GameConfig.ScrollSpeedScale = (float)value;
    }

    private void AdjustPauseScrollSpeed(double delta)
        => SetPauseScrollSpeed(_projection.ScrollSpeedScale + delta);

    private void UpdateGameplayPause(GameTime gameTime)
    {
        var keyboard = Keyboard.GetState();
        var mouse = GlobalInput.Mouse;

        // The configured global Back action closes the pause menu just like Escape.
        // Game1 handles Escape itself; this catches alternate configured bindings.
        if (KeybindSettings.IsPressed("menu_back"))
        {
            ContinueGameplay();
            _previousKeyboard = keyboard;
            return;
        }

        if (_lockMenuPlayMode && Pressed(keyboard, Keys.F10))
        {
            RefreshSkinUiConfig();
            var (refreshWidth, refreshHeight) = GetVirtualResolution(_graphics.Viewport.Width, _graphics.Viewport.Height);
            try
            {
                if (_pauseSkinRuntime.IsLoaded)
                {
                    _pauseSkinRuntime.UpdateScreen(refreshWidth, refreshHeight);
                    _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, true, _pauseSelection);
                    _pauseSkinRuntime.InvokeOptionalPauseOpen();
                }
            }
            catch (Exception ex)
            {
                Program.LogFatal("GAMEPLAY_PAUSE_SKIN_REFRESH", ex);
            }
            _previousKeyboard = keyboard;

            return;
        }

        if (KeybindSettings.IsPressed("menu_up"))
            _pauseSelection = (_pauseSelection + 3) % 4;
        if (KeybindSettings.IsPressed("menu_down"))
            _pauseSelection = (_pauseSelection + 1) % 4;

        if (_pauseSelection == 3)
        {
            if (KeybindSettings.IsPressed("menu_left"))
                AdjustPauseScrollSpeed(-PauseScrollSpeedStep);
            if (KeybindSettings.IsPressed("menu_right"))
                AdjustPauseScrollSpeed(PauseScrollSpeedStep);
        }

        if (KeybindSettings.IsPressed("menu_confirm"))
            ActivatePauseSelection();

        var pauseVirtual = GetVirtualResolution(_graphics.Viewport.Width, _graphics.Viewport.Height);
        var pauseMouseX = mouse.X * (pauseVirtual.Width / (float)Math.Max(1, _graphics.Viewport.Width));
        var pauseMouseY = mouse.Y * (pauseVirtual.Height / (float)Math.Max(1, _graphics.Viewport.Height));
        var pauseMousePressed = mouse.LeftButton == ButtonState.Pressed &&
                                GlobalInput.PreviousMouse.LeftButton != ButtonState.Pressed;
        var pauseSkinInputHandled = false;
        if (_pauseSkinRuntime.IsLoaded)
        {
            try
            {
                _pauseSkinRuntime.UpdateUiPointer(
                    pauseMouseX,
                    pauseMouseY,
                    mouse.LeftButton == ButtonState.Pressed);

                // Lua skins own their pointer geometry. If any part of the Lua
                // input/update path fails, the C# controls take over immediately.
                if (pauseMousePressed)
                {
                    _pauseSkinRuntime.HandleUiPointerPressed(pauseMouseX, pauseMouseY);
                    var action = _pauseSkinRuntime.ConsumeUiAction();
                    if (action is not null)
                    {
                        HandlePauseSkinAction(action);
                        pauseSkinInputHandled = true;
                    }
                }

                if (mouse.LeftButton == ButtonState.Pressed && _pauseSkinRuntime.IsLoaded &&
                    _pauseSkinRuntime.HandleUiPointerDrag(pauseMouseX, pauseMouseY))
                {
                    var action = _pauseSkinRuntime.ConsumeUiAction();
                    if (action is not null)
                    {
                        HandlePauseSkinAction(action);
                        pauseSkinInputHandled = true;
                    }
                }

                _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, true, _pauseSelection);
                _pauseSkinRuntime.UpdateScreen(pauseVirtual.Width, pauseVirtual.Height);
                _pauseSkinRuntime.Update((float)gameTime.ElapsedGameTime.TotalSeconds);
            }
            catch (Exception ex)
            {
                Program.LogFatal("GAMEPLAY_PAUSE_SKIN_UPDATE", ex);
            }
        }

        if (!_pauseSkinRuntime.IsLoaded && pauseMousePressed && !pauseSkinInputHandled)
        {
            var layout = GetFallbackPauseLayout(pauseVirtual.Width, pauseVirtual.Height);
            for (var i = 0; i < layout.Buttons.Length; i++)
            {
                if (!layout.Buttons[i].Contains((int)pauseMouseX, (int)pauseMouseY))
                    continue;
                _pauseSelection = i;
                ActivatePauseSelection();
                _previousKeyboard = keyboard;
                return;
            }

            if (layout.SpeedRow.Contains((int)pauseMouseX, (int)pauseMouseY))
            {
                _pauseSelection = 3;
                if (pauseMouseX < layout.SpeedRow.Center.X)
                    AdjustPauseScrollSpeed(-PauseScrollSpeedStep);
                else
                    AdjustPauseScrollSpeed(PauseScrollSpeedStep);
            }
        }

        _previousKeyboard = keyboard;

    }

    private void ActivatePauseSelection()
    {
        switch (_pauseSelection)
        {
            case 0:
                ContinueGameplay();
                break;
            case 1:
                // Route pause-menu retries through Game1's transition coordinator.
                // Calling RetryGameplay() here restarted the Playfield immediately,
                // bypassing RetryGameplayForTransition() and its skin preparation
                // callback. The Default skin consequently remained in its
                // "waiting" presentation state, while startup readiness waited
                // forever for a hidden prewarm render that could never complete.
                // Game1 consumes this request after Playfield.Update and runs the
                // same covered retry flow used by the result screen.
                _gameplayRetryTransitionRequested = true;
                Program.LogRuntime("GAMEPLAY_RETRY_REQUESTED source=pause_menu");
                break;
            case 2:
                _pauseBackRequested = true;
                _gameplayPaused = false;
                _audio.Stop();
                break;
        }
    }

    private void HandlePauseSkinAction(SkinUiAction action)
    {
        switch (action.Name.Trim().ToLowerInvariant())
        {
            case "pause_action":
                if (action.Value is double number &&
                    double.IsFinite(number) &&
                    Math.Truncate(number) == number &&
                    number >= 1 && number <= 3)
                {
                    _pauseSelection = (int)number - 1;
                    ActivatePauseSelection();
                }
                break;

            case "set_scroll_speed":
                if (action.Value is double speed && double.IsFinite(speed))
                {
                    _pauseSelection = 3;
                    SetPauseScrollSpeed(speed);
                }
                break;
        }
    }

    private RenderConfig GetActiveViewPlayfieldConfig()
    {
        return _topDownViewEnabled ? _editorPlayfieldConfig : _skin.RenderConfig;
    }

    private void ApplyActiveViewPlayfieldConfig(bool rebuildChartMotionPaths = true)
    {
        var activeConfig = GetActiveViewPlayfieldConfig();
        _projection.LoadRenderConfig(activeConfig);
        _projection.Compact = _compact;
        if (rebuildChartMotionPaths)
            _projection.RebuildPrecomputedNoteMotionPaths();
        QueueLegacyHitAnimationPreload(activeConfig);
        InvalidateLaneMeshCache();
        _editorHoverCacheValid = false;
    }

    private void ToggleTopDownView()
    {
        if (_chartEditorMode)
        {
            if (_topDownViewEnabled)
            {
                // Going from 2D to 3D temporarily locks the actual layout to
                // collapsed. Keep the user's preferred 2D state untouched.
                if (!_editorPanelsViewEnabled)
                    _editorPreferredCompact = _compact;
                _topDownViewEnabled = false;
                _compact = true;
            }
            else
            {
                // Returning to 2D restores the user's previous expanded or
                // collapsed choice (Panels view independently requires collapse).
                _topDownViewEnabled = true;
                _compact = _editorPanelsViewEnabled ? true : _editorPreferredCompact;
            }
        }
        else
        {
            _topDownViewEnabled = !_topDownViewEnabled;
        }

        ApplyActiveViewPlayfieldConfig();
        _projection.InvalidateGeometryCaches();
        InvalidateLaneMeshCache();
        _editorHoverCacheValid = false;
        NotifySkinHitEffectViewChanged();
        _statusMessage = _chartEditorMode
            ? (_topDownViewEnabled ? "Top-down 2D view enabled." : "3D view enabled.")
            : (_topDownViewEnabled
                ? "Top-down 2D view enabled."
                : "Gameplay playfield view restored (Tab switches to the editor skin configuration)");
    }

    private void RefreshChartEditorInterfaceLayoutForActiveScript(bool force = false)
    {
        var activeScriptPath = _chartEditorInterfaceRuntime.ActiveScriptPath;
        if (!force && string.Equals(
                _chartEditorInterfaceLayoutScriptPath,
                activeScriptPath,
                StringComparison.OrdinalIgnoreCase))
            return;

        _chartEditorInterfaceLayout = ChartEditorInterfaceLayout.Load(_skin, activeScriptPath);
        _chartEditorInterfaceLayoutScriptPath = activeScriptPath;
    }

    private bool ReloadEditorPlayfieldConfig(out string? error)
    {
        if (_skinRuntime.TryGetPlayfieldConfig("editor", out var skinConfig, out error))
        {
            _editorPlayfieldConfig = skinConfig;
            return true;
        }

        _editorPlayfieldConfig = PlayfieldConfigLoader.LoadBuiltInDefault(
            _graphics.Viewport.Width, _graphics.Viewport.Height);
        return false;
    }

    private bool ReloadGameplayPlayfieldConfig(out string? error)
    {
        if (_skinRuntime.TryGetPlayfieldConfig("gameplay", out var skinConfig, out error))
        {
            _skin.RenderConfig = skinConfig;
            return true;
        }

        _skin.RenderConfig = PlayfieldConfigLoader.LoadBuiltInDefault(
            _graphics.Viewport.Width, _graphics.Viewport.Height);
        return false;
    }

    private bool RefreshPlayfieldConfigForViewportIfNeeded(int virtualWidth, int virtualHeight)
    {
        if (virtualWidth == _lastPlayfieldConfigVirtualWidth &&
            virtualHeight == _lastPlayfieldConfigVirtualHeight)
            return true;

        // Evaluate the selected skin's playfield API against the current virtual screen dimensions.
        // The playfieldConfig module inherits from the bundled Default skin when not overridden.
        _skinRuntime.UpdateScreen(virtualWidth, virtualHeight);
        var gameplayConfigOk = ReloadGameplayPlayfieldConfig(out var gameplayConfigError);
        var editorConfigOk = ReloadEditorPlayfieldConfig(out var editorConfigError);
        if (!gameplayConfigOk)
            _statusMessage = $"Gameplay playfield config refresh failed: {gameplayConfigError}";
        else if (!editorConfigOk)
            _statusMessage = $"Editor playfield config refresh failed: {editorConfigError}";

        ApplyActiveViewPlayfieldConfig();
        _lastPlayfieldConfigVirtualWidth = virtualWidth;
        _lastPlayfieldConfigVirtualHeight = virtualHeight;
        return gameplayConfigOk && editorConfigOk;
    }

    private void RefreshSkinUiConfig(bool reloadPlayfieldConfig = true)
    {
        var (scriptVirtualWidth, scriptVirtualHeight) = GetVirtualResolution(
            _graphics.Viewport.Width,
            _graphics.Viewport.Height);
        _skinRuntime.UpdateScreen(scriptVirtualWidth, scriptVirtualHeight);
        _pauseSkinRuntime.UpdateScreen(scriptVirtualWidth, scriptVirtualHeight);
        _resultSkinRuntime.UpdateScreen(scriptVirtualWidth, scriptVirtualHeight);
        _chartEditorInterfaceRuntime.UpdateScreen(scriptVirtualWidth, scriptVirtualHeight);
        var scriptOk = _skinRuntime.Reload();
        var scriptError = _skinRuntime.LastError;
        var pauseScriptOk = _pauseSkinRuntime.IsInitialLoadDeferred || _pauseSkinRuntime.Reload();
        var pauseScriptError = _pauseSkinRuntime.LastError;
        var resultScriptOk = _resultSkinRuntime.IsInitialLoadDeferred || _resultSkinRuntime.Reload();
        var resultScriptError = _resultSkinRuntime.LastError;
        var editorInterfaceScriptOk = _chartEditorInterfaceRuntime.IsInitialLoadDeferred || _chartEditorInterfaceRuntime.Reload();
        var editorInterfaceScriptError = _chartEditorInterfaceRuntime.LastError;

        var playfieldOk = true;
        var editorPlayfieldOk = true;
        string? playfieldError = null;
        string? editorPlayfieldError = null;
        if (reloadPlayfieldConfig)
        {
            // Reload the skin script first so the configuration callback is evaluated
            // from the same freshly loaded script and screen dimensions.
            playfieldOk = ReloadGameplayPlayfieldConfig(out playfieldError);
            editorPlayfieldOk = ReloadEditorPlayfieldConfig(out editorPlayfieldError);
            if (playfieldOk && editorPlayfieldOk)
            {
                ApplyActiveViewPlayfieldConfig();
                _lastPlayfieldConfigVirtualWidth = scriptVirtualWidth;
                _lastPlayfieldConfigVirtualHeight = scriptVirtualHeight;
            }
        }

        RefreshChartEditorInterfaceLayoutForActiveScript(force: true);
        _lastSkinScriptVirtualWidth = scriptVirtualWidth;
        _lastSkinScriptVirtualHeight = scriptVirtualHeight;
        if (scriptOk)
        {
            _skin.UIConfig = _skinRuntime.UIConfig;
            _comboPulseTimer = 0;
            _judgementPulseTimer = 0;
        }

        if (playfieldOk && editorPlayfieldOk && scriptOk && pauseScriptOk && resultScriptOk && editorInterfaceScriptOk)
        {
            _statusMessage = _skinRuntime.IsLoaded
                ? $"Render + skin.lua loaded (F10) | ahead={_projection.RenderDistanceAhead:0} behind={_projection.RenderDistanceBehind:0} laneEnd={_projection.LaneEndLength:0}"
                : $"Render refreshed; no skin.lua loaded (F10) | ahead={_projection.RenderDistanceAhead:0} behind={_projection.RenderDistanceBehind:0} laneEnd={_projection.LaneEndLength:0}";
        }
        else
        {
            var errors = new List<string>();
            if (!playfieldOk) errors.Add($"gameplayPlayfield={playfieldError}");
            if (!editorPlayfieldOk) errors.Add($"editorPlayfield={editorPlayfieldError}");
            if (!scriptOk) errors.Add($"script={scriptError}");
            if (!pauseScriptOk) errors.Add($"pause={pauseScriptError}");
            if (!resultScriptOk) errors.Add($"result={resultScriptError}");
            if (!editorInterfaceScriptOk) errors.Add($"chartEditorInterface={editorInterfaceScriptError}");
            _statusMessage = $"Config refresh failed: {string.Join("; ", errors)}";
        }
    }

    /// <summary>
    /// Ensures playfield configuration matches the current viewport. Gameplay skin
    /// scripts are only re-executed when their captured screen dimensions differ
    /// or a runtime previously failed to load. F10 remains the full manual reload.
    /// </summary>
    public bool ReloadSkinForCurrentViewport()
    {
        try
        {
            var (virtualWidth, virtualHeight) = GetVirtualResolution(
                _graphics.Viewport.Width,
                _graphics.Viewport.Height);
            var scriptsAlreadyMatchViewport =
                virtualWidth == _lastSkinScriptVirtualWidth &&
                virtualHeight == _lastSkinScriptVirtualHeight &&
                _skinRuntime.LastError is null &&
                _pauseSkinRuntime.LastError is null &&
                _resultSkinRuntime.LastError is null &&
                _chartEditorInterfaceRuntime.LastError is null;
            // Refresh the playfield's camera/lane configuration from the selected skin
            // API and its inherited Default module after viewport dimensions are established.
            var playfieldConfigOk = RefreshPlayfieldConfigForViewportIfNeeded(virtualWidth, virtualHeight);
            if (scriptsAlreadyMatchViewport)
            {
                // This is also the initial editor-entry path when the skin was
                // already loaded for the song-select/gameplay Playfield. Make
                // sure preview-only animation fonts are ready before preview is
                // entered, even though no Lua reload was needed.
                PrewarmGameplayAnimationFontsIfActive();
                return playfieldConfigOk;
            }

            Program.LogRuntime($"PLAYFIELD_STARTUP_SKIN_RELOAD_BEGIN viewport={virtualWidth}x{virtualHeight}");
            // Re-execute Lua when dimensions changed or a runtime failed, then
            // re-evaluate the unified config callback from that new Lua environment.
            var playfieldConfigStatus = _statusMessage;
            RefreshSkinUiConfig(reloadPlayfieldConfig: true);
            if (!playfieldConfigOk)
                _statusMessage = playfieldConfigStatus;
            _lastSkinScriptVirtualWidth = virtualWidth;
            _lastSkinScriptVirtualHeight = virtualHeight;
            _editorGameplayPreviewSkinWarmupAttempted = false;
            RefreshSkinGameState();
            var scriptsOk = _skinRuntime.LastError is null &&
                            _pauseSkinRuntime.LastError is null &&
                            _resultSkinRuntime.LastError is null &&
                            _chartEditorInterfaceRuntime.LastError is null;
            if (scriptsOk)
            {
                PrewarmGameplayAnimationFontsIfActive();
                if (_chartEditorMode && _chart is not null && _tempo is not null)
                    PrewarmEditorGameplayPreviewSkin();
            }
            var ok = playfieldConfigOk && scriptsOk;
            Program.LogRuntime($"PLAYFIELD_STARTUP_SKIN_RELOAD_DONE ok={ok} scripts={scriptsOk} playfieldConfig={playfieldConfigOk}");
            return ok;
        }
        catch (Exception ex)
        {
            Program.LogFatal("PLAYFIELD_STARTUP_SKIN_RELOAD", ex);
            return false;
        }
    }

    public bool ReloadSkinScripts()
    {
        try
        {
            Program.LogRuntime("PLAYFIELD_SKIN_SCRIPTS_RELOAD_BEGIN");
            var (virtualWidth, virtualHeight) = GetVirtualResolution(
                _graphics.Viewport.Width,
                _graphics.Viewport.Height);
            _skinRuntime.UpdateScreen(virtualWidth, virtualHeight);
            _pauseSkinRuntime.UpdateScreen(virtualWidth, virtualHeight);
            _resultSkinRuntime.UpdateScreen(virtualWidth, virtualHeight);
            _chartEditorInterfaceRuntime.UpdateScreen(virtualWidth, virtualHeight);
            var scriptOk = _skinRuntime.Reload();
            var pauseOk = _pauseSkinRuntime.IsInitialLoadDeferred || _pauseSkinRuntime.Reload();
            var resultOk = _resultSkinRuntime.IsInitialLoadDeferred || _resultSkinRuntime.Reload();
            var editorInterfaceOk = _chartEditorInterfaceRuntime.IsInitialLoadDeferred || _chartEditorInterfaceRuntime.Reload();
            string? gameplayConfigError = null;
            string? editorConfigError = null;
            var gameplayConfigOk = scriptOk && ReloadGameplayPlayfieldConfig(out gameplayConfigError);
            var editorConfigOk = scriptOk && ReloadEditorPlayfieldConfig(out editorConfigError);
            if (gameplayConfigOk && editorConfigOk)
            {
                ApplyActiveViewPlayfieldConfig();
                _lastPlayfieldConfigVirtualWidth = virtualWidth;
                _lastPlayfieldConfigVirtualHeight = virtualHeight;
            }
            else if (scriptOk)
                _statusMessage = !gameplayConfigOk
                    ? $"Gameplay playfield config reload failed: {gameplayConfigError}"
                    : $"Editor playfield config reload failed: {editorConfigError}";
            RefreshChartEditorInterfaceLayoutForActiveScript(force: true);
            _lastSkinScriptVirtualWidth = virtualWidth;
            _lastSkinScriptVirtualHeight = virtualHeight;

            if (scriptOk)
                _skin.UIConfig = _skinRuntime.UIConfig;

            _editorGameplayPreviewSkinWarmupAttempted = false;
            RefreshSkinGameState();
            if (scriptOk)
            {
                PrewarmGameplayAnimationFontsIfActive();
                if (_chartEditorMode && _chart is not null && _tempo is not null)
                    PrewarmEditorGameplayPreviewSkin();
            }
            var ok = scriptOk && pauseOk && resultOk && editorInterfaceOk && gameplayConfigOk && editorConfigOk;
            Program.LogRuntime($"PLAYFIELD_SKIN_SCRIPTS_RELOAD_DONE ok={ok} main={scriptOk} pause={pauseOk} result={resultOk} chartEditor={editorInterfaceOk} gameplayConfig={gameplayConfigOk} editorConfig={editorConfigOk}");
            return ok;
        }
        catch (Exception ex)
        {
            Program.LogFatal("PLAYFIELD_SKIN_SCRIPTS_RELOAD", ex);
            return false;
        }
    }

    private SkinRuntime CreateSkinRuntime(SkinContext skin, string scriptFileName, int width, int height)
    {
        var runtime = new SkinRuntime(
            skin.SkinDirectory,
            _graphics,
            scriptFileName,
            skin.GameConfig,
            UserDataPaths.GameConfigPath,
            width,
            height,
            skinSparklesEffect: _skinSparklesEffect,
            skinQuad3DEffect: _skinQuad3DEffect,
            deferInitialLoad: !string.Equals(
                Path.GetFileName(scriptFileName), "skin.lua", StringComparison.OrdinalIgnoreCase));

        if (string.Equals(scriptFileName, "chartEditorInterface.lua", StringComparison.OrdinalIgnoreCase))
        {
            runtime.SetUiScrollHandlerResolver(id => id switch
            {
                "editor_note_groups_scrollbar" => _editorNoteGroupsScroll,
                "editor_meta_scrollbar" => _editorMetaScroll,
                "editor_problems_scrollbar" => _editorProblemsScroll,
                _ => null
            });
        }

        return runtime;
    }

    /// <summary>
    /// Rebinds every skin-owned resource while keeping the currently open chart
    /// and editor state alive. This is used when the selected skin changes from
    /// the editor's Settings screen.
    /// </summary>
    public bool ApplySkinContext(SkinContext skin)
    {
        ArgumentNullException.ThrowIfNull(skin);

        SkinRuntime? nextGameplayRuntime = null;
        SkinRuntime? nextPauseRuntime = null;
        SkinRuntime? nextResultRuntime = null;
        SkinRuntime? nextEditorInterfaceRuntime = null;
        HitSoundPlayer? nextHitSounds = null;
        NoteTextures? nextTextures = null;

        try
        {
            var (virtualWidth, virtualHeight) = GetVirtualResolution(
                _graphics.Viewport.Width, _graphics.Viewport.Height);
            nextGameplayRuntime = CreateSkinRuntime(skin, "skin.lua", virtualWidth, virtualHeight);
            nextPauseRuntime = CreateSkinRuntime(skin, "gameplayPause.lua", virtualWidth, virtualHeight);
            nextResultRuntime = CreateSkinRuntime(skin, "gameplayResult.lua", virtualWidth, virtualHeight);
            nextEditorInterfaceRuntime = CreateSkinRuntime(skin, "chartEditorInterface.lua", virtualWidth, virtualHeight);

            var defaultSkinDirectory = SkinScriptPathResolver.DefaultSkinDirectory(skin.RootDirectory);
            var defaultAudioDirectory = Path.Combine(defaultSkinDirectory, "audio");
            nextHitSounds = new HitSoundPlayer(skin.AudioDirectory, defaultAudioDirectory);
            nextTextures = new NoteTextures(
                _graphics,
                skin.TextureDirectory,
                Path.Combine(defaultSkinDirectory, "textures"));
        }
        catch (Exception ex)
        {
            nextGameplayRuntime?.Dispose();
            nextPauseRuntime?.Dispose();
            nextResultRuntime?.Dispose();
            nextEditorInterfaceRuntime?.Dispose();
            nextHitSounds?.Dispose();
            nextTextures?.Dispose();
            Program.LogFatal("PLAYFIELD_SKIN_SWITCH_PREPARE", ex);
            _statusMessage = $"Could not load skin '{skin.SkinName}': {ex.Message}";
            return false;
        }

        // Build all replacement resources before releasing the active ones. This
        // avoids leaving the editor without a usable skin if the new skin fails to
        // initialize partway through.
        _skinRuntime.Dispose();
        _pauseSkinRuntime.Dispose();
        _resultSkinRuntime.Dispose();
        _chartEditorInterfaceRuntime.Dispose();
        _hitSounds.Dispose();
        _textures.Dispose();
        _editorMetronomeSound?.Dispose();
        _editorMetronomeSound = null;
        _editorMetronomeSoundLoadAttempted = false;
        _editorMetronomeLastGridIndex = null;

        _skin = skin;
        _skinRuntime = nextGameplayRuntime!;
        _pauseSkinRuntime = nextPauseRuntime!;
        _resultSkinRuntime = nextResultRuntime!;
        _chartEditorInterfaceRuntime = nextEditorInterfaceRuntime!;
        _editorGameplayPreviewSkinWarmupAttempted = false;
        _feedbackRenderWarmupDone = false;
        _hitSounds = nextHitSounds!;
        _textures = nextTextures!;

        _skin.UIConfig = _skinRuntime.UIConfig;
        var editorModeForGameplaySkin = _chartEditorMode && !_editorPreviewMode;
        _skinRuntime.SetEditorMode(editorModeForGameplaySkin);
        _pauseSkinRuntime.SetEditorMode(editorModeForGameplaySkin);
        _resultSkinRuntime.SetEditorMode(editorModeForGameplaySkin);
        _chartEditorInterfaceRuntime.SetEditorMode(_chartEditorMode);
        _skinRuntime.SetEditorPreviewMode(_editorPreviewMode);
        if (_gameplayPaused)
            _pauseSkinRuntime.EnsureLoaded();
        if (_gameplayResultActive)
            _resultSkinRuntime.EnsureLoaded();
        if (_chartEditorMode)
            _chartEditorInterfaceRuntime.EnsureLoaded();

        _activeGaugeType = GameConfig.NormalizeGaugeType(skin.GameConfig.Gauge);
        _projection.ScrollSpeedScale = skin.GameConfig.ScrollSpeedScale;
        if (_statusMessage?.StartsWith("Missing note textures:", StringComparison.OrdinalIgnoreCase) == true ||
            _statusMessage?.StartsWith("Editor playfield config failed:", StringComparison.OrdinalIgnoreCase) == true ||
            _statusMessage?.StartsWith("Gameplay playfield config failed:", StringComparison.OrdinalIgnoreCase) == true)
            _statusMessage = null;
        if (!ReloadGameplayPlayfieldConfig(out var gameplayRenderError))
            _statusMessage = $"Gameplay playfield config failed: {gameplayRenderError}";
        if (!ReloadEditorPlayfieldConfig(out var editorPlayfieldError))
            _statusMessage = $"Editor playfield config failed: {editorPlayfieldError}";

        if (_tempo is not null)
            _projection.SetTempo(_tempo);
        ApplyActiveViewPlayfieldConfig();
        _projection.InvalidateGeometryCaches();
        InvalidateLaneMeshCache();
        _editorHoverCacheValid = false;
        _editorConnectorSplitPreviewCacheValid = false;
        _hitAnimations.Clear();
        _simultaneousCountsCache.Clear();
        _skinDrawCommands = Array.Empty<SkinDrawCommand>();
        _pauseSkinDrawCommands = Array.Empty<SkinDrawCommand>();
        _resultSkinDrawCommands = Array.Empty<SkinDrawCommand>();
        _skinLayerScratch.Clear();
        _skinSpriteScratch.Clear();
        _skinTextPrimitiveScratch.Clear();
        _skinQuad3DScratch.Clear();
        _gameplayRenderTarget?.Dispose();
        _gameplayRenderTarget = null;
        _gameplayRenderTargetPreservesContents = false;
        _editorInactiveBankRenderTarget?.Dispose();
        _editorInactiveBankRenderTarget = null;
        _editorConnectorPreviewRenderTarget?.Dispose();
        _editorConnectorPreviewRenderTarget = null;
        _editorNoteGroupPlacementPreviewRenderTarget?.Dispose();
        _editorNoteGroupPlacementPreviewRenderTarget = null;
        _editorNoteGroupPlacementPreviewCacheValid = false;

        RefreshChartEditorInterfaceLayoutForActiveScript(force: true);
        if (_chart is not null && _tempo is not null)
        {
            _skinRuntime.SetPanelTracks(_chart, _tempo);
            _pauseSkinRuntime.SetPanelTracks(_chart, _tempo);
            _resultSkinRuntime.SetPanelTracks(_chart, _tempo);
            RefreshGameplaySkinSongMetadata();
            if (_gameplayResultActive)
                RefreshResultSongInfo();
        }
        RefreshSkinGameState();
        PrewarmGameplayAnimationFontsIfActive();
        if (_chartEditorMode && _chart is not null && _tempo is not null)
            PrewarmEditorGameplayPreviewSkin();

        var (currentVirtualWidth, currentVirtualHeight) = GetVirtualResolution(
            _graphics.Viewport.Width,
            _graphics.Viewport.Height);
        _lastPlayfieldConfigVirtualWidth = currentVirtualWidth;
        _lastPlayfieldConfigVirtualHeight = currentVirtualHeight;
        _lastSkinScriptVirtualWidth = currentVirtualWidth;
        _lastSkinScriptVirtualHeight = currentVirtualHeight;

        var mainSkinError = _skinRuntime.LastError ?? "none";
        var pauseSkinError = _pauseSkinRuntime.LastError ?? "none";
        var resultSkinError = _resultSkinRuntime.LastError ?? "none";
        var editorSkinError = _chartEditorInterfaceRuntime.LastError ?? "none";
        Program.LogRuntime(
            $"PLAYFIELD_SKIN_SWITCH_DONE skin={skin.SkinName} texturesMissing={_textures.MissingFiles.Count} " +
            $"mainLoaded={_skinRuntime.IsLoaded} pauseLoaded={_pauseSkinRuntime.IsLoaded} " +
            $"resultLoaded={_resultSkinRuntime.IsLoaded} editorLoaded={_chartEditorInterfaceRuntime.IsLoaded} " +
            $"mainError={mainSkinError} pauseError={pauseSkinError} " +
            $"resultError={resultSkinError} editorError={editorSkinError}");
        if (_textures.MissingFiles.Count > 0)
            _statusMessage = $"Missing note textures: {string.Join(", ", _textures.MissingFiles)}";
        return _skinRuntime.LastError is null &&
               _pauseSkinRuntime.LastError is null &&
               _resultSkinRuntime.LastError is null &&
               _chartEditorInterfaceRuntime.LastError is null;
    }

    private void OpenFpkDialog() => OpenFpkRequested?.Invoke();
    private void OpenAresDialog() => OpenAresRequested?.Invoke();
    public void Update(GameTime gameTime)
    {
        // Allows at most one bounded diagnostics-capture step during this update.
        // Reset before input because panel actions can also request a refresh.
        _editorDiagnosticsAdvancedThisUpdate = false;
        _editorDiagnosticsSkipThisUpdate = false;
        // This clock deliberately advances before pause/result early returns. Skin
        // effects and key-release animations must not depend on chart playback time.
        _uiTimeSeconds += Math.Max(0.0, gameTime.ElapsedGameTime.TotalSeconds);
#if TSC_ANDROID
        UpdateAndroidGameplayTouchActions();
#else
        KeybindSettings.UpdateTouchGameplayActions(Array.Empty<string>(), suppressPressEdges: true);
#endif

        // Upload hit-effect textures in small batches while the screen is hidden
        // during startup. The transition readiness check keeps gameplay from
        // becoming visible until the requested animation frames are available.
        _textures.ProcessPendingHitAnimationPreload(maxFrames: 6, budgetMilliseconds: 14.0);
        RefreshChartEditorInterfaceLayoutForActiveScript();
        ApplyLiveGameConfigSettings();

        // Finish the native audio upload as soon as the background decode is
        // ready. Chart-editor transitions call the same method while their
        // loading overlay is still active, so a large SoundEffect/OpenAL upload
        // cannot land on the first visible editor frame.
        CompletePendingAudioLoadIfReady();

        if (_hardGaugeGameOverActive)
        {
            UpdateHardGaugeGameOver(gameTime);
            return;
        }

        if (_gameplayPaused)
        {
            UpdateGameplayPause(gameTime);
            return;
        }

        if (_gameplayResultActive)
        {
            UpdateGameplayResult(gameTime);
            return;
        }

        if (_skinOutroStarted && _skinOutroRemainingSeconds > 0)
        {
            var outroDt = gameTime.ElapsedGameTime.TotalSeconds;
            _skinOutroRemainingSeconds = Math.Max(0, _skinOutroRemainingSeconds - outroDt);
            RefreshSkinGameState();
            _skinRuntime.Update((float)outroDt);
            if (_skinOutroRemainingSeconds <= 0 && _lockMenuPlayMode)
            {
                SaveCompletedScoreIfNeeded();
                OpenGameplayResult();
            }
            return;
        }

        var keyboard = _editorStartupWarmupUpdateActive
            ? default
            : Keyboard.GetState();
        var wasPlaying = _playing;
        var timeBeforeInput = _playSeconds;
        var editorRestartPressed = !_editorStartupWarmupUpdateActive &&
            _chartEditorMode && !EditorTextInputActive &&
            (!_editorPreviewEditorOpen || _editorPreviewPendingChartTickTarget >= 0) &&
            KeybindSettings.IsPressed("editor_restart_preview");
        if (!_editorStartupWarmupUpdateActive)
            HandleInput(keyboard, gameTime);
        // Advance lazy chart diagnostics from the update loop, never while the
        // Lua/C# UI state is being assembled or rendered. One chunk per update
        // keeps the cost bounded even for large charts.
        if (_chartEditorMode && !_editorDiagnosticsSkipThisUpdate)
            RefreshEditorDiagnostics();
        if (_audioLoadFailed && (_playing || _playbackStartPending))
        {
            // A failed asynchronous decode must not silently turn a music-backed
            // chart into a no-audio run. Loading with no music at all remains a
            // valid silent chart; this guard only applies after a real decode error.
            _playing = false;
            _playbackStartPending = false;
            _audioResyncPending = false;
            _audio.Stop();
            _statusMessage = "Music could not be decoded. Reload or reimport the song audio before playing.";
            RefreshSkinGameState();
            _skinRuntime.Update((float)gameTime.ElapsedGameTime.TotalSeconds);
            _previousKeyboard = keyboard;
            return;
        }
        if (_gameplayResultActive || _gameplayResultTransitionPending)
        {
            // A result transition request stops the gameplay update before this
            // frame can advance the chart or process another judgement.
            _previousKeyboard = keyboard;
            return;
        }
        var inputTimeChanged = Math.Abs(_playSeconds - timeBeforeInput) > 0.0000001;
        if (inputTimeChanged)
        {
            // Let skin-owned transient effects reconcile with the new chart
            // position. In particular, hit-long effects must be removed when a
            // backwards seek moves before the judgement that created them, and
            // their hold loop must resume if the seek moves back inside the hold.
            _skinRuntime.OnChartTimeJump(timeBeforeInput, _playSeconds);

            // Capture the actual preview route reached at the old playhead. A
            // manual bank selection is an intentional route override, so seeking
            // must only apply SuperFlick transitions crossed by this seek rather
            // than replaying every authored transition from the chart's start.
            var editorRouteAtSeekStart = _chartEditorMode && !editorRestartPressed
                ? EnsureEditorPreviewGearState().Copy()
                : null;
            var rebuildEditorAutoplayScore = _chartEditorMode && !_gameplayMode && !editorRestartPressed;

            _audioResyncPending = true;
            _autoSoundSeconds = _playSeconds;
            // Autoplay highlights use absolute hold-until times. After a seek,
            // especially backwards, those old times can leave a synthetic key
            // held even though the corresponding event is no longer active.
            ResetLaneHighlightsForTimelineJump();
            ResetGameplayState(preserveEditorPreviewRoute: _chartEditorMode && !editorRestartPressed);
            if (_chartEditorMode && !editorRestartPressed && editorRouteAtSeekStart is not null)
                RebuildEditorPreviewRouteBetweenSeconds(timeBeforeInput, _playSeconds, editorRouteAtSeekStart);

            // An autoplay seek is a timeline jump, not a new scoring attempt. Rebuild
            // the Perfect+ results up to the new playhead so jumping forwards or
            // backwards shows exactly the score autoplay would have reached there.
            // The rebuild preserves the actual preview gear route reached by the seek.
            if (rebuildEditorAutoplayScore)
                RebuildEditorAutoplayResultsToCurrentTime();
        }

        var playbackStartedThisFrame = false;

        // After loading from the main-menu Play flow, keep the non-chart game
        // clock and skin animations advancing while the covered transition
        // exercises the real first gameplay draw. Chart time and audio remain
        // stopped until the skin intro has completed after the handoff.
        if (_playbackStartPending && !_chartEditorMode &&
            (_startupWarmupRemainingSeconds > 0 || !GameplayStartupGraphicsReady))
        {
            if (_startupWarmupRemainingSeconds > 0)
                AdvanceGameplayStartupWarmup(gameTime);
            RefreshSkinGameState();
            _skinRuntime.Update((float)gameTime.ElapsedGameTime.TotalSeconds);
            _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, false, _pauseSelection);
            _previousKeyboard = keyboard;
            return;
        }

        // If audio decoding outlasts the graphics warm-up, keep waiting until the
        // native audio upload is complete. The startup clock begins as soon as
        // this load finishes, without waiting for the transition fade or intro.
        if (_playbackStartPending && (_audio.IsLoading || _textures.PendingHitAnimationFrames > 0))
        {
            if (_textures.PendingHitAnimationFrames > 0 && !_audio.IsLoading)
                _statusMessage = "Preparing gameplay effects...";
            RefreshSkinGameState();
            _skinRuntime.Update((float)gameTime.ElapsedGameTime.TotalSeconds);
            _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, false, _pauseSelection);
            _previousKeyboard = keyboard;
            return;
        }

        // Editor preview can be started before a long song finishes decoding.
        // Keep its chart clock frozen too, rather than allowing silent playback
        // to advance ahead of the audio that will eventually be attached.
        if (_playing && _audio.IsLoading)
        {
            RefreshSkinGameState();
            _skinRuntime.Update((float)gameTime.ElapsedGameTime.TotalSeconds);
            _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, false, _pauseSelection);
            _previousKeyboard = keyboard;
            return;
        }

        if (_playbackStartPending && !_chartEditorMode && _holdGameplayIntroUntilTransitionComplete)
        {
            // The transition is still holding the destination screen. Advance
            // only the game/skin clock; chart time and audio start after the
            // transition and skin intro have completed.
            AdvanceSkinGameClock(gameTime.ElapsedGameTime.TotalSeconds);
            _previousKeyboard = keyboard;
            return;
        }

        if (_playbackStartPending && _chart is not null && !_skinIntroStarted)
        {
            _skinIntroStarted = true;
            _skinRuntime.OnIntroStart();
            _skinIntroRemainingSeconds = _skinRuntime.GetIntroHoldSeconds();
            if (_skinIntroRemainingSeconds > 0)
            {
                // Build the initial intro frame without advancing its timeline.
                // The first visible frame after PREPARING therefore has a truly
                // zero-width center wipe rather than a tiny pre-advanced opening.
                RefreshSkinGameState();
                _skinRuntime.Update(0f);
                _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, false, _pauseSelection);
                _previousKeyboard = keyboard;
                return;
            }
        }
        if (_playbackStartPending && _chart is not null && _skinIntroRemainingSeconds > 0)
        {
            var introDt = gameTime.ElapsedGameTime.TotalSeconds;
            _skinIntroRemainingSeconds = Math.Max(0, _skinIntroRemainingSeconds - introDt);
            RefreshSkinGameState();
            _skinRuntime.Update((float)introDt);
            _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, false, _pauseSelection);
            _previousKeyboard = keyboard;
            return;
        }

        if (_playbackStartPending && _chart is not null && !CanStartEditorChartPlayback())
        {
            _previousKeyboard = keyboard;
            return;
        }

        if (_playbackStartPending && _chart is not null)
        {
            // Transition-driven gameplay may already have been running under
            // the fade and intro. Do not restart its audio source here. Direct
            // starts still begin playback at this point as before.
            if (!_playing)
            {
                _playing = true;
                playbackStartedThisFrame = true;
                _audioResyncPending = true;
                SyncAudio(wasPlaying: false);
            }
            _playbackStartPending = false;
            RefreshSkinGameState();
            _skinRuntime.OnSongStart();
        }

        var dt = (float)gameTime.ElapsedGameTime.TotalSeconds;
#if DEBUG
        _debugLastGameplayDtMs = gameTime.ElapsedGameTime.TotalMilliseconds;
#endif
        var playbackElapsedSeconds = gameTime.ElapsedGameTime.TotalSeconds;
        if (_pendingAudioRecoveryClockCorrectionSeconds > 0)
        {
            // The next elapsed interval includes time spent rebuilding OpenAL in
            // the previous Update. Remove that blocking time from the chart clock
            // so the audio source and chart do not remain offset after recovery.
            var correction = Math.Min(_pendingAudioRecoveryClockCorrectionSeconds, playbackElapsedSeconds);
            playbackElapsedSeconds -= correction;
            _pendingAudioRecoveryClockCorrectionSeconds -= correction;
        }
        var songEndedThisFrame = false;
        if (!wasPlaying && _playing && _chart is not null &&
            !playbackStartedThisFrame && !_playbackStartPending)
        {
            RefreshSkinGameState();
            _skinRuntime.OnSongStart();
        }
        // Advance an already-running transition at the start of the frame. A
        // transition started by a superFlick later in this frame therefore stays at
        // exactly 180 degrees for its first rendered frame.
        UpdateBankSwitchTransitions(dt);

        var playbackSecondsBeforeAdvance = _playSeconds;
        if (_playing && _chart is not null)
        {
            _playSeconds += playbackElapsedSeconds;
            var duration = ActivePlaybackDuration();
            if (_playSeconds >= duration)
            {
                _playSeconds = duration;
                _playing = false;
                songEndedThisFrame = true;
            }
        }

        UpdateEditorMetronome(
            playbackSecondsBeforeAdvance,
            _playSeconds,
            startedThisFrame: playbackStartedThisFrame || (!wasPlaying && _playing),
            timelineJumped: inputTimeChanged);

        if (!_chartEditorMode && !_gameplayMode && _playing && wasPlaying && !inputTimeChanged &&
            _gear is not null && _tempo is not null && _playSeconds > playbackSecondsBeforeAdvance)
        {
            var fromTick = (int)Math.Floor(_tempo.SecondsToTick(playbackSecondsBeforeAdvance));
            var toTick = (int)Math.Floor(_tempo.SecondsToTick(_playSeconds));
            var before = _gear.AtTick(fromTick, true);
            var after = _gear.AtTick(toTick, true);
            TriggerBankSwitchTransitionsForStateChange(before, after, fromTick, toTick);
        }

        if (_gameplayMode)
            ProcessGameplayHits();

        if (_hardGaugeGameOverActive)
        {
            UpdateHardGaugeGameOverVisuals(gameTime);
            _previousKeyboard = keyboard;
            return;
        }

        if ((!_chartEditorMode || _editorPreviewMode) &&
            (_lockMenuPlayMode || _editorPreviewMode) &&
            !_lastPlayableTickReached &&
            _lastPlayableTick >= 0)
        {
            var playableTick = _tempo?.SecondsToTick(_playSeconds) ?? 0.0;
            if (playableTick + 1e-9 >= _lastPlayableTick)
            {
                _lastPlayableTickReached = true;
                RefreshSkinGameState();
                BeginClearAnimationDebugProbe();
                _skinRuntime.OnLastPlayableTick(GetClearType());
            }
        }

        if (!_gameplayMode)
        {
            if ((_playing || wasPlaying) && _playSeconds >= _autoSoundSeconds)
                ProcessAutomaticHitSounds(_autoSoundSeconds, _playSeconds);
            if ((_playing || wasPlaying) && _playSeconds >= _autoJudgementSeconds)
                ProcessAutomaticJudgements(_autoJudgementSeconds, _playSeconds);
        }

        if (_hardGaugeGameOverActive)
        {
            UpdateHardGaugeGameOverVisuals(gameTime);
            _previousKeyboard = keyboard;
            return;
        }

        if (!_playing || !wasPlaying)
            _autoSoundSeconds = _playSeconds;
        else if (_playSeconds >= _autoSoundSeconds)
            _autoSoundSeconds = _playSeconds;
        else
            _autoSoundSeconds = _playSeconds;

        if (!_playing || !wasPlaying)
            _autoJudgementSeconds = _playSeconds;
        else if (_playSeconds >= _autoJudgementSeconds)
            _autoJudgementSeconds = _playSeconds;
        else
            _autoJudgementSeconds = _playSeconds;

        var uiDt = gameTime.ElapsedGameTime.TotalSeconds;
        UpdateHitAnimations(uiDt);
        _judgementUiTimer = Math.Max(0, _judgementUiTimer - uiDt);
        _comboUiTimer = Math.Max(0, _comboUiTimer - uiDt);
        _comboPulseTimer = Math.Max(0, _comboPulseTimer - uiDt);
        _judgementPulseTimer = Math.Max(0, _judgementPulseTimer - uiDt);
        _earlyLateUiTimer = AdvanceUiTimer(_earlyLateUiTimer, uiDt);
        _earlyLatePulseTimer = AdvanceUiTimer(_earlyLatePulseTimer, uiDt);
        _timingOffsetUiTimer = AdvanceUiTimer(_timingOffsetUiTimer, uiDt);
        _timingOffsetPulseTimer = AdvanceUiTimer(_timingOffsetPulseTimer, uiDt);
        for (var i = _hitDeltaSamples.Count - 1; i >= 0; i--)
        {
            var sample = _hitDeltaSamples[i];
            sample.RemainingLifetime = AdvanceUiTimer(sample.RemainingLifetime, uiDt);
            if (sample.RemainingLifetime <= 0)
                _hitDeltaSamples.RemoveAt(i);
        }

        if (songEndedThisFrame)
        {
            RefreshSkinGameState();
            _skinRuntime.OnSongEnd();
            if (_chartEditorMode && _editorPreviewMode)
            {
                // Preview playback is a chart-editor tool, not a completed game.
                // Do not start the skin outro transition when the preview reaches its end.
                _skinOutroStarted = false;
                _skinOutroRemainingSeconds = 0;
            }
            else
            {
                _skinOutroStarted = true;
                _skinRuntime.OnOutroStart();
                _skinOutroRemainingSeconds = _skinRuntime.GetOutroHoldSeconds();
            }
            if (_lockMenuPlayMode)
                SaveCompletedScoreIfNeeded();
            if (_skinOutroRemainingSeconds <= 0 && _lockMenuPlayMode)
                OpenGameplayResult();
        }

        if (_gameplayResultTransitionPending)
        {
            _previousKeyboard = keyboard;
            return;
        }

        SyncAudio(wasPlaying);
        _previousKeyboard = keyboard;

        var viewport = _graphics.Viewport;
        var (virtualWidth, virtualHeight) = GetVirtualResolution(viewport.Width, viewport.Height);
        RefreshPlayfieldConfigForViewportIfNeeded(virtualWidth, virtualHeight);
        _projection.Resize(virtualWidth, virtualHeight);
        _projection.Compact = _compact;
        RefreshSkinGameState();
        _skinRuntime.Update((float)uiDt);
        _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, false, _pauseSelection);
    }
    private void CompletePendingAudioLoadIfReady()
    {
        if (!_audio.IsDecodeCompletionReady)
            return;

        bool audioLoadCompleted;
        Exception? audioLoadError;
        using (new LoadTimingScope("opus_native_audio_prepare"))
        {
            audioLoadCompleted = _audio.TryCompletePendingLoad(
                retainPcmForSeeking: !_lockMenuPlayMode,
                out audioLoadError);
        }

        if (audioLoadCompleted && audioLoadError is not null)
        {
            _audioLoadFailed = true;
            _playing = false;
            _playbackStartPending = false;
            _audioResyncPending = false;
            _audioStartedForCurrentRun = false;
            _audio.Stop();
            _statusMessage = $"Music could not be decoded: {audioLoadError.Message}";
            Program.LogRuntime($"AUDIO_DECODE_BACKGROUND_FAILED {audioLoadError}");
            NotifyEditorSourceAudioPreparationFailed(audioLoadError);
        }
        else if (audioLoadCompleted && _audio.IsLoaded)
        {
            NotifyEditorSourceAudioPrepared();
        }
    }

    /// <summary>
    /// Completes the background decode and native audio-device upload while the
    /// chart editor loading transition is still covering the screen. Returns
    /// false while Opus decoding is still running, allowing the transition to
    /// keep drawing its loading state without blocking the game thread.
    /// </summary>
    internal bool TryPrepareAudioForEditorActivation()
    {
        CompletePendingAudioLoadIfReady();
        return !_audio.IsLoading;
    }

    internal bool IsAudioDecodePending => _audio.IsLoading;
    internal bool IsAudioReadyForEditorActivation => !_audio.IsLoading && _audio.IsLoaded;
    internal bool IsAudioLoadFailed => _audioLoadFailed;

    private bool IsEditorChartPlaybackBlocked => _chartEditorMode &&
        (_audio.IsLoading || (_audioLoadFailed && _loadedMusicBytes is { Length: > 0 }));

    private void EnsureEditorScoreModelCurrent()
    {
        if (_scoreModelDirty && _chart is not null)
            BuildScoreModel();
    }

    private bool CanStartEditorChartPlayback()
    {
        if (!_chartEditorMode)
            return true;

        if (_audio.IsLoading)
        {
            _statusMessage = "Music is still being prepared. Playback will be available shortly.";
            return false;
        }

        if (_textures.PendingHitAnimationFrames > 0)
        {
            _statusMessage = "Gameplay effects are still being prepared. Playback will be available shortly.";
            return false;
        }

        if (_audioLoadFailed && _loadedMusicBytes is { Length: > 0 })
        {
            _statusMessage = "Music could not be prepared. Re-import the song audio before playing.";
            return false;
        }

        EnsureEditorScoreModelCurrent();
        return true;
    }

    private void TryToggleEditorChartPlayback()
    {
        if (!_playing && !CanStartEditorChartPlayback())
            return;

        _playing = !_playing;
        _statusMessage = _playing ? "Preview playing." : "Preview paused.";
    }

    private void NotifyEditorSourceAudioPrepared()
    {
        if (_chartEditorMode)
            OnEditorSourceAudioPrepared();
    }

    private void NotifyEditorSourceAudioPreparationFailed(Exception error)
    {
        if (_chartEditorMode)
            OnEditorSourceAudioPreparationFailed(error);
    }

    private void ApplyLiveGameConfigSettings()
    {
        ApplyEditorMusicPlaybackVolume();
        _skin.GameConfig.Gauge = GameConfig.NormalizeGaugeType(_skin.GameConfig.Gauge);
        _skin.GameConfig.ScrollMode = GameConfig.NormalizeScrollMode(_skin.GameConfig.ScrollMode);
        SyncEditorConstantScrollMode();
        _projection.ScrollSpeedScale = Math.Clamp(
            _skin.GameConfig.ScrollSpeedScale,
            (float)_pauseScrollSpeedMin,
            (float)_pauseScrollSpeedMax);

        var requestedGauge = _skin.GameConfig.Gauge;
        if (string.Equals(requestedGauge, _activeGaugeType, StringComparison.OrdinalIgnoreCase))
            return;

        _activeGaugeType = requestedGauge;
        ResetGaugeValuesOnly();
    }

    private int CalculateLastPlayableTick(bool respectPlayTick = true)
    {
        if (_chart is null)
            return -1;

        var lastPlayableTick = -1;
        var authoredEndTick = respectPlayTick && _chart.PlayTick > 0 ? _chart.PlayTick : int.MaxValue;

        foreach (var ev in _chart.Events)
        {
            if (!IsRenderableNoteEvent(ev) || ev.Tick > authoredEndTick)
                continue;

            var playableEndTick = ev.Tick;

            if (ev.NoteType is NoteType.SingleLong or NoteType.Vibrato)
            {
                playableEndTick = ev.EndTick;
            }
            else if (ev.NoteType is NoteType.LinkHead or NoteType.LinkTail)
            {
                var root = ev.NoteType == NoteType.LinkHead
                    ? ev
                    : FindLinkRootHead(ev);

                if (root is not null)
                {
                    var chain = BuildHoldChain(root);
                    if (chain.Count > 1)
                    {
                        var terminal = chain[^1];
                        playableEndTick = terminal.Duration > 6
                            ? terminal.EndTick
                            : terminal.Tick;
                    }
                    else if (root.Duration > 6)
                    {
                        playableEndTick = root.EndTick;
                    }
                }
                else if (ev.Duration > 6)
                {
                    playableEndTick = ev.EndTick;
                }
            }

            if (authoredEndTick != int.MaxValue)
                playableEndTick = Math.Min(playableEndTick, authoredEndTick);

            lastPlayableTick = Math.Max(lastPlayableTick, playableEndTick);
        }

        return lastPlayableTick;
    }

    private void RefreshSkinGameState()
    {
        var currentTick = _tempo?.SecondsToTick(_playSeconds) ?? 0.0;
        var bpm = _tempo?.BpmAt(currentTick) ?? 0.0;
        var beat = _chart is null || _chart.TicksPerBeat <= 0
            ? 0.0
            : currentTick / _chart.TicksPerBeat;
        var viewport = _graphics.Viewport;
        var aspect = viewport.Height <= 0 ? 1.0 : viewport.Width / (double)viewport.Height;
        var activeDuration = ActivePlaybackDuration();

        _skinRuntime.UpdateGameState(
            _playSeconds,
            currentTick,
            activeDuration,
            _lastPlayableTick,
            _lastPlayableTickReached,
            beat,
            bpm,
            GetDisplayedScore(),
            GetGrade(),
            _combo,
            _maxCombo,
            _lastJudgement,
            _playing,
            !_gameplayMode,
            aspect,
            GetAccuracyPercent(),
            _easyGauge,
            _hardGauge,
            _perfectPlusCount,
            _perfectCount,
            _goodCount,
            _missCount);
        _pauseSkinRuntime.UpdateGameState(
            _playSeconds,
            currentTick,
            activeDuration,
            _lastPlayableTick,
            _lastPlayableTickReached,
            beat,
            bpm,
            GetDisplayedScore(),
            GetGrade(),
            _combo,
            _maxCombo,
            _lastJudgement,
            _playing,
            !_gameplayMode,
            aspect,
            GetAccuracyPercent(),
            _easyGauge,
            _hardGauge,
            _perfectPlusCount,
            _perfectCount,
            _goodCount,
            _missCount);
        _pauseSkinRuntime.UpdatePauseState(_projection.ScrollSpeedScale, _gameplayPaused, _pauseSelection);
        _resultSkinRuntime.UpdateGameState(
            _playSeconds,
            currentTick,
            activeDuration,
            _lastPlayableTick,
            _lastPlayableTickReached,
            beat,
            bpm,
            GetDisplayedScore(),
            GetGrade(),
            _combo,
            _maxCombo,
            _lastJudgement,
            _playing,
            !_gameplayMode,
            aspect,
            GetAccuracyPercent(),
            _easyGauge,
            _hardGauge,
            _perfectPlusCount,
            _perfectCount,
            _goodCount,
            _missCount);

        var continueKeybind = KeybindSettings.FormatAction("gameplay_result_continue");
        var retryKeybind = KeybindSettings.FormatAction("gameplay_result_retry");
        _skinRuntime.SetResultKeybindHints(continueKeybind, retryKeybind);
        _pauseSkinRuntime.SetResultKeybindHints(continueKeybind, retryKeybind);
        _resultSkinRuntime.SetResultKeybindHints(continueKeybind, retryKeybind);
    }

    /// <summary>Pre-decodes song and temporary preview audio before an OpenAL reset.</summary>
    internal bool PrepareAudioForDeviceReset()
    {
        if (!_audio.PrepareForAudioSystemReset())
            return false;
        return _editorPreviewSelectionPlayer?.PrepareForAudioSystemReset() ?? true;
    }

    /// <summary>Releases song and temporary preview audio before the OpenAL context is destroyed.</summary>
    internal void SuspendAudioForDeviceReset()
    {
        if (_editorPreviewSelectionPlaying)
        {
            _editorPreviewPlayheadSeconds = GetEditorPreviewPlayheadSeconds();
            _editorPreviewSelectionPlaybackTimestamp = 0;
        }
        _audio.SuspendForAudioSystemReset();
        _editorPreviewSelectionPlayer?.SuspendForAudioSystemReset();
    }

    /// <summary>Rebuilds song and temporary preview audio after the OpenAL context is recreated.</summary>
    internal void RestoreAudioAfterDeviceReset()
    {
        _audio.RecreateAfterAudioSystemReset();
        var previewPlayer = _editorPreviewSelectionPlayer;
        if (previewPlayer is null)
            return;

        previewPlayer.RecreateAfterAudioSystemReset();
        var localSeconds = Math.Max(0, _editorPreviewPlayheadSeconds - _editorPreviewPlaybackBufferStartSeconds);
        previewPlayer.SeekToSeconds(localSeconds, play: _editorPreviewSelectionPlaying);
        _editorPreviewSelectionPlaybackTimestamp = _editorPreviewSelectionPlaying ? Stopwatch.GetTimestamp() : 0;
    }

    private void SyncAudio(bool wasPlaying)
    {
        // A full MonoGame/OpenAL context restart has completed. Recreate the song
        // source once more so its position can be restored to the live chart clock,
        // then let the normal sync path resume playback on this game thread.
        var recoveryGeneration = OpenALAudioDeviceRecovery.RecoveryGeneration;
        if (recoveryGeneration != _lastAudioRecoveryGeneration)
        {
            _lastAudioRecoveryGeneration = recoveryGeneration;
            var recoveryMs = OpenALAudioDeviceRecovery.LastSuccessfulRecoveryDurationMs;
            if (recoveryMs > 0)
            {
                _pendingAudioRecoveryClockCorrectionSeconds += recoveryMs / 1000.0;
                TSC.Program.LogRuntime(
                    $"AUDIO_CHART_CLOCK_CORRECTION queued_seconds={recoveryMs / 1000.0:F3} pending_seconds={_pendingAudioRecoveryClockCorrectionSeconds:F3}");
            }
            if (_audio.IsLoaded)
            {
                try
                {
                    var audioStartSeconds = _chart is not null && _tempo is not null
                        ? _tempo.TickToSeconds(_chart.AudioOriginTick)
                        : 0.0;
                    var audioSeconds = _playSeconds - audioStartSeconds;
                    var shouldPlay = _playing && _chart is not null && _tempo is not null &&
                        audioSeconds >= 0 && audioSeconds < _audio.DurationSeconds;
                    var offsetRestored = _audio.RecreateInstanceAfterDeviceRecovery(audioSeconds, shouldPlay);
                    _audioResyncPending = true;
                    Volatile.Write(ref _nextUnexpectedAudioResyncAt, 0);
                    TSC.Program.LogRuntime(
                        $"AUDIO_PLAYBACK_INSTANCE_RECREATED generation={recoveryGeneration} playing={_playing} should_play={shouldPlay} audio_seconds={audioSeconds:F3} pcm_retained={_audio.PcmBytes > 0} offset_restored={offsetRestored}");
                }
                catch (Exception ex)
                {
                    TSC.Program.LogRuntime($"AUDIO_PLAYBACK_INSTANCE_RECREATE_FAILED generation={recoveryGeneration} {ex}");
                }
            }
        }

        if (_chart is null || _tempo is null || !_audio.IsLoaded)
            return;

        var audioStartChartSeconds = _tempo.TickToSeconds(_chart.AudioOriginTick);

        if (!_playing)
        {
            if (wasPlaying)
                _audio.Pause();
            return;
        }

        // Do not issue Play() calls against a device while the background
        // monitor is reopening/resetting it. On a disconnected OpenAL device,
        // SoundEffectInstance can report Stopped immediately, and attempting to
        // restart it every frame causes a large CPU/audio hitch.
        if (OpenALAudioDeviceRecovery.IsRecoveryPending)
            return;

        var audioTime = _playSeconds - audioStartChartSeconds;
        var audioShouldBePlaying = audioTime >= 0 && audioTime < _audio.DurationSeconds;
        var stoppedUnexpectedly = !_audio.IsPlaying && audioShouldBePlaying;
        if (!_audioResyncPending && wasPlaying && !stoppedUnexpectedly)
            return;

        // If the device changes faster than the monitor can react, rate-limit
        // fallback resync attempts. Explicit seeks/startup resyncs still happen
        // immediately; only unexpected source stops are throttled.
        if (stoppedUnexpectedly && wasPlaying && !_audioResyncPending)
        {
            var now = Environment.TickCount64;
            if (now < Volatile.Read(ref _nextUnexpectedAudioResyncAt))
                return;
            Volatile.Write(ref _nextUnexpectedAudioResyncAt, now + 750);
        }

        _audio.SyncToChartTime(_playSeconds, audioStartChartSeconds);
        _audioResyncPending = false;

        // A non-negative audio time means the prepared audio instance was
        // actually allowed to start. Remember this separately from _playing:
        // the chart may be running before this point when the audio origin is
        // delayed into the chart.
        if (audioShouldBePlaying)
            _audioStartedForCurrentRun = true;
        if (_audio.IsPlaying)
            Volatile.Write(ref _nextUnexpectedAudioResyncAt, 0);
    }
    // Clears transient in-flight gameplay state. This is safe for operations
    // such as seeking because it does not erase the accumulated score, gauge,
    // or accuracy results.
    private void ResetGameplayTransientState(bool preserveEditorPreviewRoute = false)
    {
        _hitEvents.Clear();
        _hitAnimations.Clear();
        _missedEvents.Clear();
        _gameplaySeenActiveEvents.Clear();
        _gameplayIgnoredEvents.Clear();
        _resolvedSuperFlicks.Clear();
        _neoClassicSuperFlickWarningExpiry.Clear();
        _neoClassicSuperFlickWarningExpiredScratch.Clear();
        _pendingSuperFlickStateChanges.Clear();
        _gameplayConsumedPressedKeys.Clear();
        _gameplayLaneInputEdges.Clear();
        ResetBankSwitchTransitions();
        _holdStates.Clear();
        _lastJudgement = string.Empty;
        _lastJudgementColor = Text;
        _judgementUiTimer = 0;
        _comboUiTimer = 0;
        _comboPulseTimer = 0;
        _judgementPulseTimer = 0;
        _earlyLateUiTimer = 0;
        _earlyLatePulseTimer = 0;
        _timingOffsetUiTimer = 0;
        _timingOffsetPulseTimer = 0;
        _lastTimingOffsetMs = 0;
        _hasTimingOffset = false;
        _hitDeltaSamples.Clear();
        _autoJudgementSeconds = _playSeconds;
        if (_chartEditorMode && !preserveEditorPreviewRoute)
        {
            _editorPreviewGearState = CreateEditorPreviewInitialState();
            _gameplayState = _editorPreviewGearState.Copy();
            SyncEditorPreviewBankIndicators(_editorPreviewGearState);
            ResetEditorTimelineRouteHistory(_editorPreviewGearState);
        }
        else if (!_chartEditorMode)
        {
            _editorPreviewGearState = null;
            _gameplayState = _gear?.Initial ?? new GearState();
        }
    }

    private void ResetJudgementCounts()
    {
        _perfectPlusCount = 0;
        _perfectCount = 0;
        _goodCount = 0;
        _missCount = 0;
    }

    // Clears accumulated gameplay results for a true restart. Precomputed
    // chart checkpoint counts remain intact so gauge recovery and live accuracy
    // continue to work after Retry.
    private void ResetGameplayResults()
    {
        _combo = 0;
        _maxCombo = 0;
        ResetJudgementCounts();
        _scoredEntryIds.Clear();
        _scoreBasePoints = 0;
        _scorePerfectPlusBonus = 0;
        ResetGaugeValuesOnly();
        ResetAccuracy();
    }

    // Full gameplay reset retained for explicit debug/restart operations that
    // intentionally need both transient and accumulated state cleared. Pause
    // open/close never calls this.
    private void ResetGameplayState(bool preserveEditorPreviewRoute = false)
    {
        ResetGameplayTransientState(preserveEditorPreviewRoute);
        ResetGameplayResults();
    }
    private static string TimingDirectionText(double offsetMs)
    {
        if (offsetMs < -0.01)
            return "EARLY";
        if (offsetMs > 0.01)
            return "LATE";
        return string.Empty;
    }
    private static string FormatTimingOffset(double offsetMs)
        => $"{(offsetMs >= 0 ? "+" : string.Empty)}{offsetMs:0.0}ms";
    private void DrawTextUiElement(
        string text, SkinUIElementConfig config, Color color, double remainingLifetime, double remainingPulse)
    {
        if (string.IsNullOrEmpty(text) || remainingLifetime <= 0)
            return;

        var viewportWidth = _graphics.Viewport.Width;
        var viewportHeight = _graphics.Viewport.Height;
        var pixelScale = GetUiPixelScale(config);
        var position = ResolveUiPositionForElement(config, viewportWidth, viewportHeight, pixelScale);
        var anchor = ParseAnchor(config.Anchor);
        text = FontSafeText(_font, text);
        var measured = UnicodeTextRenderer.MeasureString(_font, text);
        if (measured.X <= 0f || measured.Y <= 0f)
            return;

        var sizeX = ResolveUiAxis(config.Size, 0, viewportWidth, pixelScale,
            token => ResolveUiReferenceForElement(token, "text", config, 0));
        var sizeY = ResolveUiAxis(config.Size, 1, viewportHeight, pixelScale,
            token => ResolveUiReferenceForElement(token, "text", config, 1));
        var textScale = 1f;
        if (sizeY > 0f)
            textScale = sizeY / measured.Y;
        else if (sizeX > 0f)
            textScale = sizeX / measured.X;
        textScale = Math.Max(0.01f, textScale);

        var pulseScale = UiPulseMultiplier(config.PulseSize, config.PulseFadeOutDuration, remainingPulse, null);
        var alpha = UiDisappearOpacity(config, remainingLifetime, remainingPulse);
        var baseTopLeft = position - new Vector2(anchor.X * measured.X * textScale, anchor.Y * measured.Y * textScale);
        var pulseSize = new Vector2(measured.X, measured.Y) * textScale;
        var pulsePivot = baseTopLeft + ParseAnchor(config.PulseAnchor) * pulseSize;
        var center = pulsePivot + (baseTopLeft + pulseSize * 0.5f - pulsePivot) * pulseScale;
        var origin = measured * 0.5f;
        UnicodeTextRenderer.DrawString(_spriteBatch, _font, FontSafeText(_font, text), center, color * alpha, 0f, origin,
            textScale * pulseScale, SpriteEffects.None, 0f);
    }
    private Vector2 ResolveUiPositionForElement(
        SkinUIElementConfig config, int viewportWidth, int viewportHeight, float pixelsPerReferencePixel)
    {
        var x = ResolveUiAxis(config.Position, 0, viewportWidth, pixelsPerReferencePixel,
            token => ResolveUiReferenceForElement(token, "text", config, 0));
        var yFromBottom = ResolveUiAxis(config.Position, 1, viewportHeight, pixelsPerReferencePixel,
            token => ResolveUiReferenceForElement(token, "text", config, 1));
        return new Vector2(x, viewportHeight - yFromBottom);
    }
    private float? ResolveUiReferenceForElement(string token, string currentElement, SkinUIElementConfig config, int axis)
    {
        token = token.Trim();
        var lower = token.ToLowerInvariant();
        var dot = lower.IndexOf('.');
        if (dot < 0)
            return null;

        var element = lower[..dot];
        var remainder = lower[(dot + 1)..];
        if (element is not ("combo" or "judgement"))
            return null;

        var sourceConfig = element == "combo"
            ? (SkinUIElementConfig)_skin.UIConfig.Combo
            : _skin.UIConfig.Judgement;
        if (remainder is "position")
            return ResolveUiAxis(sourceConfig.Position, axis,
                axis == 0 ? _graphics.Viewport.Width : _graphics.Viewport.Height,
                GetUiPixelScale(sourceConfig), null);
        if (remainder is "size")
            return ResolveReferenceSize(sourceConfig, element, axis, element == "combo" ? GetCurrentComboTextures() : null);
        return null;
    }
    private void DrawCircleOutline(SpriteBatch batch, Vector2 center, float radius, float width, Color color)
    {
        // Reuse the precomputed unit circle and one instance scratch buffer. The
        // old version allocated an array and evaluated 33 sin/cos pairs for every
        // hover/selection marker on every frame.
        for (var i = 0; i < EditorHoverOutlineSegments; i++)
            _editorHoverOutlinePoints[i] = center + EditorHoverOutlineUnitCircle[i] * radius;
        _editorHoverOutlinePoints[EditorHoverOutlineSegments] = _editorHoverOutlinePoints[0];
        DrawPolyline(batch, _editorHoverOutlinePoints, width, color);
    }
#if DEBUG
    private (double ManagedUsedMb, double GcHeapMb, double GcCommittedMb, double GcFragmentedMb,
        double LohMb, double ProcessCommitMb, double WorkingSetMb, double NonGcCommittedMb) GetMemoryDebug()
    {
        const double bytesToMb = 1.0 / (1024.0 * 1024.0);

        var managedUsedBytes = GC.GetTotalMemory(forceFullCollection: false);
        var gcInfo = GC.GetGCMemoryInfo();
        var gcCommittedBytes = Math.Max(0L, gcInfo.TotalCommittedBytes);
        var generations = gcInfo.GenerationInfo;
        // Generation 3 is the Large Object Heap. SizeAfterBytes is the most
        // recent collection snapshot, not a live walk of every LOH segment.
        var lohBytes = generations.Length > 3
            ? Math.Max(0L, generations[3].SizeAfterBytes)
            : 0L;

        _debugProcess.Refresh();
        var processCommitBytes = Math.Max(0L, _debugProcess.PrivateMemorySize64);
        var workingSetBytes = Math.Max(0L, _debugProcess.WorkingSet64);
        // This is an estimate of committed process memory not accounted for by
        // the GC's committed heap; it includes native allocations and runtime data.
        var nonGcCommittedBytes = Math.Max(0L, processCommitBytes - gcCommittedBytes);

        return (
            managedUsedBytes * bytesToMb,
            Math.Max(0L, gcInfo.HeapSizeBytes) * bytesToMb,
            gcCommittedBytes * bytesToMb,
            Math.Max(0L, gcInfo.FragmentedBytes) * bytesToMb,
            lohBytes * bytesToMb,
            processCommitBytes * bytesToMb,
            workingSetBytes * bytesToMb,
            nonGcCommittedBytes * bytesToMb);
    }
#endif

    public void Dispose()
    {
        _editorOriginalMusicSourceBytes = null;
        _editorOriginalMusicOpusBytes = null;
        StopEditorLanTest();
        StopEditorPreviewPlayback();
        CloseEditorVisualizerSettings();
        DisposeEditorPreviewSelectionPlayer();
        ReleaseTstsWorkingDirectory();
        _audio.Dispose();
        _hitSounds.Dispose();
        _editorMetronomeSound?.Dispose();
        _editorMetronomeSound = null;
        _pixel.Dispose();
        _circle.Dispose();
        _spriteBatch.Dispose();
        _skinUiScissorRasterizerState.Dispose();
        _primitiveEffect.Dispose();
        _textureEffect.Dispose();
        _textures.Dispose();
        _editorAlbumArtworkCache.Dispose();
        _editorAlbumBigArtworkCache.Dispose();
        _gameplayRenderTarget?.Dispose();
        _editorInactiveBankRenderTarget?.Dispose();
        _editorConnectorPreviewRenderTarget?.Dispose();
        _editorNoteGroupPlacementPreviewRenderTarget?.Dispose();
        _skinRuntime.Dispose();
        _pauseSkinRuntime.Dispose();
        _resultSkinRuntime.Dispose();
        _chartEditorInterfaceRuntime.Dispose();
        foreach (var temporaryVideoPath in _songBackgroundVideoTemporaryPaths.ToArray())
        {
            try { if (File.Exists(temporaryVideoPath)) File.Delete(temporaryVideoPath); } catch { }
        }
        _songBackgroundVideoTemporaryPaths.Clear();
#if DEBUG
        _debugProcess.Dispose();
#endif
    }
    private static Texture2D CreateCircleTexture(GraphicsDevice device, int size)
    {
        var texture = NativeResourceDiagnostics.TrackTexture(new Texture2D(device, size, size), NativeResourceCategory.Gameplay);
        var pixels = new Color[size * size];
        var center = (size - 1) * 0.5f;
        var radius = center;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x - center;
                var dy = y - center;
                var d = MathF.Sqrt(dx * dx + dy * dy);
                pixels[y * size + x] = d <= radius ? Color.White : Color.Transparent;
            }
        }
        texture.SetData(pixels);
        return texture;
    }
}
