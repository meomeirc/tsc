using System.Text.RegularExpressions;
using System.Text;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using TSC.Rendering;
using TSC.Ares;
using TSC.Input;
using TSC.UI;
using TSC.Updater;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Keys = Microsoft.Xna.Framework.Input.Keys;
using Color = Microsoft.Xna.Framework.Color;
using Point = Microsoft.Xna.Framework.Point;
using Rectangle = Microsoft.Xna.Framework.Rectangle;

namespace TSC;

public sealed class Game1 : Game
{
    private static Game1? _currentInstance;

    private const uint WmClose = 0x0010;
    private static readonly UIntPtr WindowCloseSubclassId = new UIntPtr(0x545343u); // "TSC"

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WindowSubclassProc(
        IntPtr hWnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr referenceData);

    private enum StartupScreen
    {
        Menu,
        Info,
        SettingsMenu,
        ChartEditorSource,
        ChartEditorNewChart,
        ChartEditorBundleTemplate,
        ChartEditorDifficulty,
        SongSelect,
        ChartPicker,
        LoadingTextures,
        LoadingFpk,
        LoadingAudio,
        Gameplay,
        GameplayResult
    }



    private readonly GraphicsDeviceManager _graphics;
    private SpriteBatch? _startupSpriteBatch;
    private Texture2D? _startupPixel;
    private SpriteFont? _font;
    private RasterizerState? _infoScrollRasterizerState;
    private Effect? _laneLineEffect;
    private Effect? _skinSparklesEffect;
    private Effect? _skinVideoYuvEffect;
    private Effect? _skinQuad3DEffect;
    private SkinContext? _skin;
    private Playfield? _playfield;
    private SongSelectMenu? _songSelect;
    private SkinRuntime? _transitionRuntime;

    private sealed record EditorExportProgressSnapshot(double Progress, string Stage, string Item);
    private bool _editorExportActive;
    private bool _editorExportShowTransition = true;
    private RenderTarget2D? _quickSaveFrozenFrame;
    private bool _quickSaveFrameCaptureAttempted;
    private Task<Exception?>? _editorExportTask;
    private Action<Playfield>? _editorExportPendingAction;
    private Playfield? _editorExportPendingPlayfield;
    private EditorExportProgressSnapshot? _editorExportProgress;
    private string _editorExportTitle = "EXPORTING";
    private string _editorExportSuccessMessage = "Export completed.";
    private string _editorExportErrorPrefix = "Export failed";
    private string _editorExportErrorDialogTitle = "Chart Export";
    private double _editorExportCompletionRemaining;
    private bool _editorExportCompletionStarted;
    private Exception? _editorExportFailure;
    private Action<Playfield>? _editorExportOnSuccess;
    private Action<Playfield, Exception>? _editorExportOnFailure;
    private SkinRuntime? _mainMenuRuntime;
    private SkinRuntime? _editorMenuRuntime;
    private SkinRuntime? _settingsMenuRuntime;
    private int _mainMenuSelectedIndex;
#if TSC_ANDROID
    private const int MainMenuItemCount = 4;
    private const int MainMenuSettingsIndex = 1;
    private const int MainMenuInfoIndex = 2;
    private const int MainMenuExitIndex = 3;
#else
    private const int MainMenuItemCount = 5;
    private const int MainMenuSettingsIndex = 2;
    private const int MainMenuInfoIndex = 3;
    private const int MainMenuExitIndex = 4;
#endif
    private bool _updatePromptShown;
    private int _updateAvailableFrames;
    private bool _ffmpegStartupPromptChecked;
    private string? _infoMarkdownSource;
    private readonly List<InfoVisualLine> _infoVisualLines = new();
    private int _infoLayoutWidth = -1;
    private double _infoScrollOffset;
    private double _infoTotalContentHeight;
    private float _infoLayoutLineSpacing = -1f;
    private readonly SmoothScrollHandler _infoScroll = new();

    private readonly record struct InfoVisualLine(
        string Text,
        float Scale,
        Color Color,
        bool IsRule,
        bool IsSpacer,
        double Top = 0,
        double Height = 0);
    private string? _settingsEditingKey;
    private string _settingsEditingText = string.Empty;
    private readonly TextInputController _settingsTextEditor = new();
    private bool _settingsKeybindsOpen;
    private string _settingsTab = "general";
    private string? _keybindCaptureAction;
    private string _keybindCaptureSlot = "primary";
    private int[] _keybindPendingScancodes = Array.Empty<int>();
    private double _keybindScroll;
    private readonly SmoothScrollHandler _keybindScrollState = new();
    private bool _keybindCaptureArmed;
    private string _keybindCapturePreview = string.Empty;
    private double _keybindEscapeHoldSeconds;
    private string _keybindCategory = "navigation";
    private string _keybindEditorSubcategory = "file";
    private bool _settingsSkinDropdownOpen;
    private bool _graphicsApiRelaunchConfirmOpen;
    private bool _returnToEditorFromSettings;
    private double _settingsSkinDropdownScroll;
    private readonly SmoothScrollHandler _skinDropdownScrollState = new();
    private double _settingsSkinScroll;
    private readonly SmoothScrollHandler _settingsSkinScrollState = new();
    private IReadOnlyList<string> _availableSettingsSkins = Array.Empty<string>();
    private int _fallbackSettingsSelectedIndex;
#if TSC_ANDROID
    private static readonly string[] FallbackSettingsLabels =
    {
        "Chart scroll speed", "Scroll mode", "Music volume", "Tap volume", "Link volume", "Lane switch volume",
        "Metronome volume", "Frame rate limit", "VSync", "Gauge", "Display mode", "Graphics API", "Skin", "Back"
    };
#else
    private static readonly string[] FallbackSettingsLabels =
    {
        "Chart scroll speed", "Scroll mode", "Music volume", "Tap volume", "Link volume", "Lane switch volume",
        "Metronome volume", "Frame rate limit", "VSync", "Gauge", "Display mode", "Graphics API", "Skin", "Check for updates", "Back"
    };
    private static readonly string[] FallbackSettingsLabelsWithUpdate =
    {
        "Chart scroll speed", "Scroll mode", "Music volume", "Tap volume", "Link volume", "Lane switch volume",
        "Metronome volume", "Frame rate limit", "VSync", "Gauge", "Display mode", "Graphics API", "Skin",
        "Check for updates", "Install update", "Back"
    };
#endif
    private static readonly int[] FallbackFrameRateOptions = { 0, 30, 60, 120, 144, 165, 240, 360, 500, 1000 };

    private static string[] GetFallbackSettingsLabels()
    {
#if TSC_ANDROID
        return FallbackSettingsLabels;
#else
        return UpdateCheckService.UpdateAvailable ? FallbackSettingsLabelsWithUpdate : FallbackSettingsLabels;
#endif
    }

    private enum TransitionPhase
    {
        None,
        Out,
        Hold,
        In
    }

    private enum ChartEditorLoadKind
    {
        None,
        SimpleTsc,
        SimpleAres,
        EmptyChart,
        ZipPicker,
        FpkPicker,
        FpkChart,
        Recovery
    }

    private TransitionPhase _transitionPhase = TransitionPhase.None;
    private StartupScreen _transitionFromScreen = StartupScreen.Menu;
    private StartupScreen _transitionToScreen = StartupScreen.Menu;
    private string _transitionReason = string.Empty;
    private Func<bool>? _transitionTargetLoader;
    private Action? _transitionTargetCommit;
    private bool _transitionTargetStarted;
    private double _transitionElapsed;
    private double _transitionProgress;
    private double _transitionDuration;
    // Transition updates are gated to frames that were actually drawn. With
    // fixed-step updates, ElapsedGameTime can represent the configured update
    // interval rather than the time between those drawn frames (especially when
    // the FPS cap is above the display refresh rate). Use a monotonic clock for
    // transition progress so its duration is independent of the update cap.
    private long _transitionLastClockTimestamp;
    private long _transitionStartedTimestamp;
    private long _transitionTargetLoadStartedTimestamp;
    private bool _transitionLoadPending;
    private bool _transitionTargetReady;
    private bool _transitionFrameDrawnSinceUpdate;
    private string? _transitionError;
    private Playfield.PreparedFpkLoad? _preparedFpk;
    // Editor chart loads use the shared transition.lua loading cycle and keep
    // the currently open chart alive until the replacement has loaded successfully.
    private Playfield? _chartEditorLoadPlayfield;
    private ChartEditorLoadKind _chartEditorLoadKind;
    private int _chartEditorLoadStage;
    private bool _chartEditorLoadReady;
    private bool _chartEditorLoadFailed;
    private bool _chartEditorLoadFinalizationPrepared;
    private double _chartEditorLoadProgress;
    private string _chartEditorLoadStageLabel = "PREPARING EDITOR";
    private string _chartEditorLoadItem = string.Empty;
    private string? _chartEditorLoadError;
    private string? _pendingEditorEmptyDifficulty;
    private string? _pendingEditorEmptyDestinationFolder;
    private string? _chartEditorLoadSourcePath;
    private EditorRecoveryManifest? _pendingEditorRecoveryManifest;
    private string? _pendingFpkPath;
    private string? _pendingChartName;
    private string? _pendingTscPath;
    private string? _pendingAresPath;
    private bool _chartEditorMode;
    private bool _returnToSongSelectAfterEditor;
    private bool _editorExitConfirmOpen;
    private bool _closeApplicationAfterEditorExitConfirmation;
    private int _pendingNativeWindowCloseRequest;
    private const double EditorRecoveryCheckpointIntervalSeconds = 30.0;
    private long _nextEditorRecoveryCheckpointTimestamp;
    private Task<bool>? _editorRecoveryCheckpointTask;
    private long _editorRecoveryCheckpointTaskRevision;
    private long _lastEditorRecoveryCheckpointRevision = -1;
    private string _editorRecoveryCheckpointTaskReason = string.Empty;
    private bool _editorRecoveryCleanStateHandled;
    private bool _editorRecoveryExitCheckpointAttempted;
    private bool _editorRecoveryExplicitExitInProgress;
    private readonly WindowSubclassProc _windowCloseSubclassProc;
    private IntPtr _windowCloseSubclassHandle;
    private bool _chartPickerIsTscFolder;
    private bool _chartPickerLoadsIntoExistingPlayfield;
    private string? _chartPickerTitle;
    private readonly List<string> _chartPickerPaths = new();
    private int _chartEditorSourceIndex;
    private int _chartEditorBundleTemplateIndex;
    private int _chartEditorDifficultyIndex;
    private ChartBundleTemplate _chartEditorBundleTemplate = ChartBundleTemplate.Tsc;
    private string? _chartEditorSongsRoot;
    private string? _chartEditorSelectedPackPath;
    private string? _chartEditorCustomDestinationFolder;
    private readonly TextInputController _chartEditorSongFolderNameEditor = new();
    private string _chartEditorSongFolderName = string.Empty;
    private bool _chartEditorSongFolderNameEditing;
    private bool _chartEditorSongFolderNameDialogOpen;
    private readonly TextInputController _chartEditorNewPackNameEditor = new();
    private string _chartEditorNewPackName = string.Empty;
    private bool _chartEditorNewPackNameEditing;
    private bool _chartEditorNewPackDialogOpen;
    private TextInputController? _mouseSelectingTextInput;
    private Rectangle _mouseSelectingTextBounds;
    private Func<string, float>? _mouseSelectingTextMeasure;
    private Action<string>? _mouseSelectingTextChanged;
    private Func<bool>? _mouseSelectingTextIsActive;
    private int _chartEditorSelectedPackIndex = -1;
    private bool _chartEditorUnsortedConfirmOpen;
    private bool _chartEditorWarningIncludesUnsorted;
    private bool _chartEditorWarningIncludesUnnamed;
    private readonly List<(string Name, string Path, int SongCount)> _chartEditorPacks = new();
    private string? _errorMessage;
    private StartupScreen _startupScreen = StartupScreen.Menu;
    private KeyboardState _previousKeyboard;
    private string _appliedDisplayMode = string.Empty;
    private string _returnFromFullscreenDisplayMode = "windowed";
    private bool _borderlessWindowOversizeActive;
    private int _borderlessLogicalBackBufferWidth;
    private int _borderlessLogicalBackBufferHeight;
    private int _nativeDialogDepth;
    private IntPtr _cachedBackendWindowHandle;
    private IntPtr _cachedWindowsWindowHandle;
    private bool _returnToGameplayAfterLoad;
    private bool _pendingPlayMode;
    private int _chartIndex;
    private readonly List<string> _chartNames = new();
    private int _windowedWidth = 1920;
    private int _windowedHeight = 1080;
    private int _appliedMaxFrameRate = int.MinValue;
    private bool? _appliedVSync;

    public Game1(string? chartArgument)
    {
        _windowCloseSubclassProc = HandleWindowCloseSubclassMessage;
        _currentInstance = this;
        Exiting += HandleGameExiting;
        _ = chartArgument;
        _graphics = new GraphicsDeviceManager(this)
        {
#if !TSC_ANDROID
            // Desktop starts from the project's 16:9 reference window. Android
            // must keep GraphicsDeviceManager's platform default, which is based
            // on Window.ClientBounds (the actual device display dimensions). A
            // fixed 1920x1080 backbuffer leaves a 20:9 phone's extra width unused
            // and anchors all rendered UI to the left of the physical screen.
            PreferredBackBufferWidth = _windowedWidth,
            PreferredBackBufferHeight = _windowedHeight,
#endif
            SynchronizeWithVerticalRetrace = true,
            IsFullScreen = false
        };
        // MonoGame's TitleContainer.OpenStream expects a relative asset path.
        // AppContext.BaseDirectory already points at the selected backend folder
        // in dual-backend installs, so "Content" resolves to that backend's assets.
        Content.RootDirectory = "Content";
        IsMouseVisible = true;
#if !TSC_ANDROID
        Window.AllowUserResizing = true;
        Window.Title = "TSC";
#endif
        UserDataPaths.Initialize();
        KeybindSettings.Initialize(UserDataPaths.KeybindsPath);

#if !TSC_ANDROID && !TSC_NATIVE_BACKEND
        // DesktopGL uses OpenAL, so monitor Windows endpoint loss and rebuild its
        // device/context on the game thread after earphone hot-plugging. The native
        // DesktopVK and WindowsDX12 audio backends do not use this OpenAL recovery path.
        OpenALAudioDeviceRecovery.Start();
#endif
    }

    protected override void Initialize()
    {
        base.Initialize();
#if TSC_ANDROID
        ResetDisplayViewport();
#endif

#if !TSC_ANDROID
        Window.ClientSizeChanged += HandleWindowClientSizeChanged;

        // Windowed mode starts at 80% of the current display in both dimensions.
        // The user can still resize it freely, and the aspect ratio is preserved.
        var initialDisplayBounds = GetCurrentDisplayBounds();
        _windowedWidth = Math.Max(1, (int)Math.Round(initialDisplayBounds.Width * 0.8, MidpointRounding.AwayFromZero));
        _windowedHeight = Math.Max(1, (int)Math.Round(initialDisplayBounds.Height * 0.8, MidpointRounding.AwayFromZero));

        // Read the saved display mode before the first menu frame is shown.
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        ApplyDisplayMode(_skin.GameConfig.DisplayMode, persistConfiguration: false);
        EnsureWindowCloseHook();
#else
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        _appliedDisplayMode = "borderless";
        _skin.GameConfig.DisplayMode = "borderless";
#endif
        // Only published installations offer updates. The updater runs from the same
        // TSC.exe, using a temporary copy so the installed executable can be replaced.
#if TSC_PUBLISH
        UpdateCheckService.Start();
#endif
    }

    protected override void LoadContent()
    {
        _font = Content.Load<SpriteFont>("DefaultFont");
        NativeResourceDiagnostics.TrackTexture(_font.Texture, NativeResourceCategory.Font);
        // Build the glyph atlas at 24pt for cleaner downsampling, but keep every
        // C#-drawn menu/editor label at the original 16pt logical size. Registered
        // fonts default to 1:1 sizing, so explicitly restore the built-in font's scale.
        // The Unicode fallback uses the matching 32px source size and same logical scale.
        UnicodeTextRenderer.RegisterFont(_font, "Arial", 24f * (96f / 72f), logicalScale: 16f / 24f);
        _laneLineEffect = Content.Load<Effect>("LaneLine");
        _skinSparklesEffect = Content.Load<Effect>("SkinSparkles");
        _skinQuad3DEffect = Content.Load<Effect>("SkinQuad3D");
        try
        {
            _skinVideoYuvEffect = Content.Load<Effect>("YuvVideo");
            SkinVideoPlayer.SetSharedYuvSpriteEffect(_skinVideoYuvEffect);
            Program.LogSkin("SKIN_VIDEO_YUV_EFFECT_READY");
        }
        catch (Exception ex)
        {
            // Keep the previous RGBA decoder path available if a platform's
            // content backend cannot compile or load the YUV shader.
            SkinVideoPlayer.SetSharedYuvSpriteEffect(null);
            Program.LogSkin($"SKIN_VIDEO_YUV_EFFECT_UNAVAILABLE error={ex.Message}");
        }
        _startupSpriteBatch = new SpriteBatch(GraphicsDevice);
        _startupPixel = NativeResourceDiagnostics.TrackTexture(new Texture2D(GraphicsDevice, 1, 1), NativeResourceCategory.Core);
        _startupPixel.SetData(new[] { Color.White });
#if !TSC_ANDROID
        // MonoGame's Android GameWindow does not expose the desktop TextInput event.
        // Native soft-keyboard editing will be added after the menu-only milestone.
        Window.TextInput += HandleTextInput;
#endif

        // Transition skins are otherwise initialized lazily by the first screen
        // handoff. Initialize and render the reveal path now, before the first
        // editor load can enter its transition. This keeps first-use Lua/layout/
        // text-renderer work from interfering with the initial fade-in.
        PrewarmTransitionRuntime();

        // An interrupted editor session takes priority over the main menu. Start
        // the normal staged editor-loading transition only after content and the
        // transition runtime are ready. Invalid recovery data is kept on disk so
        // a later build can still inspect or recover it.
        TryBeginEditorRecoveryOnStartup();
    }

    protected override void Update(GameTime gameTime)
    {
#if DEBUG
        FrameLoopDiagnostics.BeginUpdate(gameTime);
#endif
        var updateCompleted = false;
        try
        {
#if DEBUG
            FrameLoopDiagnostics.BeginUpdateCore();
#endif
            try
            {
                UpdateFrameCore(gameTime);
                updateCompleted = true;
            }
            finally
            {
#if DEBUG
                FrameLoopDiagnostics.EndUpdateCore();
#endif
            }
        }
        finally
        {
            // This runs after every update, including frames spent in Settings
            // while the editor remains open. When an update throws, make one
            // immediate best-effort snapshot before the exception escapes.
            try
            {
                if (updateCompleted)
                    UpdateEditorRecoveryCheckpoint();
                else
                    CaptureEditorRecoveryCheckpoint("update_exception", finalAttempt: true);
            }
            catch (Exception ex)
            {
                Program.LogRuntime($"EDITOR_RECOVERY_UPDATE_HOOK_FAILED error={ex}");
            }
#if DEBUG
            FrameLoopDiagnostics.EndUpdate();
#endif
        }
    }

    private void TryBeginEditorRecoveryOnStartup()
    {
#if TSC_ANDROID
        // The first Android build is menu-only. Do not restore an interrupted desktop editor session.
        return;
#else
        var recoveryPath = EditorRecoveryStorage.RecoveryPath;
        if (EditorRecoveryStorage.IsDisarmed)
        {
            // A failed file deletion must not resurrect work the user explicitly
            // discarded. The persistent marker stays until a new checkpoint commits.
            EditorRecoveryStorage.CleanupDisarmedRecoveryArchive();
            Program.LogRuntime("EDITOR_RECOVERY_STARTUP_SKIPPED reason=explicitly_disarmed");
            return;
        }
        if (!File.Exists(recoveryPath))
            return;

        if (!EditorRecoveryStorage.TryReadManifest(recoveryPath, out var manifest) || manifest is null)
        {
            _errorMessage = "An interrupted editor session was found, but its recovery information could not be read. The recovery file was kept.";
            Program.LogRuntime("EDITOR_RECOVERY_STARTUP_REJECTED reason=manifest_unavailable");
            return;
        }

        _pendingEditorRecoveryManifest = manifest;
        _pendingFpkPath = null;
        _pendingChartName = null;
        _pendingTscPath = null;
        _pendingAresPath = null;
        _pendingEditorEmptyDifficulty = null;
        _chartEditorMode = true;
        _pendingPlayMode = false;
        _returnToGameplayAfterLoad = false;
        _chartEditorLoadKind = ChartEditorLoadKind.Recovery;
        _chartEditorLoadSourcePath = recoveryPath;
        _errorMessage = null;
        Program.LogRuntime(
            $"EDITOR_RECOVERY_STARTUP_FOUND activeDifficulty={manifest.ActiveDifficultyCode} " +
            $"source={manifest.SourcePath ?? manifest.BundlePath ?? "<new-chart>"}");
        BeginChartEditorLoadingTransition(StartupScreen.Gameplay, "INTERRUPTED EDITOR SESSION");
#endif
    }

    private void UpdateEditorRecoveryCheckpoint()
    {
        CompleteEditorRecoveryCheckpointTaskIfReady();

        if (_editorRecoveryExplicitExitInProgress)
        {
            if (_playfield?.ChartEditorMode != true)
            {
                _editorRecoveryExplicitExitInProgress = false;
                _editorRecoveryExitCheckpointAttempted = false;
                _nextEditorRecoveryCheckpointTimestamp = 0;
            }
            return;
        }

        // Native close may be accepted during Update. Once its final snapshot is
        // committed, do not start a redundant periodic write in that same frame.
        if (_editorRecoveryExitCheckpointAttempted)
            return;

        if (_playfield is not { ChartEditorMode: true } playfield)
        {
            _nextEditorRecoveryCheckpointTimestamp = 0;
            _editorRecoveryExitCheckpointAttempted = false;
            _editorRecoveryCleanStateHandled = false;
            _lastEditorRecoveryCheckpointRevision = -1;
            return;
        }

        if (!playfield.HasUnsavedEditorChanges)
        {
            // Clear once when the editor becomes clean. Clear also invalidates a
            // worker that has not committed yet, preventing an old snapshot from
            // being recreated after Save.
            if (!_editorRecoveryCleanStateHandled)
            {
                if (EditorRecoveryStorage.Exists || _editorRecoveryCheckpointTask is not null)
                    EditorRecoveryStorage.Clear();
                _editorRecoveryCleanStateHandled = true;
            }
            _nextEditorRecoveryCheckpointTimestamp = 0;
            _lastEditorRecoveryCheckpointRevision = -1;
            return;
        }

        _editorRecoveryCleanStateHandled = false;

        // Only one immutable snapshot is serialized at a time. If the user keeps
        // editing while it writes, the older checkpoint remains valid and the
        // next refreshed copy is taken on the normal 30-second cadence.
        if (_editorRecoveryCheckpointTask is not null)
            return;

        var now = Stopwatch.GetTimestamp();
        if (_lastEditorRecoveryCheckpointRevision == playfield.EditorRecoveryRevision)
        {
            // A dirty chart does not need to be serialized again until it changes.
            // This prevents repeated background work (and GC pressure) while the
            // user simply leaves an unsaved chart open.
            if (_nextEditorRecoveryCheckpointTimestamp == 0 || now >= _nextEditorRecoveryCheckpointTimestamp)
                _nextEditorRecoveryCheckpointTimestamp = now + (long)(Stopwatch.Frequency * EditorRecoveryCheckpointIntervalSeconds);
            return;
        }

        if (_nextEditorRecoveryCheckpointTimestamp == 0)
        {
            _nextEditorRecoveryCheckpointTimestamp = now + (long)(Stopwatch.Frequency * EditorRecoveryCheckpointIntervalSeconds);
            CaptureEditorRecoveryCheckpoint("first_unsaved_change", finalAttempt: false);
            return;
        }

        if (now < _nextEditorRecoveryCheckpointTimestamp)
            return;

        _nextEditorRecoveryCheckpointTimestamp = now + (long)(Stopwatch.Frequency * EditorRecoveryCheckpointIntervalSeconds);
        CaptureEditorRecoveryCheckpoint("periodic", finalAttempt: false);
    }

    private void CompleteEditorRecoveryCheckpointTaskIfReady()
    {
        var task = _editorRecoveryCheckpointTask;
        if (task is null || !task.IsCompleted)
            return;

        _editorRecoveryCheckpointTask = null;
        var succeeded = false;
        try
        {
            succeeded = task.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Program.LogRuntime($"EDITOR_RECOVERY_BACKGROUND_TASK_FAILED reason={_editorRecoveryCheckpointTaskReason} error={ex}");
        }

        if (succeeded)
        {
            _lastEditorRecoveryCheckpointRevision = _editorRecoveryCheckpointTaskRevision;
            Program.LogRuntime($"EDITOR_RECOVERY_BACKGROUND_CAPTURED reason={_editorRecoveryCheckpointTaskReason}");
        }
        else
        {
            Program.LogRuntime($"EDITOR_RECOVERY_BACKGROUND_CAPTURE_SKIPPED reason={_editorRecoveryCheckpointTaskReason}");
        }

        if (_playfield is { ChartEditorMode: true, HasUnsavedEditorChanges: true })
        {
            // Never schedule a new full snapshot 2 seconds after the previous one.
            // If edits happened while it was writing, retain the older checkpoint
            // and take the refreshed snapshot on the regular 30-second cadence.
            // Failed writes get a short retry, but not a rapid retry loop.
            var delaySeconds = succeeded ? EditorRecoveryCheckpointIntervalSeconds : 10.0;
            _nextEditorRecoveryCheckpointTimestamp = Stopwatch.GetTimestamp() +
                (long)(Stopwatch.Frequency * delaySeconds);
        }
    }

    private void CaptureEditorRecoveryCheckpoint(string reason, bool finalAttempt)
    {
        if (_editorRecoveryExplicitExitInProgress)
            return;

        if (_editorRecoveryExitCheckpointAttempted && finalAttempt)
            return;

        if (_playfield is not { ChartEditorMode: true } playfield)
        {
            // A checkpoint may belong to a previous interrupted run. Do not
            // delete it merely because this process is currently on the menu;
            // Stage 3 consumes or clears it during startup recovery handling.
            return;
        }

        if (!playfield.HasUnsavedEditorChanges)
        {
            if (EditorRecoveryStorage.Exists || _editorRecoveryCheckpointTask is not null)
                EditorRecoveryStorage.Clear();
            if (finalAttempt)
                _editorRecoveryExitCheckpointAttempted = true;
            Program.LogRuntime($"EDITOR_RECOVERY_NOT_NEEDED reason={reason} chart_is_clean=true");
            return;
        }

        if (finalAttempt)
        {
            // Invalidate any older asynchronous snapshot before making the final
            // synchronous attempt. The final snapshot is allowed to block during
            // shutdown; normal editing never performs this full export inline.
            EditorRecoveryStorage.InvalidatePendingCommits();
            var saved = playfield.TryCreateEditorRecoveryCheckpoint(out var finalError);
            if (!saved && !string.IsNullOrWhiteSpace(finalError))
                Program.LogRuntime($"EDITOR_RECOVERY_FINAL_CAPTURE_FAILED reason={reason} error={finalError}");
            else if (saved)
                Program.LogRuntime($"EDITOR_RECOVERY_FINAL_CAPTURED reason={reason}");
            _editorRecoveryExitCheckpointAttempted = saved;
            return;
        }

        if (_editorRecoveryCheckpointTask is not null)
            return;

        if (!playfield.TryCaptureEditorRecoveryCheckpointSnapshot(out var snapshot, out var snapshotError) || snapshot is null)
        {
            if (!string.IsNullOrWhiteSpace(snapshotError))
                Program.LogRuntime($"EDITOR_RECOVERY_SNAPSHOT_FAILED reason={reason} error={snapshotError}");
            return;
        }

        var expectedGeneration = EditorRecoveryStorage.Generation;
        _editorRecoveryCheckpointTaskRevision = snapshot.Revision;
        _editorRecoveryCheckpointTaskReason = reason;
        _editorRecoveryCheckpointTask = Task.Factory.StartNew(() =>
        {
            // Recovery serialization is useful background work, but it must not
            // compete equally with the render/update thread for CPU time.
            try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }
            return EditorRecoveryCheckpointWriter.Write(snapshot, expectedGeneration, out _);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private void HandleGameExiting(object? sender, EventArgs e)
    {
        CaptureEditorRecoveryCheckpoint("application_exit", finalAttempt: true);
    }

    internal static void TryCaptureEditorRecoveryForUnhandledException()
    {
        try
        {
            _currentInstance?.CaptureEditorRecoveryCheckpoint("unhandled_exception", finalAttempt: true);
        }
        catch (Exception ex)
        {
            Program.LogRuntime($"EDITOR_RECOVERY_CRASH_HOOK_FAILED error={ex}");
        }
    }

    /// <summary>
    /// Restores the full output viewport after a surface reset or a temporary
    /// render-target pass. Android uses the entire landscape display; the virtual
    /// render resolution derives its width from the actual viewport aspect ratio.
    /// Desktop continues to use its normal full-window viewport.
    /// </summary>
    private void ResetDisplayViewport()
    {
        var presentation = GraphicsDevice.PresentationParameters;
        var backBufferWidth = Math.Max(1, presentation.BackBufferWidth);
        var backBufferHeight = Math.Max(1, presentation.BackBufferHeight);
        var desiredViewport = new Viewport(0, 0, backBufferWidth, backBufferHeight);
        var currentViewport = GraphicsDevice.Viewport;
        if (currentViewport.X != desiredViewport.X || currentViewport.Y != desiredViewport.Y ||
            currentViewport.Width != desiredViewport.Width || currentViewport.Height != desiredViewport.Height)
        {
            GraphicsDevice.Viewport = desiredViewport;
        }
    }

    private void UpdateFrameCore(GameTime gameTime)
    {
#if DEBUG
        var inputAndPlatformStart = FrameLoopDiagnostics.BeginStage();
#endif
        ApplyMaxFrameRateConfig();
        ProcessPendingNativeWindowCloseRequest();
#if TSC_ANDROID
        ResetDisplayViewport();
#endif

        // Device loss is detected by the background monitor, but all SoundEffect
        // disposal/recreation and MonoGame audio-context lifecycle work must run
        // on the game thread. Process it before gameplay/UI can play another sound.
        var recoveryPlayfield = _playfield;
#if !TSC_ANDROID && !TSC_NATIVE_BACKEND
        if (!_editorExportActive)
        {
            Func<bool>? prepareSongAudio = recoveryPlayfield is null ? null : recoveryPlayfield.PrepareAudioForDeviceReset;
            Action? suspendSongAudio = recoveryPlayfield is null ? null : recoveryPlayfield.SuspendAudioForDeviceReset;
            Action? restoreSongAudio = recoveryPlayfield is null ? null : recoveryPlayfield.RestoreAudioAfterDeviceReset;
            OpenALAudioDeviceRecovery.ProcessPendingRecovery(prepareSongAudio, suspendSongAudio, restoreSongAudio);
        }
#endif

        var keyboard = Keyboard.GetState();
        var inputActive = IsWindowInputActive();
#if TSC_ANDROID
        GlobalInput.UpdateTouch(Microsoft.Xna.Framework.Input.Touch.TouchPanel.GetState(), inputActive,
            GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height,
            GraphicsDevice.Viewport.X, GraphicsDevice.Viewport.Y,
            GraphicsDevice.PresentationParameters.BackBufferWidth,
            GraphicsDevice.PresentationParameters.BackBufferHeight);
#else
        GlobalInput.UpdateMouse(Mouse.GetState(), inputActive);
#endif
        PhysicalKeyboard.Update(keyboard, GlobalInput.Mouse, inputActive);
        if (_startupScreen != StartupScreen.Gameplay || _transitionPhase != TransitionPhase.None)
            KeybindSettings.UpdateTouchGameplayActions(Array.Empty<string>(), suppressPressEdges: true);
        KeybindSettings.UpdateRepeat(gameTime.ElapsedGameTime.TotalSeconds);
#if DEBUG
        FrameLoopDiagnostics.EndUpdateStage(FrameLoopDiagnostics.UpdateStage.InputAndPlatform, inputAndPlatformStart);
#endif

        if (_editorExportActive)
        {
            if (_editorExportShowTransition)
                UpdateEditorExportOverlay(gameTime);
            else
                UpdateBackgroundQuickSave();
            _previousKeyboard = inputActive ? keyboard : Keyboard.GetState();
            base.Update(gameTime);
            if (_editorExportShowTransition)
                StartPendingEditorExportTask();
            return;
        }

        if (_transitionPhase != TransitionPhase.None)
        {
#if DEBUG
            var transitionUpdateStart = FrameLoopDiagnostics.BeginStage();
#endif
            var gameplayFadeWasActive =
                _transitionPhase == TransitionPhase.In &&
                _transitionToScreen == StartupScreen.Gameplay &&
                _transitionReason != "chart_editor_load";

            UpdateTransition(gameTime);

            var gameplayFadeIsActive =
                _transitionPhase == TransitionPhase.In &&
                _transitionToScreen == StartupScreen.Gameplay &&
                _transitionReason != "chart_editor_load";

            // Advance the non-chart game clock for the full incoming fade,
            // including the final interval on which the transition completes.
            // Music/chart time and intro callbacks remain stopped until handoff.
            var advanceGameClockUnderFade = gameplayFadeWasActive || gameplayFadeIsActive;
            if (advanceGameClockUnderFade)
                _playfield?.AdvanceGameClockDuringTransition(gameTime);

            // A gameplay destination is prepared underneath the opaque loading
            // transition. Only begin its skin intro after the reveal has finished,
            // on this same update, so the first visible gameplay frame is already
            // the intro's initial state rather than one frame of static cards.
            if (_transitionPhase == TransitionPhase.None &&
                _transitionToScreen == StartupScreen.Gameplay &&
                _startupScreen == StartupScreen.Gameplay &&
                _playfield is not null)
            {
                // Keep the gameplay intro in its transparent prewarm state until
                // the incoming transition has completely disappeared.
                _playfield.ReleaseGameplayIntroTransitionHold();
                // The final fade interval was already applied to the game clock
                // above. Use a zero-delta handoff update so the intro starts on
                // this frame without advancing either clock twice.
                var handoffGameTime = advanceGameClockUnderFade
                    ? new GameTime(gameTime.TotalGameTime, TimeSpan.Zero, gameTime.IsRunningSlowly)
                    : gameTime;
                _playfield.Update(handoffGameTime);
            }

            _previousKeyboard = inputActive ? keyboard : Keyboard.GetState();
            base.Update(gameTime);
#if DEBUG
            FrameLoopDiagnostics.EndUpdateStage(FrameLoopDiagnostics.UpdateStage.Transition, transitionUpdateStart);
#endif
            return;
        }

        if (_editorExitConfirmOpen)
        {
            UpdateEditorExitConfirmation(keyboard, inputActive, gameTime);
            _previousKeyboard = inputActive ? keyboard : Keyboard.GetState();
            base.Update(gameTime);
            return;
        }

        var physicalEscapePressed = PhysicalKeyboard.IsPressed(41);
        var settingsTyping = _startupScreen == StartupScreen.SettingsMenu &&
            (_settingsEditingKey is not null || _keybindCaptureAction is not null);
        var searchTyping = _startupScreen == StartupScreen.SongSelect && _songSelect?.IsSearchActive == true;
        var newChartNameTyping = _startupScreen == StartupScreen.ChartEditorNewChart &&
            (_chartEditorSongFolderNameEditing || _chartEditorNewPackNameEditing);
        var playfieldTextTyping = _startupScreen == StartupScreen.Gameplay && _playfield?.EditorTextInputActive == true;
        var textTyping = TextInputController.HasKeyboardFocus || settingsTyping || searchTyping ||
            newChartNameTyping || playfieldTextTyping;
        var isStartupMenuScreen = _startupScreen is StartupScreen.Menu or StartupScreen.SettingsMenu or
            StartupScreen.ChartEditorSource or StartupScreen.ChartEditorNewChart or StartupScreen.ChartEditorBundleTemplate or
            StartupScreen.ChartEditorDifficulty or StartupScreen.ChartPicker or StartupScreen.SongSelect or
            StartupScreen.Gameplay or StartupScreen.GameplayResult;
        // Escape remains a text-edit cancel key, but ordinary menu/gameplay Back
        // navigation is controlled by the configurable scancode binding.
        var physicalEscapeForExternalTextField = physicalEscapePressed &&
            (_settingsEditingKey is not null || searchTyping || newChartNameTyping ||
             (_startupScreen == StartupScreen.SettingsMenu && _graphicsApiRelaunchConfirmOpen));
        var chartEditorOwnsBack = _startupScreen == StartupScreen.Gameplay &&
            _playfield?.ChartEditorMode == true;
        // The chart editor handles its own Back binding. Do not intercept it here:
        // menu_back can share a key with editor_delete, and the delete action must
        // reach the editor before any global screen navigation.
        var resultActionPressed = (_startupScreen is StartupScreen.Gameplay or StartupScreen.GameplayResult) &&
            _playfield?.HandlesResultActionInput == true &&
            (KeybindSettings.IsPressed("gameplay_result_continue") || KeybindSettings.IsPressed("gameplay_result_retry"));
        var configurableBackPressed = isStartupMenuScreen && !chartEditorOwnsBack &&
            !textTyping && !resultActionPressed && KeybindSettings.IsPressed("menu_back");
        if (inputActive && (physicalEscapeForExternalTextField || configurableBackPressed))
        {
            if (_startupScreen == StartupScreen.SettingsMenu)
            {
                if (_graphicsApiRelaunchConfirmOpen)
                {
                    CancelGraphicsApiRelaunch();
                }
                else if (_keybindCaptureAction is not null)
                {
                    ResetKeybindCapture();
                }
                else if (_settingsEditingKey is not null)
                {
                    _settingsTextEditor.Cancel();
                    _settingsEditingKey = null;
                    _settingsEditingText = string.Empty;
                    ClearTextInputMouseSelection(_settingsTextEditor);
                }
                else if (_settingsKeybindsOpen)
                {
                    _settingsKeybindsOpen = false;
                    _keybindScrollState.Reset();
                    _keybindScroll = 0;
                }
                else
                {
                    ReturnToMainMenuFromSettings();
                }
            }
            else if (_startupScreen == StartupScreen.SongSelect)
            {
                if (_songSelect?.HandleEscape() == true)
                {
                    _previousKeyboard = keyboard;
                    base.Update(gameTime);
                    return;
                }

                CloseSongSelect();
            }
            else if (_startupScreen == StartupScreen.ChartPicker)
            {
                CancelPicker();
            }
            else if (_startupScreen == StartupScreen.ChartEditorSource)
            {
                if (_returnToSongSelectAfterEditor)
                {
                    _errorMessage = null;
                    _returnToSongSelectAfterEditor = false;
                    _chartEditorMode = false;
                    BeginReturnToSongSelectTransition();
                }
                else
                {
                    _errorMessage = null;
                    _chartEditorMode = false;
                    _startupScreen = StartupScreen.Menu;
                }
            }
            else if (_startupScreen == StartupScreen.ChartEditorNewChart)
            {
                if (_chartEditorNewPackDialogOpen)
                    CancelNewPackDialog();
                else if (_chartEditorUnsortedConfirmOpen)
                    CancelUnsortedChartConfirmation();
                else if (_chartEditorSongFolderNameDialogOpen)
                    CancelNewChartSongFolderNameDialog();
                else if (_chartEditorSongFolderNameEditing)
                    CancelNewChartFolderNameEdit();
                else
                {
                    _errorMessage = null;
                    _startupScreen = StartupScreen.ChartEditorSource;
                }
            }
            else if (_startupScreen == StartupScreen.ChartEditorBundleTemplate)
            {
                _startupScreen = StartupScreen.ChartEditorNewChart;
                _errorMessage = null;
            }
            else if (_startupScreen == StartupScreen.ChartEditorDifficulty)
            {
                _startupScreen = StartupScreen.ChartEditorBundleTemplate;
                _errorMessage = null;
            }
            else if ((_startupScreen == StartupScreen.Gameplay || _startupScreen == StartupScreen.GameplayResult) && _playfield is not null)
            {
                if (_playfield.MainMenuPlayMode)
                    _playfield.ToggleGameplayPause();
                else
                    Exit();
            }
            else
            {
                Exit();
            }
            _previousKeyboard = keyboard;
            base.Update(gameTime);
            return;
        }

        if (inputActive && !textTyping && keyboard.IsKeyDown(Keys.F11) && !_previousKeyboard.IsKeyDown(Keys.F11))
        {
#if DEBUG
            // In Debug gameplay, F11 belongs to the auxiliary-track diagnostic.
            // Keep Shift+F11 as the window-mode shortcut while the Playfield owns
            // the unmodified F11 key. Other screens keep the normal F11 behavior.
            var shiftDown = keyboard.IsKeyDown(Keys.LeftShift) || keyboard.IsKeyDown(Keys.RightShift);
            if (_startupScreen != StartupScreen.Gameplay || shiftDown)
                ToggleWindowMode();
#else
            ToggleWindowMode();
#endif
        }

        if (_startupScreen == StartupScreen.Gameplay)
        {
#if DEBUG
            var gameplayUpdateStart = FrameLoopDiagnostics.BeginStage();
#endif
            _playfield?.Update(gameTime);
#if DEBUG
            FrameLoopDiagnostics.EndUpdateStage(FrameLoopDiagnostics.UpdateStage.Gameplay, gameplayUpdateStart);
#endif
            if (_startupScreen != StartupScreen.Gameplay)
            {
                // The editor may open Settings directly while its Playfield is updated.
                // Keep the chart and avoid interpreting this frame as a gameplay transition.
            }
            else if (_playfield?.ConsumeGameplayRetryTransitionRequest() == true)
            {
                BeginGameplayRetryTransition(StartupScreen.Gameplay);
            }
            else if (_playfield?.ConsumeGameplayResultTransitionRequest() == true)
            {
                BeginTransition(
                    StartupScreen.Gameplay,
                    StartupScreen.GameplayResult,
                    "result",
                    () => _playfield?.ActivateGameplayResultForTransition() == true);
            }
            else if (_playfield?.ConsumePauseBackRequested() == true)
            {
                var reason = _playfield is not null && _playfield.HardGaugeGameOverActive
                    ? "result_continue"
                    : "return_to_song_select";
                BeginTransition(
                    StartupScreen.Gameplay,
                    StartupScreen.SongSelect,
                    reason,
                    PrepareSongSelectForTransition,
                    CommitSongSelectTransition);
            }
        }
        else if (_startupScreen == StartupScreen.GameplayResult)
        {
#if DEBUG
            var resultUpdateStart = FrameLoopDiagnostics.BeginStage();
#endif
            _playfield?.UpdateResultScreen(gameTime);
#if DEBUG
            FrameLoopDiagnostics.EndUpdateStage(FrameLoopDiagnostics.UpdateStage.Result, resultUpdateStart);
#endif
            if (_playfield?.ConsumeGameplayRetryTransitionRequest() == true)
            {
                BeginGameplayRetryTransition(StartupScreen.GameplayResult);
            }
            else if (_playfield?.ConsumePauseBackRequested() == true)
            {
                var reason = _playfield is not null &&
                    (_playfield.GameplayResultActive || _playfield.HardGaugeGameOverActive)
                    ? "result_continue"
                    : "return_to_song_select";
                BeginTransition(
                    StartupScreen.GameplayResult,
                    StartupScreen.SongSelect,
                    reason,
                    PrepareSongSelectForTransition,
                    CommitSongSelectTransition);
            }
            else if (_playfield is not null && !_playfield.GameplayResultActive)
            {
                // Retrying from the result view resets Playfield to its normal
                // startup/warm-up path. Switch the outer screen back as well, or
                // Game1 keeps calling UpdateResultScreen and the chart stays at 0.
                _startupScreen = StartupScreen.Gameplay;
            }
        }
        else
        {
#if DEBUG
            var startupUpdateStart = FrameLoopDiagnostics.BeginStage();
#endif
            UpdateStartup(gameTime, keyboard);
#if DEBUG
            FrameLoopDiagnostics.EndUpdateStage(FrameLoopDiagnostics.UpdateStage.Startup, startupUpdateStart);
#endif
        }

        _previousKeyboard = inputActive ? keyboard : Keyboard.GetState();
        base.Update(gameTime);
    }

    private void ApplyMaxFrameRateConfig()
    {
        if (_skin is null)
            return;

        var requestedFrameRate = GameConfig.NormalizeMaxFrameRate(_skin.GameConfig.MaxFrameRate);
        var requestedVSync = _skin.GameConfig.VSync;
        if (_appliedMaxFrameRate == requestedFrameRate && _appliedVSync == requestedVSync)
            return;

        _appliedMaxFrameRate = requestedFrameRate;
        _appliedVSync = requestedVSync;
        IsFixedTimeStep = true;
        var targetFrameRate = requestedFrameRate > 0 ? requestedFrameRate : 60;
        TargetElapsedTime = TimeSpan.FromSeconds(1.0 / targetFrameRate);
#if DEBUG
        FrameLoopDiagnostics.SetTargetFrameRate(targetFrameRate);
#endif

        // Frame limiting and VSync are separate controls. Never infer VSync from
        // a 60 FPS cap; enable it only when gameConfig explicitly requests it.
        if (_graphics.SynchronizeWithVerticalRetrace != requestedVSync)
        {
            _graphics.SynchronizeWithVerticalRetrace = requestedVSync;
            _graphics.ApplyChanges();
            InvalidateWindowsWindowHandle();
            RefreshBorderlessFullscreenSignalAfterGraphicsChange();
            EnsureWindowCloseHook();
        }
    }

    protected override void Draw(GameTime gameTime)
    {
#if DEBUG
        FrameLoopDiagnostics.BeginDraw(gameTime);
#endif
        try
        {
            DrawFrameCore(gameTime);
        }
        finally
        {
#if DEBUG
            FrameLoopDiagnostics.EndDraw();
#endif
        }
    }

    private void DrawFrameCore(GameTime gameTime)
    {
#if TSC_ANDROID
        ResetDisplayViewport();
#endif
        if (_editorExportActive)
        {
            if (_editorExportShowTransition)
            {
                DrawEditorExportOverlayFrame();
                base.Draw(gameTime);
            }
            else
            {
                DrawBackgroundQuickSaveFrame();
                base.Draw(gameTime);
                // Capture and display the editor frame before the worker starts.
                // Quick Save serializes live Playfield state, so the editor's
                // update/draw path stays paused while the background write runs.
                StartPendingEditorExportTask();
            }
            return;
        }

        if (_transitionPhase != TransitionPhase.None)
        {
            DrawTransitionFrame(gameTime);
            base.Draw(gameTime);
            return;
        }

        DrawScreen(_startupScreen);
        if (_editorExitConfirmOpen)
            DrawEditorExitConfirmationOverlay();
        base.Draw(gameTime);
    }

    private void DrawScreen(StartupScreen screen)
    {
        switch (screen)
        {
            case StartupScreen.Gameplay:
            case StartupScreen.GameplayResult:
                if (_playfield is not null)
                    _playfield.Draw();
                else
                    DrawStartupFallback();
                return;

            case StartupScreen.SongSelect:
                GraphicsDevice.SetRenderTarget(null);
                ResetDisplayViewport();
                _songSelect?.Draw();
                return;

            default:
                DrawStartupScreen(screen);
                return;
        }
    }

    private void DrawEditorExitConfirmationOverlay()
    {
        if (!EnsureEditorMenuRuntime() || _editorMenuRuntime is null ||
            _startupSpriteBatch is null || _startupPixel is null || _font is null)
            return;

        GraphicsDevice.SetRenderTarget(null);
        ResetDisplayViewport();
        var width = GraphicsDevice.Viewport.Width;
        var height = GraphicsDevice.Viewport.Height;

        _editorMenuRuntime.UpdateEditorExitConfirmation(true, _closeApplicationAfterEditorExitConfirmation);
        _editorMenuRuntime.UpdateScreen(width, height);
        var mouse = GlobalInput.Mouse;
        _editorMenuRuntime.UpdateUiPointer(
            mouse.Position.X,
            mouse.Position.Y,
            mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed);
        _editorMenuRuntime.RenderDrawCommands(
            _startupSpriteBatch, _startupPixel, _font, width, height);
    }

    private void UpdateEditorExitConfirmation(KeyboardState keyboard, bool inputActive, GameTime gameTime)
    {
        if (!_editorExitConfirmOpen)
            return;

        if (inputActive && KeybindSettings.IsPressed("menu_back"))
        {
            CancelEditorExitConfirmation();
            return;
        }

        if (inputActive && KeybindSettings.IsPressed("menu_confirm"))
        {
            CompleteEditorExit();
            return;
        }

        if (!EnsureEditorMenuRuntime() || _editorMenuRuntime is null)
            return;

        var width = GraphicsDevice.Viewport.Width;
        var height = GraphicsDevice.Viewport.Height;
        _editorMenuRuntime.UpdateEditorExitConfirmation(true, _closeApplicationAfterEditorExitConfirmation);
        _editorMenuRuntime.UpdateScreen(width, height);
        var mouse = GlobalInput.Mouse;
        _editorMenuRuntime.UpdateUiPointer(
            mouse.Position.X,
            mouse.Position.Y,
            mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed);
        _editorMenuRuntime.Update(Math.Max(0.0, gameTime.ElapsedGameTime.TotalSeconds));

        var mousePressed = inputActive &&
            mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
            GlobalInput.PreviousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        if (!mousePressed || !_editorMenuRuntime.HandleUiPointerPressed(mouse.Position.X, mouse.Position.Y))
            return;

        var action = _editorMenuRuntime.ConsumeUiAction();
        if (action is null)
            return;

        switch (action.Name.Trim().ToLowerInvariant())
        {
            case "cancel_editor_exit":
                CancelEditorExitConfirmation();
                break;
            case "confirm_editor_exit":
                CompleteEditorExit();
                break;
        }
    }

    private void ProcessPendingNativeWindowCloseRequest()
    {
        if (Interlocked.Exchange(ref _pendingNativeWindowCloseRequest, 0) == 0)
            return;

        // Export workers own the Playfield until they finish. Defer window-close
        // checkpointing so it cannot serialize or dispose the editor concurrently.
        if (_editorExportActive)
        {
            Interlocked.Exchange(ref _pendingNativeWindowCloseRequest, 1);
            return;
        }

        if (_playfield is { ChartEditorMode: true })
        {
            // A native window close (including Alt+F4) is an interruption, not
            // the editor's explicit discard action. Preserve unsaved work and
            // close without presenting the in-editor exit confirmation.
            CaptureEditorRecoveryCheckpoint("native_window_close", finalAttempt: true);
            Program.LogRuntime("WINDOW_CLOSE_ACCEPTED_AFTER_EDITOR_RECOVERY");
            Exit();
            return;
        }

        Program.LogRuntime("WINDOW_CLOSE_CONFIRMED_WITHOUT_ACTIVE_EDITOR");
        Exit();
    }

    private IntPtr HandleWindowCloseSubclassMessage(
        IntPtr hWnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam,
        UIntPtr subclassId,
        UIntPtr referenceData)
    {
        if (message == WmClose)
        {
            try
            {
                if (_playfield is { ChartEditorMode: true })
                {
                    // MonoGame's desktop backends translate WM_CLOSE into their own
                    // close event, which normally calls Game.Exit immediately. Swallow
                    // it while the editor is active so the game thread can checkpoint
                    // first. Alt+F4/window close intentionally does not ask to discard.
                    Interlocked.Exchange(ref _pendingNativeWindowCloseRequest, 1);
                    return IntPtr.Zero;
                }
            }
            catch (Exception ex)
            {
                Program.LogRuntime($"WINDOW_CLOSE_INTERCEPT_FAILED {ex}");
                // If inspection fails, let the backend perform its normal close behavior.
            }
        }

        return DefSubclassProc(hWnd, message, wParam, lParam);
    }

    private void EnsureWindowCloseHook()
    {
#if TSC_ANDROID
        return;
#else
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            var hwnd = GetWindowsNativeHandle(Window.Handle);
            EnsureWindowCloseHookForHandle(hwnd);
        }
        catch (Exception ex)
        {
            Program.LogRuntime($"WINDOW_CLOSE_HOOK_INSTALL_FAILED {ex}");
        }
#endif
    }

    private void RemoveWindowCloseHook()
    {
        var hwnd = _windowCloseSubclassHandle;
        _windowCloseSubclassHandle = IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            RemoveWindowSubclass(hwnd, _windowCloseSubclassProc, WindowCloseSubclassId);
        }
        catch (Exception ex)
        {
            Program.LogRuntime($"WINDOW_CLOSE_HOOK_REMOVE_FAILED {ex}");
        }
    }

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(
        IntPtr hWnd,
        WindowSubclassProc subclassProc,
        UIntPtr subclassId,
        UIntPtr referenceData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(
        IntPtr hWnd,
        WindowSubclassProc subclassProc,
        UIntPtr subclassId);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(
        IntPtr hWnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam);

    private void HandleEditorSettingsRequested()
    {
        if (_playfield is null || !_playfield.ChartEditorMode)
            return;
        _playfield.PausePlaybackForEditorSettings();
        CommitSettingsValueEdit();
        _returnToEditorFromSettings = true;
        _startupScreen = StartupScreen.SettingsMenu;
    }

    private void HandleEditorExitRequested()
    {
        if (_playfield is null || !_playfield.ChartEditorMode)
            return;
        if (_playfield.HasUnsavedEditorChanges)
            _editorExitConfirmOpen = true;
        else
            CompleteEditorExit();
    }

    private void CancelEditorExitConfirmation()
    {
        _editorExitConfirmOpen = false;
        _closeApplicationAfterEditorExitConfirmation = false;
        _editorMenuRuntime?.UpdateEditorExitConfirmation(false);
        _playfield?.SetStatusMessage("Editor exit cancelled. Your chart is still open.");
    }

    private void CompleteEditorExit()
    {
        var closeApplication = _closeApplicationAfterEditorExitConfirmation;
        // This is the one intentional discard route. Remove any old autosave
        // before leaving so the next launch cannot offer already-discarded work.
        _editorRecoveryExplicitExitInProgress = true;
        EditorRecoveryStorage.Clear();
        _editorExitConfirmOpen = false;
        _closeApplicationAfterEditorExitConfirmation = false;
        _editorMenuRuntime?.UpdateEditorExitConfirmation(false);
        _playfield?.StopPlaybackForEditorExit(
            preserveEditorModeForTransition: !closeApplication && _returnToSongSelectAfterEditor);
        _errorMessage = null;

        if (closeApplication)
        {
            _returnToSongSelectAfterEditor = false;
            _chartEditorMode = false;
            Exit();
            return;
        }

        if (_returnToSongSelectAfterEditor)
        {
            _returnToSongSelectAfterEditor = false;
            _chartEditorMode = false;
            BeginReturnToSongSelectTransition();
            return;
        }

        // Leaving the editor for the main menu ends the page lifetime. Release
        // its song/audio player, skin runtimes, textures, render targets, and
        // editor caches instead of retaining a warmed Playfield between pages.
        _playfield?.Dispose();
        _playfield = null;
        _startupScreen = StartupScreen.Menu;
    }

    private void RefreshEditorMenuStateForScreen(StartupScreen screen)
    {
        if (_editorMenuRuntime is null)
            return;

        string page;
        string title;
        string hint;
        int selected;
        double rowHeight;
        double rowGap;
        IReadOnlyList<(string Label, string Description)> items;

        switch (screen)
        {
            case StartupScreen.ChartEditorSource:
                page = "source";
                title = "Chart Editor";
                hint = "Choose what to open or create  |  Up/Down + Enter  |  Esc to go back";
                selected = _chartEditorSourceIndex;
                rowHeight = 0;
                rowGap = 14;
                items = ChartEditorSourceLabels.Select((label, i) =>
                    (Label: label, Description: ChartEditorSourceDescriptions[i])).ToList();
                break;
            case StartupScreen.ChartEditorNewChart:
                page = "new_chart";
                title = "Create New Chart";
                hint = "Select a pack, or click it again to clear the selection and use the root songs folder.";
                selected = _chartEditorSelectedPackIndex;
                rowHeight = 64;
                rowGap = 8;
                items = _chartEditorPacks.Select(pack =>
                    (Label: pack.Name, Description: $"{pack.SongCount} {(pack.SongCount == 1 ? "song" : "songs")}" )).ToList();
                break;
            case StartupScreen.ChartEditorBundleTemplate:
                page = "template";
                title = "Choose Bundle Template";
                hint = "Choose the target bundle layout  |  Up/Down + Enter  |  Esc to go back";
                selected = _chartEditorBundleTemplateIndex;
                rowHeight = 90;
                rowGap = 14;
                items = ChartEditorBundleTemplateLabels.Select((label, i) =>
                    (Label: label, Description: ChartEditorBundleTemplateDescriptions[i])).ToList();
                break;
            case StartupScreen.ChartEditorDifficulty:
                page = "difficulty";
                title = "Choose Chart Difficulty";
                hint = "Choose the difficulty to edit first  |  Up/Down + Enter  |  Esc to go back";
                selected = _chartEditorDifficultyIndex;
                rowHeight = 62;
                rowGap = 10;
                items = ChartEditorDifficultyNames.Select((label, i) =>
                    (Label: label, Description: ChartEditorDifficultyDescriptionAt(i))).ToList();
                break;
            case StartupScreen.ChartPicker when _chartEditorMode:
                page = "chart_picker";
                title = _chartPickerTitle ?? (_chartPickerIsTscFolder ? "Select TSC Chart" : "Select FPK Chart");
                hint = "Click to select, click again or press Enter to open  |  Esc to cancel";
                selected = _chartIndex;
                rowHeight = 40;
                rowGap = 4;
                items = _chartNames.Select(name => (Label: name, Description: string.Empty)).ToList();
                break;
            default:
                return;
        }

        _editorMenuRuntime.UpdateStartupMenuState(
            page, title, hint, selected, items, _errorMessage, rowHeight, rowGap);
        if (screen == StartupScreen.ChartEditorNewChart)
            UpdateEditorNewChartMenuRuntimeState();
    }

    private void DrawStartupScreen(StartupScreen screen)
    {
        GraphicsDevice.SetRenderTarget(null);
        ResetDisplayViewport();
        GraphicsDevice.Clear(new Color(9, 12, 18));

        if (screen == StartupScreen.Menu)
        {
            DrawMenu();
            return;
        }

        if (screen == StartupScreen.Info)
        {
            DrawInfoScreen();
            return;
        }

        if (screen == StartupScreen.SettingsMenu)
        {
            if (EnsureSettingsMenuRuntime() && _settingsMenuRuntime is not null && _settingsMenuRuntime.IsLoaded)
            {
                try
                {
                    _settingsMenuRuntime.UpdateScreen(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
                    _settingsMenuRuntime.RenderDrawCommands(
                        _startupSpriteBatch!, _startupPixel!, _font!,
                        GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
                    if (_settingsMenuRuntime.IsLoaded)
                        return;
                }
                catch (Exception ex)
                {
                    Program.LogFatal("SETTINGS_MENU_SKIN_DRAW", ex);
                }
            }

            DrawFallbackSettingsMenu();
            return;
        }

        var isEditorMenuPage = (screen is StartupScreen.ChartEditorSource or StartupScreen.ChartEditorNewChart or
            StartupScreen.ChartEditorBundleTemplate or StartupScreen.ChartEditorDifficulty) ||
            (screen == StartupScreen.ChartPicker && _chartEditorMode);
        if (isEditorMenuPage && EnsureEditorMenuRuntime() && _editorMenuRuntime is not null)
        {
            RefreshEditorMenuStateForScreen(screen);
            _editorMenuRuntime.UpdateScreen(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
            _editorMenuRuntime.RenderDrawCommands(
                _startupSpriteBatch!, _startupPixel!, _font!,
                GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
            return;
        }

        _startupSpriteBatch!.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.NonPremultiplied);
        switch (screen)
        {
            case StartupScreen.ChartPicker:
                DrawChartPicker();
                break;
            case StartupScreen.ChartEditorSource:
                DrawChartEditorSourceChooser();
                break;
            case StartupScreen.ChartEditorNewChart:
                DrawChartEditorNewChartPicker();
                break;
            case StartupScreen.ChartEditorBundleTemplate:
                DrawChartEditorBundleTemplatePicker();
                break;
            case StartupScreen.ChartEditorDifficulty:
                DrawChartEditorDifficultyPicker();
                break;
            default:
                DrawLoading();
                break;
        }
        _startupSpriteBatch!.End();
    }

    private void DrawStartupFallback()
    {
        GraphicsDevice.SetRenderTarget(null);
        ResetDisplayViewport();
        GraphicsDevice.Clear(new Color(9, 12, 18));
    }

    private void StartEditorExport(
        string title,
        string? item,
        string successMessage,
        string errorPrefix,
        string errorDialogTitle,
        Action<Playfield> exportAction,
        Action<Playfield>? onSuccess = null,
        Action<Playfield, Exception>? onFailure = null,
        bool showTransition = true)
    {
        if (_editorExportActive)
            return;
        var playfield = _playfield;
        if (playfield?.Chart is null || !_chartEditorMode)
            return;

        _editorExportTitle = string.IsNullOrWhiteSpace(title) ? "EXPORTING" : title;
        _editorExportSuccessMessage = successMessage;
        _editorExportErrorPrefix = errorPrefix;
        _editorExportErrorDialogTitle = errorDialogTitle;
        _editorExportOnSuccess = onSuccess;
        _editorExportOnFailure = onFailure;
        _editorExportShowTransition = showTransition;
        _quickSaveFrozenFrame?.Dispose();
        _quickSaveFrozenFrame = null;
        _quickSaveFrameCaptureAttempted = false;
        _editorExportFailure = null;
        _editorExportCompletionStarted = false;
        _editorExportCompletionRemaining = 0.0;
        Volatile.Write(ref _editorExportProgress,
            new EditorExportProgressSnapshot(0.01, "PREPARING", item ?? string.Empty));
        playfield.SetEditorExportProgressReporter(ReportEditorExportProgress);
        _editorExportActive = true;

        // Start the worker on the next game update, after the current Playfield.Update
        // and its UI callback stack have fully returned. Starting Task.Run directly
        // from an editor button callback can otherwise race the tail of that update.
        _editorExportPendingPlayfield = playfield;
        _editorExportPendingAction = exportAction;
        _editorExportTask = null;
    }

    private void ReportEditorExportProgress(double progress, string stage, string item)
    {
        var previous = Volatile.Read(ref _editorExportProgress);
        var bounded = Math.Clamp(double.IsFinite(progress) ? progress : 0.0, 0.0, 1.0);
        if (previous is not null)
            bounded = Math.Max(previous.Progress, bounded);
        Volatile.Write(ref _editorExportProgress, new EditorExportProgressSnapshot(
            bounded,
            string.IsNullOrWhiteSpace(stage) ? _editorExportTitle : stage.Trim(),
            item?.Trim() ?? string.Empty));
    }

    private void StartPendingEditorExportTask()
    {
        if (_editorExportTask is not null || _editorExportPendingAction is not { } pendingAction ||
            _editorExportPendingPlayfield is not { } pendingPlayfield)
            return;

        _editorExportPendingAction = null;
        _editorExportPendingPlayfield = null;
        var initialItem = Volatile.Read(ref _editorExportProgress)?.Item ?? string.Empty;
        _editorExportTask = Task.Run(() =>
        {
            try
            {
                ReportEditorExportProgress(0.02, "PREPARING", initialItem);
                pendingAction(pendingPlayfield);
                ReportEditorExportProgress(0.97, "FINALIZING", initialItem);
                return (Exception?)null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        });
    }

    private void UpdateEditorExportOverlay(GameTime gameTime)
    {
        var dt = Math.Clamp(gameTime.ElapsedGameTime.TotalSeconds, 0.0, 0.1);
        var task = _editorExportTask;
        if (!_editorExportCompletionStarted && task is { IsCompleted: true })
        {
            _editorExportFailure = task.GetAwaiter().GetResult();
            _editorExportCompletionStarted = true;
            _editorExportCompletionRemaining = _editorExportFailure is null ? 0.45 : 1.8;
            Volatile.Write(ref _editorExportProgress, _editorExportFailure is null
                ? new EditorExportProgressSnapshot(1.0, "COMPLETE", _editorExportTitle)
                : new EditorExportProgressSnapshot(
                    Volatile.Read(ref _editorExportProgress)?.Progress ?? 0.0,
                    "EXPORT FAILED",
                    _editorExportFailure.Message));
        }

        if (_editorExportCompletionStarted)
        {
            _editorExportCompletionRemaining -= dt;
            if (_editorExportCompletionRemaining <= 0.0)
                CompleteEditorExportOnMainThread();
        }

        var progress = Volatile.Read(ref _editorExportProgress) ??
            new EditorExportProgressSnapshot(0.0, _editorExportTitle, string.Empty);
        if (_transitionRuntime is { IsLoaded: true })
        {
            _transitionRuntime.UpdateTransitionState(
                "hold", 1.0, 0.0, 0.0,
                ScreenName(_startupScreen), ScreenName(_startupScreen), "editor_export",
                targetReady: false, targetLoading: true,
                targetProgress: progress.Progress, targetStage: progress.Stage,
                targetItem: progress.Item,
                error: _editorExportFailure?.Message);
            _transitionRuntime.Update(dt);
        }
    }

    private void UpdateBackgroundQuickSave()
    {
        var task = _editorExportTask;
        if (task is not { IsCompleted: true })
            return;

        // Quick Save deliberately has no transition or completion hold. Collect
        // the worker result and commit its editor-side state immediately on the
        // game thread once the file operation has finished.
        _editorExportFailure = task.GetAwaiter().GetResult();
        _editorExportCompletionStarted = true;
        Volatile.Write(ref _editorExportProgress, _editorExportFailure is null
            ? new EditorExportProgressSnapshot(1.0, "COMPLETE", _editorExportTitle)
            : new EditorExportProgressSnapshot(
                Volatile.Read(ref _editorExportProgress)?.Progress ?? 0.0,
                "QUICK SAVE FAILED",
                _editorExportFailure.Message));
        CompleteEditorExportOnMainThread();
    }

    private void DrawBackgroundQuickSaveFrame()
    {
        var backBufferWidth = Math.Max(1, GraphicsDevice.PresentationParameters.BackBufferWidth);
        var backBufferHeight = Math.Max(1, GraphicsDevice.PresentationParameters.BackBufferHeight);

        if (!_quickSaveFrameCaptureAttempted)
        {
            _quickSaveFrameCaptureAttempted = true;
            RenderTarget2D? snapshot = null;
            try
            {
                snapshot = new RenderTarget2D(
                    GraphicsDevice,
                    backBufferWidth,
                    backBufferHeight,
                    false,
                    SurfaceFormat.Color,
                    DepthFormat.None,
                    0,
                    RenderTargetUsage.PreserveContents);

                if (_playfield is not null)
                    _playfield.Draw(snapshot);
                else
                {
                    GraphicsDevice.SetRenderTarget(snapshot);
                    GraphicsDevice.Viewport = new Viewport(0, 0, backBufferWidth, backBufferHeight);
                    GraphicsDevice.Clear(Color.Black);
                }

                _quickSaveFrozenFrame = snapshot;
                snapshot = null;
            }
            catch (Exception ex)
            {
                Program.LogFatal("QUICK_SAVE_FRAME_CAPTURE", ex);
                _quickSaveFrozenFrame = null;
            }
            finally
            {
                try
                {
                    GraphicsDevice.SetRenderTarget(null);
                    ResetDisplayViewport();
                }
                finally
                {
                    // The failed snapshot may still be the active render target;
                    // release it only after returning to the back buffer.
                    snapshot?.Dispose();
                }
            }
        }

        GraphicsDevice.SetRenderTarget(null);
        ResetDisplayViewport();
        GraphicsDevice.Clear(Color.Black);
        if (_quickSaveFrozenFrame is not null && _startupSpriteBatch is not null)
        {
            _startupSpriteBatch.Begin(
                samplerState: SamplerState.LinearClamp,
                blendState: BlendState.Opaque);
            _startupSpriteBatch.Draw(
                _quickSaveFrozenFrame,
                new Rectangle(0, 0, backBufferWidth, backBufferHeight),
                Color.White);
            _startupSpriteBatch.End();
        }
        else if (_startupSpriteBatch is not null && _startupPixel is not null && _font is not null)
        {
            // A capture failure must not prevent Quick Save itself. Show a small
            // non-transition fallback while keeping the save task independent.
            _startupSpriteBatch.Begin(
                samplerState: SamplerState.LinearClamp,
                blendState: BlendState.AlphaBlend);
            const string message = "QUICK SAVE RUNNING";
            var size = UnicodeTextRenderer.MeasureString(_font, message);
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, message,
                new Vector2(Math.Max(0f, (backBufferWidth - size.X) * 0.5f), backBufferHeight * 0.5f),
                Color.White);
            _startupSpriteBatch.End();
        }
    }

    private void CompleteEditorExportOnMainThread()
    {
        var playfield = _playfield;
        var failure = _editorExportFailure;
        var successCallback = _editorExportOnSuccess;
        var failureCallback = _editorExportOnFailure;
        var showFailureDialog = failure is not null &&
            (_editorExportErrorDialogTitle is "Preview Video Export" or "Background Video Import");

        // Completion callbacks may commit editor metadata or dirty-state changes.
        // They must run here, on the game thread, never on the worker.
        if (playfield is not null)
        {
            try
            {
                if (failure is null)
                    successCallback?.Invoke(playfield);
                else
                    failureCallback?.Invoke(playfield, failure);
            }
            catch (Exception callbackException)
            {
                failure = callbackException;
                _editorExportFailure = callbackException;
                showFailureDialog = false;
            }
        }

        playfield?.SetEditorExportProgressReporter(null);
        if (failure is null)
        {
            playfield?.SetStatusMessage(_editorExportSuccessMessage);
            _errorMessage = null;
        }
        else
        {
            var message = $"{_editorExportErrorPrefix}: {failure.Message}";
            _errorMessage = message;
            playfield?.SetStatusMessage(message);
        }

        _editorExportActive = false;
        _editorExportShowTransition = true;
        _quickSaveFrozenFrame?.Dispose();
        _quickSaveFrozenFrame = null;
        _quickSaveFrameCaptureAttempted = false;
        _editorExportTask = null;
        _editorExportPendingAction = null;
        _editorExportPendingPlayfield = null;
        _editorExportFailure = null;
        _editorExportOnSuccess = null;
        _editorExportOnFailure = null;
        _editorExportCompletionStarted = false;
        _editorExportCompletionRemaining = 0.0;
        Volatile.Write(ref _editorExportProgress, null);

        // Close the loading overlay before showing a native error dialog.
        if (showFailureDialog && failure is not null)
        {
            ShowNativeMessageBox($"{_editorExportErrorPrefix}: {failure.Message}",
                _editorExportErrorDialogTitle, System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }
    }

    private void DrawEditorExportOverlayFrame()
    {
        GraphicsDevice.SetRenderTarget(null);
        ResetDisplayViewport();
        GraphicsDevice.Clear(Color.Black);

        var width = GraphicsDevice.Viewport.Width;
        var height = GraphicsDevice.Viewport.Height;
        var transitionRendered = false;
        if (_transitionRuntime is { IsLoaded: true })
        {
            var progress = Volatile.Read(ref _editorExportProgress) ??
                new EditorExportProgressSnapshot(0.0, _editorExportTitle, string.Empty);
            _transitionRuntime.UpdateTransitionState(
                "hold", 1.0, 0.0, 0.0,
                ScreenName(_startupScreen), ScreenName(_startupScreen), "editor_export",
                targetReady: false, targetLoading: true,
                targetProgress: progress.Progress, targetStage: progress.Stage,
                targetItem: progress.Item,
                error: _editorExportFailure?.Message);
            _transitionRuntime.UpdateScreen(width, height);
            transitionRendered = _transitionRuntime.RenderDrawCommands(
                _startupSpriteBatch!, _startupPixel!, _font!, width, height);
        }

        if (!transitionRendered)
            DrawFallbackEditorExportOverlay(width, height);
    }

    private void DrawFallbackEditorExportOverlay(int width, int height)
    {
        if (_font is null || _startupPixel is null || _startupSpriteBatch is null)
            return;
        var state = Volatile.Read(ref _editorExportProgress) ??
            new EditorExportProgressSnapshot(0.0, _editorExportTitle, string.Empty);
        _startupSpriteBatch.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.AlphaBlend);
        void DrawCentered(string text, float y, Color color)
        {
            var size = UnicodeTextRenderer.MeasureString(_font, text);
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, text,
                new Vector2(Math.Max(0f, (width - size.X) * 0.5f), y), color);
        }
        DrawCentered("CHART EDITOR", height * 0.5f - 92f, new Color(138, 138, 138));
        DrawCentered(state.Stage, height * 0.5f - 55f, Color.White);
        var barWidth = Math.Max(120, (int)Math.Round(width * 0.42));
        const int barHeight = 14;
        var barX = (width - barWidth) / 2;
        var barY = (int)(height * 0.5f);
        _startupSpriteBatch.Draw(_startupPixel, new Rectangle(barX, barY, barWidth, barHeight), new Color(38, 38, 38));
        var fillWidth = (int)Math.Round(barWidth * Math.Clamp(state.Progress, 0.0, 1.0));
        if (fillWidth > 0)
            _startupSpriteBatch.Draw(_startupPixel, new Rectangle(barX, barY, Math.Min(barWidth, fillWidth), barHeight), Color.White);
        DrawCentered($"{Math.Clamp((int)Math.Round(state.Progress * 100.0), 0, 100)}%", barY + 22f, Color.White);
        if (!string.IsNullOrWhiteSpace(state.Item))
        {
            var item = state.Item.Length > 90 ? state.Item[^90..] : state.Item;
            DrawCentered(item, barY + 54f, new Color(138, 138, 138));
        }
        _startupSpriteBatch.End();
    }

    private void DrawTransitionFrame(GameTime gameTime)
    {
        _ = gameTime;

        if (_transitionPhase == TransitionPhase.Out)
            DrawScreen(_transitionFromScreen);
        else if (_transitionPhase == TransitionPhase.In)
            DrawScreen(_transitionToScreen);
        else
        {
            // During the gameplay startup hold, actually render the gameplay
            // scene underneath the opaque PREPARING... transition. This lets the
            // one-second startup warm-up exercise the same rendering path that
            // will be shown immediately after the transition.
            if (_transitionToScreen == StartupScreen.Gameplay &&
                _transitionReason != "chart_editor_load" &&
                _transitionTargetStarted &&
                _playfield is not null)
            {
                _playfield.Draw();
            }
            else
            {
                GraphicsDevice.SetRenderTarget(null);
                ResetDisplayViewport();
                GraphicsDevice.Clear(Color.Black);
            }
        }

        var transitionRendered = false;
        if (_transitionRuntime is { IsLoaded: true })
        {
            var width = GraphicsDevice.Viewport.Width;
            var height = GraphicsDevice.Viewport.Height;
            _transitionRuntime.UpdateScreen(width, height);
            transitionRendered = _transitionRuntime.RenderDrawCommands(
                _startupSpriteBatch!, _startupPixel!, _font!, width, height);
        }

        // A loaded transition script can still fail to produce a drawable frame
        // (for example, when its layout hierarchy cannot be resolved). In that
        // case, keep chart opening visibly animated rather than loading over the
        // source screen with no transition feedback.
        if (_transitionReason == "chart_editor_load" && !transitionRendered)
            DrawFallbackChartEditorTransitionOverlay();

        // Only advance a transition after its previous frame was actually drawn.
        // Native file dialogs can stall the game loop, after which MonoGame may
        // run several catch-up updates before drawing again. Without this gate,
        // the entire outgoing animation can finish before the player sees a frame.
        _transitionFrameDrawnSinceUpdate = true;
    }

    /// <summary>
    /// Shows a modal Windows dialog owned by the game window. Exclusive fullscreen
    /// is temporarily left while the dialog is open because Windows file pickers cannot
    /// reliably receive clicks while the game owns an exclusive display switch.
    /// </summary>
    internal static FfmpegDownloadPromptResult ShowFfmpegPrompt(string operation, bool ffprobeRequired = false)
    {
        var game = _currentInstance;
        return game is null
            ? FfmpegDownloadPrompt.Show(operation, ffprobeRequired: ffprobeRequired)
            : game.ShowNativeDialog(owner => FfmpegDownloadPrompt.Show(operation, owner, ffprobeRequired));
    }

    private System.Windows.Forms.DialogResult ShowNativeDialog(System.Windows.Forms.CommonDialog dialog) =>
        ShowNativeDialog(owner => dialog.ShowDialog(owner));

    private System.Windows.Forms.DialogResult ShowNativeDialog(System.Windows.Forms.Form dialog) =>
        ShowNativeDialog(owner => dialog.ShowDialog(owner));

    private System.Windows.Forms.DialogResult ShowNativeMessageBox(
        string message,
        string caption,
        System.Windows.Forms.MessageBoxButtons buttons,
        System.Windows.Forms.MessageBoxIcon icon) =>
        ShowNativeDialog(owner => System.Windows.Forms.MessageBox.Show(owner, message, caption, buttons, icon));

    private T ShowNativeDialog<T>(Func<System.Windows.Forms.IWin32Window, T> showDialog)
    {
        var previousMode = _appliedDisplayMode;
        var previousFullscreenReturnMode = _returnFromFullscreenDisplayMode;
        var previousWindowedWidth = _windowedWidth;
        var previousWindowedHeight = _windowedHeight;
        Interlocked.Increment(ref _nativeDialogDepth);
        var temporarilyLeaveExclusiveFullscreen = OperatingSystem.IsWindows() && previousMode == "fullscreen";

        try
        {
            if (temporarilyLeaveExclusiveFullscreen)
                ApplyDisplayMode("windowed", persistConfiguration: false);

            var ownerHandle = OperatingSystem.IsWindows()
                ? GetWindowsNativeHandle(Window.Handle)
                : IntPtr.Zero;
            return showDialog(new NativeWindowOwner(ownerHandle));
        }
        finally
        {
            if (temporarilyLeaveExclusiveFullscreen)
            {
                // Preserve the user's normal window size and the mode F11 should
                // return to; leaving fullscreen only for a modal dialog is temporary.
                _windowedWidth = previousWindowedWidth;
                _windowedHeight = previousWindowedHeight;
                ApplyDisplayMode(previousMode, persistConfiguration: false);
                _windowedWidth = previousWindowedWidth;
                _windowedHeight = previousWindowedHeight;
                _returnFromFullscreenDisplayMode = previousFullscreenReturnMode;
            }

            Interlocked.Decrement(ref _nativeDialogDepth);
        }
    }

    private sealed class NativeWindowOwner : System.Windows.Forms.IWin32Window
    {
        public NativeWindowOwner(IntPtr handle) => Handle = handle;
        public IntPtr Handle { get; }
    }

    private void RefreshBorderlessFullscreenSignalAfterGraphicsChange()
    {
        if (!OperatingSystem.IsWindows() || _appliedDisplayMode != "borderless")
            return;

        // GraphicsDeviceManager.ApplyChanges can recreate the HWND and restore its
        // client size to the backbuffer dimensions. Reapply the borderless window
        // geometry so the OpenGL/Vulkan width oversize remains in effect while the
        // logical backbuffer stays at the monitor's exact resolution.
        try
        {
            var displayBounds = GetCurrentDisplayBounds();
            _borderlessLogicalBackBufferWidth = Math.Max(1, displayBounds.Width);
            _borderlessLogicalBackBufferHeight = Math.Max(1, displayBounds.Height);
            _borderlessWindowOversizeActive =
                GetNativeWindowClientWidth(_borderlessLogicalBackBufferWidth, bordered: false) != _borderlessLogicalBackBufferWidth;
            ApplyWindowedBounds(
                displayBounds.X,
                displayBounds.Y,
                _borderlessLogicalBackBufferWidth,
                _borderlessLogicalBackBufferHeight,
                bordered: false);
        }
        catch (Exception ex)
        {
            Program.LogRuntime($"BORDERLESS_WINDOW_GEOMETRY_REFRESH_FAILED {ex}");
        }

        // Keep the shell notification separate from the window-size workaround.
        // Apply it after geometry changes, as this is intentionally a taskbar hint
        // rather than a request for exclusive fullscreen presentation.
        ApplyWindowsBorderlessFullscreenSignal(fullscreen: true);
    }

#if !TSC_ANDROID
    private void ApplyWindowsBorderlessFullscreenSignal(bool fullscreen)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            var hwnd = GetGameWindowHandle();
            if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
                return;

            if (fullscreen)
            {
                // The shell owns taskbar ordering for a marked fullscreen window.
                // TSC must remain in the normal z-order band so flyouts and
                // always-on-top overlays retain their usual priority.
                const int GwlExStyle = -20;
                const int WsExTopmost = 0x00000008;
                if ((GetWindowLong(hwnd, GwlExStyle) & WsExTopmost) != 0)
                {
                    const uint flags = 0x0001 | 0x0002 | 0x0010 | 0x0200; // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER
                    if (!SetWindowPos(hwnd, new IntPtr(-2), 0, 0, 0, 0, flags)) // HWND_NOTOPMOST
                        Program.LogRuntime($"BORDERLESS_NOTOPMOST_FAILED win32={Marshal.GetLastWin32Error()}");
                }
            }

            ITaskbarList2? taskbar = null;
            try
            {
                taskbar = (ITaskbarList2)new TaskbarList();
                taskbar.HrInit();
                taskbar.MarkFullscreenWindow(hwnd, fullscreen);
                Program.LogRuntime($"BORDERLESS_TASKBAR_FULLSCREEN marked={fullscreen}");
            }
            finally
            {
                if (taskbar is not null && Marshal.IsComObject(taskbar))
                    Marshal.ReleaseComObject(taskbar);
            }
        }
        catch (Exception ex)
        {
            // This is a shell integration hint, not a reason to prevent the game
            // from starting or changing display modes if Explorer is unavailable.
            Program.LogRuntime($"BORDERLESS_TASKBAR_FULLSCREEN_FAILED marked={fullscreen} error={ex}");
        }
    }
#else
    private void ApplyWindowsBorderlessFullscreenSignal(bool fullscreen)
    {
        _ = fullscreen;
    }
#endif

    private IntPtr GetWindowsNativeHandle(IntPtr backendWindowHandle)
    {
#if TSC_NATIVE_BACKEND
        // MonoGame's Native backend still uses SDL2 for window management.
        // Window.Handle is therefore an SDL_Window*, not an HWND. Resolve the
        // process-owned Win32 top-level window by its current TSC window title;
        // this avoids a dependency on a separately loadable SDL2.dll.
        _ = backendWindowHandle;
        return FindNativeBackendWindowHandle();
#else
        // MonoGame DesktopGL exposes an SDL_Window*, so translate it to the HWND
        // before calling Win32 APIs.
        const int SdlSysWmWindows = 1;
        const int SubsystemOffset = 4;
        const int WindowsHwndOffset = 8;
        const int InfoBufferSize = 256;

        var info = Marshal.AllocHGlobal(InfoBufferSize);
        try
        {
            for (var offset = 0; offset < InfoBufferSize; offset++)
                Marshal.WriteByte(info, offset, 0);

            SDL_GetVersion(out var version);
            Marshal.WriteByte(info, 0, version.Major);
            Marshal.WriteByte(info, 1, version.Minor);
            Marshal.WriteByte(info, 2, version.Patch);

            if (SDL_GetWindowWMInfo(backendWindowHandle, info) == 0)
                throw new InvalidOperationException("SDL_GetWindowWMInfo failed while retrieving the native Windows window handle.");

            var subsystem = Marshal.ReadInt32(info, SubsystemOffset);
            if (subsystem != SdlSysWmWindows)
                throw new InvalidOperationException($"SDL reported window-system subsystem {subsystem}, not Windows.");

            var hwnd = Marshal.ReadIntPtr(info, WindowsHwndOffset);
            if (hwnd == IntPtr.Zero)
                throw new InvalidOperationException("SDL returned an empty native Windows window handle.");
            return hwnd;
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }
#endif
    }

#if !TSC_NATIVE_BACKEND
    [StructLayout(LayoutKind.Sequential)]
    private struct SdlVersion
    {
        public byte Major;
        public byte Minor;
        public byte Patch;
    }

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetVersion")]
    private static extern void SDL_GetVersion(out SdlVersion version);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetWindowWMInfo")]
    private static extern int SDL_GetWindowWMInfo(IntPtr window, IntPtr info);
#endif

#if !TSC_ANDROID
    [ComImport]
    [Guid("56FDF344-FD6D-11D0-958A-006097C9A090")]
    private class TaskbarList
    {
    }

    [ComImport]
    [Guid("602D4995-B13A-429B-A66E-1935E44F4317")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList2
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
    }
#endif

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate bool EnumWindowsCallback(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

#if TSC_NATIVE_BACKEND
    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll", EntryPoint = "GetWindowTextLengthW", SetLastError = true)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    private IntPtr FindNativeBackendWindowHandle()
    {
        var expectedTitle = Window.Title;
        if (string.IsNullOrWhiteSpace(expectedTitle))
            return IntPtr.Zero;

        var currentProcessId = (uint)Environment.ProcessId;
        var exactMatch = IntPtr.Zero;
        var prefixedMatch = IntPtr.Zero;
        var prefixedMatchCount = 0;

        // The title is changed by TSC as the user moves between screens, but it
        // always starts with "TSC". Prefer an exact title match; accept a unique
        // TSC-prefixed window as a fallback in case SDL has not yet synchronized
        // the latest caption when this lookup runs.
        EnumWindowsCallback callback = (hWnd, _) =>
        {
            if (!IsWindow(hWnd))
                return true;

            GetWindowThreadProcessId(hWnd, out var ownerProcessId);
            if (ownerProcessId != currentProcessId)
                return true;

            var titleLength = GetWindowTextLength(hWnd);
            if (titleLength <= 0)
                return true;

            var titleBuffer = new StringBuilder(titleLength + 1);
            if (GetWindowText(hWnd, titleBuffer, titleBuffer.Capacity) <= 0)
                return true;

            var title = titleBuffer.ToString();
            if (string.Equals(title, expectedTitle, StringComparison.Ordinal))
            {
                exactMatch = hWnd;
                return false;
            }

            if (title.StartsWith("TSC", StringComparison.Ordinal))
            {
                prefixedMatch = hWnd;
                prefixedMatchCount++;
            }

            return true;
        };

        EnumWindows(callback, IntPtr.Zero);
        if (exactMatch != IntPtr.Zero)
            return exactMatch;

        return prefixedMatchCount == 1 ? prefixedMatch : IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32MonitorInfo
    {
        public int Size;
        public Win32Rect Monitor;
        public Win32Rect Work;
        public uint Flags;
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int newLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustWindowRectEx(ref Win32Rect lpRect, int dwStyle, [MarshalAs(UnmanagedType.Bool)] bool bMenu, int dwExStyle);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(IntPtr hWnd, out Win32Rect lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref Win32MonitorInfo lpmi);
#endif

    private void InvalidateWindowsWindowHandle()
    {
        RemoveWindowCloseHook();
        _cachedBackendWindowHandle = IntPtr.Zero;
        _cachedWindowsWindowHandle = IntPtr.Zero;
    }

    private IntPtr GetGameWindowHandle()
    {
        var backendWindowHandle = Window.Handle;
        if (_cachedWindowsWindowHandle == IntPtr.Zero ||
            _cachedBackendWindowHandle != backendWindowHandle ||
            !IsWindow(_cachedWindowsWindowHandle))
        {
            _cachedBackendWindowHandle = backendWindowHandle;
            _cachedWindowsWindowHandle = GetWindowsNativeHandle(backendWindowHandle);
        }

        EnsureWindowCloseHookForHandle(_cachedWindowsWindowHandle);
        return _cachedWindowsWindowHandle;
    }

    private void EnsureWindowCloseHookForHandle(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero || !IsWindow(hwnd) || hwnd == _windowCloseSubclassHandle)
            return;

        RemoveWindowCloseHook();
        if (SetWindowSubclass(hwnd, _windowCloseSubclassProc, WindowCloseSubclassId, UIntPtr.Zero))
        {
            _windowCloseSubclassHandle = hwnd;
            Program.LogRuntime("WINDOW_CLOSE_HOOK_INSTALLED");
        }
        else
        {
            Program.LogRuntime($"WINDOW_CLOSE_HOOK_INSTALL_FAILED win32={Marshal.GetLastWin32Error()}");
        }
    }

    private bool IsWindowInputActive()
    {
        // When a native modal dialog is open, its controls own user input. Prevent
        // the game loop from consuming clicks or keys if it happens to keep updating
        // while the dialog's own message loop is running.
        if (Volatile.Read(ref _nativeDialogDepth) > 0)
            return false;

        // On Windows, check the actual foreground window. MonoGame's IsActive can
        // briefly lag during activation changes, and a same-process debug console
        // must not count as the game window being active.
        if (!OperatingSystem.IsWindows())
            return IsActive;

        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
            return false;

        // The debug console belongs to this process too, but it is a separate
        // top-level window and must not inherit the game's input-active state.
        IntPtr gameWindow;
        try
        {
            gameWindow = GetGameWindowHandle();
        }
        catch
        {
            return false;
        }
        if (gameWindow == IntPtr.Zero)
            return IsActive;
        if (foreground != gameWindow)
            return false;

        return !IsIconic(foreground);
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // SkinVideoPlayer holds the shared effect statically. Clear that
            // reference before ContentManager tears the effect/device down.
            SkinVideoPlayer.SetSharedYuvSpriteEffect(null);
            _skinVideoYuvEffect = null;

            // Backup for shutdown paths where the normal Exiting event was not
            // raised (for example, a failure during Draw or window teardown).
            CaptureEditorRecoveryCheckpoint("game_dispose", finalAttempt: true);
            RemoveWindowCloseHook();
#if TSC_NATIVE_BACKEND
            PhysicalKeyboard.Shutdown();
#endif
            Interlocked.Exchange(ref _pendingNativeWindowCloseRequest, 0);
            if (ReferenceEquals(_currentInstance, this))
                _currentInstance = null;
#if !TSC_ANDROID && !TSC_NATIVE_BACKEND
            OpenALAudioDeviceRecovery.Stop();
#endif
            _quickSaveFrozenFrame?.Dispose();
            _quickSaveFrozenFrame = null;
            _quickSaveFrameCaptureAttempted = false;
            _playfield?.Dispose();
            _chartEditorLoadPlayfield?.Dispose();
            _songSelect?.Dispose();
            _transitionRuntime?.Dispose();
            _mainMenuRuntime?.Dispose();
            _editorMenuRuntime?.Dispose();
            _settingsMenuRuntime?.Dispose();
#if !TSC_ANDROID
            Window.TextInput -= HandleTextInput;
#endif
            if (_font is not null)
                UnicodeTextRenderer.Dispose(GraphicsDevice);
            _startupPixel?.Dispose();
            _startupSpriteBatch?.Dispose();
            _infoScrollRasterizerState?.Dispose();
            _infoScrollRasterizerState = null;
        }
        base.Dispose(disposing);
    }

    private void UpdateStartup(GameTime gameTime, KeyboardState keyboard)
    {
        switch (_startupScreen)
        {
            case StartupScreen.Menu:
                UpdateMenu(keyboard);
                break;
            case StartupScreen.Info:
                UpdateInfoScreen(keyboard, gameTime);
                break;
            case StartupScreen.SettingsMenu:
                UpdateSettingsMenu(keyboard, gameTime);
                break;
            case StartupScreen.SongSelect:
                UpdateSongSelect(keyboard, gameTime);
                break;
            case StartupScreen.ChartPicker:
                UpdateChartPicker(keyboard);
                break;
            case StartupScreen.ChartEditorSource:
                UpdateChartEditorSourceChooser(keyboard);
                break;
            case StartupScreen.ChartEditorNewChart:
                UpdateChartEditorNewChartPicker(keyboard, gameTime);
                break;
            case StartupScreen.ChartEditorBundleTemplate:
                UpdateChartEditorBundleTemplatePicker(keyboard);
                break;
            case StartupScreen.ChartEditorDifficulty:
                UpdateChartEditorDifficultyPicker(keyboard);
                break;
            case StartupScreen.LoadingTextures:
                LoadPlayfieldForPendingFpk();
                break;
            case StartupScreen.LoadingFpk:
                PreparePendingFpk();
                break;
            case StartupScreen.LoadingAudio:
                LoadPreparedFpk();
                break;
        }
    }

    private void UpdateInfoScreen(KeyboardState keyboard, GameTime gameTime)
    {
        if (!IsWindowInputActive())
            return;

        var viewportWidth = GraphicsDevice.Viewport.Width;
        var viewportHeight = GraphicsDevice.Viewport.Height;
        var infoMargin = Math.Clamp(viewportWidth * 0.045f, 28f, 76f);
        EnsureInfoLines((int)Math.Max(1f, viewportWidth - infoMargin * 2f));
        var logicalLineSpacing = _font is null ? 21f : UnicodeTextRenderer.GetLogicalLineSpacing(_font);
        var contentTop = 116f;
        var contentBottom = viewportHeight - 68f;
        var contentHeight = Math.Max(1.0, contentBottom - contentTop);
        var totalContentHeight = GetInfoContentHeight(logicalLineSpacing);
        _infoScroll.SetMaximum(Math.Max(0.0, totalContentHeight - contentHeight));

        var track = GetInfoScrollTrackBounds(viewportWidth, viewportHeight);
        var interactionTrack = new Rectangle(track.X - 7, track.Y, track.Width + 14, track.Height);
        var mouse = GlobalInput.Mouse;
        var previousMouse = GlobalInput.PreviousMouse;
        var mouseDown = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        var mousePressed = mouseDown && previousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        _infoScroll.HandleScrollbar(mousePressed, mouseDown, mouse.Position.X, mouse.Position.Y,
            interactionTrack, totalContentHeight, contentHeight, minimumThumbSize: 22);
#if TSC_ANDROID
        var infoContentBounds = new Rectangle(
            (int)MathF.Round(infoMargin),
            (int)contentTop,
            Math.Max(1, viewportWidth - (int)MathF.Round(infoMargin * 2f) - 24),
            Math.Max(1, (int)Math.Round(contentHeight)));
        _infoScroll.HandleContentDrag(mousePressed, mouseDown, mouse.Position.X, mouse.Position.Y,
            infoContentBounds, gameTime.ElapsedGameTime.TotalSeconds);
#endif

        var wheelDelta = GlobalInput.Mouse.ScrollWheelValue - GlobalInput.PreviousMouse.ScrollWheelValue;
        if (wheelDelta != 0)
            _infoScroll.HandleWheel(wheelDelta, SmoothScrollHandler.GetWheelPixelsPerNotch(logicalLineSpacing));

        if (KeybindSettings.IsPressed("menu_back") || KeybindSettings.IsPressed("editor_cancel") || Pressed(keyboard, Keys.Escape))
        {
            _startupScreen = StartupScreen.Menu;
            return;
        }
        if (Pressed(keyboard, Keys.PageUp)) _infoScroll.ScrollBy(-contentHeight * 0.85);
        if (Pressed(keyboard, Keys.PageDown)) _infoScroll.ScrollBy(contentHeight * 0.85);
        if (KeybindSettings.IsPressed("menu_up")) _infoScroll.ScrollBy(-logicalLineSpacing);
        if (KeybindSettings.IsPressed("menu_down")) _infoScroll.ScrollBy(logicalLineSpacing);
        if (Pressed(keyboard, Keys.Home)) _infoScroll.SetPosition(0);
        if (Pressed(keyboard, Keys.End)) _infoScroll.SetPosition(_infoScroll.Maximum);

        _infoScroll.Update(gameTime.ElapsedGameTime.TotalSeconds);
        _infoScrollOffset = _infoScroll.Position;
    }

    private double GetInfoContentHeight(float logicalLineSpacing)
    {
        EnsureInfoLineLayout(logicalLineSpacing);
        return _infoTotalContentHeight;
    }

    private void EnsureInfoLineLayout(float logicalLineSpacing)
    {
        if (_infoLayoutLineSpacing.Equals(logicalLineSpacing) && _infoVisualLines.Count > 0)
            return;

        var top = 0.0;
        for (var i = 0; i < _infoVisualLines.Count; i++)
        {
            var line = _infoVisualLines[i];
            var lineHeight = line.IsSpacer ? Math.Max(8f, logicalLineSpacing * 0.45f)
                : line.IsRule ? 12f
                : logicalLineSpacing * line.Scale + 7f;
            _infoVisualLines[i] = line with { Top = top, Height = lineHeight };
            top += lineHeight;
        }

        _infoTotalContentHeight = top;
        _infoLayoutLineSpacing = logicalLineSpacing;
    }

    private int FindFirstInfoLineEndingAfter(double contentOffset)
    {
        var low = 0;
        var high = _infoVisualLines.Count;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            var line = _infoVisualLines[middle];
            if (line.Top + line.Height <= contentOffset)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    private void DrawInfoScreen()
    {
        if (_font is null || _startupPixel is null)
            return;

        var viewport = GraphicsDevice.Viewport;
        var width = viewport.Width;
        var height = viewport.Height;
        var margin = Math.Clamp(width * 0.045f, 28f, 76f);
        var contentLeft = margin;
        var contentWidth = Math.Max(1, width - margin * 2f);
        var contentTop = 116f;
        var contentBottom = height - 68f;
        EnsureInfoLines((int)contentWidth);

        var logicalLineSpacing = UnicodeTextRenderer.GetLogicalLineSpacing(_font);
        var totalContentHeight = GetInfoContentHeight(logicalLineSpacing);
        _infoScroll.SetMaximum(Math.Max(0.0, totalContentHeight - (contentBottom - contentTop)));
        _infoScrollOffset = _infoScroll.Position;

        _startupSpriteBatch!.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.NonPremultiplied);
        const string title = "INFO";
        var titleSize = UnicodeTextRenderer.MeasureString(_font, title);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, title,
            new Vector2(width * 0.5f - titleSize.X * 0.5f, 30f), new Color(244, 197, 27), 0f, Vector2.Zero, 1.35f, SpriteEffects.None, 0f);
        _startupSpriteBatch.Draw(_startupPixel, new Rectangle((int)margin, 80, Math.Max(1, width - (int)(margin * 2f)), 2), new Color(74, 78, 88));
        _startupSpriteBatch.End();

        // Smooth scrolling moves text by fractional pixels. Clip the moving
        // content to its viewport instead of allowing partially visible lines
        // to overlap the fixed title or footer.
        _infoScrollRasterizerState ??= new RasterizerState
        {
            ScissorTestEnable = true,
            CullMode = CullMode.None
        };
        var previousScissor = GraphicsDevice.ScissorRectangle;
        GraphicsDevice.ScissorRectangle = new Rectangle(
            viewport.X + (int)MathF.Floor(contentLeft),
            viewport.Y + (int)MathF.Floor(contentTop),
            Math.Max(1, (int)MathF.Ceiling(contentWidth)),
            Math.Max(1, (int)MathF.Ceiling(contentBottom - contentTop)));
        _startupSpriteBatch.Begin(samplerState: SamplerState.LinearClamp,
            blendState: BlendState.NonPremultiplied, rasterizerState: _infoScrollRasterizerState);

        // The Markdown is parsed and measured as one complete page. Start drawing
        // at the first line intersecting the viewport instead of rescanning every
        // earlier section on every frame as the scroll offset grows.
        var visibleContentTop = _infoScrollOffset;
        var visibleContentBottom = visibleContentTop + (contentBottom - contentTop);
        var firstVisibleLine = FindFirstInfoLineEndingAfter(visibleContentTop);
        for (var i = firstVisibleLine; i < _infoVisualLines.Count; i++)
        {
            var line = _infoVisualLines[i];
            if (line.Top >= visibleContentBottom)
                break;
            var y = contentTop + (float)(line.Top - visibleContentTop);
            if (line.Top + line.Height > visibleContentTop)
            {
                if (line.IsRule)
                {
                    _startupSpriteBatch.Draw(_startupPixel, new Rectangle((int)contentLeft,
                        (int)(y + 4), (int)contentWidth, 1), new Color(65, 70, 82));
                }
                else if (!line.IsSpacer && line.Text.Length > 0)
                {
                    UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, line.Text,
                        new Vector2(contentLeft, y), line.Color, 0f, Vector2.Zero,
                        line.Scale, SpriteEffects.None, 0f);
                }
            }
        }
        _startupSpriteBatch.End();
        GraphicsDevice.ScissorRectangle = previousScissor;

        _startupSpriteBatch.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.NonPremultiplied);
        var track = GetInfoScrollTrackBounds(width, height);
        if (_infoScroll.Maximum > 0)
            ScrollBarGeometry.Draw(_startupSpriteBatch, _startupPixel, track, _infoScroll.Position,
                _infoScroll.Maximum, totalContentHeight, contentBottom - contentTop,
                new Color(43, 47, 57), new Color(244, 197, 27), minimumThumbSize: 22);
        _startupSpriteBatch.End();
    }

    private static Rectangle GetInfoScrollTrackBounds(int viewportWidth, int viewportHeight)
        => new(viewportWidth - 12, 116, 3, Math.Max(1, viewportHeight - 68 - 116));

    private void EnsureInfoLines(int availableWidth)
    {
        availableWidth = Math.Max(100, availableWidth);
        if (_infoLayoutWidth == availableWidth && _infoVisualLines.Count > 0)
            return;
        _infoLayoutWidth = availableWidth;
        _infoVisualLines.Clear();
        _infoLayoutLineSpacing = -1f;
        _infoTotalContentHeight = 0;
        _infoScroll.Reset();
        _infoScrollOffset = 0;
        _infoScroll.CancelPointer();

        if (_infoMarkdownSource is null)
        {
            try
            {
                using var stream = typeof(Game1).Assembly.GetManifestResourceStream("TSC.info.md");
                if (stream is null)
                    _infoMarkdownSource = "# TSC\n\nThe information page could not be loaded.";
                else
                {
                    using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true);
                    _infoMarkdownSource = reader.ReadToEnd();
                }
            }
            catch (Exception ex)
            {
                Program.LogRuntime($"INFO_MARKDOWN_LOAD_FAILED {ex.Message}");
                _infoMarkdownSource = "# TSC\n\nThe information page could not be loaded.";
            }
        }

        if (_font is null)
            return;

        var baseColor = new Color(220, 224, 232);
        var headingColor = new Color(244, 197, 27);
        var subheadingColor = new Color(185, 207, 245);

        void AddSpacer() => _infoVisualLines.Add(new InfoVisualLine(string.Empty, 1f, baseColor, false, true));
        void AddWrapped(string text, float scale, Color color, string prefix = "", string continuationPrefix = "")
        {
            var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                AddSpacer();
                return;
            }
            var current = prefix + words[0];
            for (var wordIndex = 1; wordIndex < words.Length; wordIndex++)
            {
                var candidate = current + " " + words[wordIndex];
                if (UnicodeTextRenderer.MeasureString(_font, candidate).X * scale <= availableWidth)
                {
                    current = candidate;
                    continue;
                }
                _infoVisualLines.Add(new InfoVisualLine(current, scale, color, false, false));
                current = continuationPrefix + words[wordIndex];
            }
            _infoVisualLines.Add(new InfoVisualLine(current, scale, color, false, false));
        }

        var sourceLines = (_infoMarkdownSource ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var raw in sourceLines)
        {
            var line = raw.TrimEnd();
            if (string.IsNullOrWhiteSpace(line))
            {
                AddSpacer();
                continue;
            }
            var trimmed = line.TrimStart();
            if (Regex.IsMatch(trimmed, @"^(---+|___+|\*\*\*+)$"))
            {
                _infoVisualLines.Add(new InfoVisualLine(string.Empty, 1f, baseColor, true, false));
                continue;
            }

            var heading = Regex.Match(trimmed, @"^(#{1,6})\s+(.*)$");
            if (heading.Success)
            {
                var level = heading.Groups[1].Length;
                var headingText = StripMarkdownInline(heading.Groups[2].Value);
                if (_infoVisualLines.Count > 0 && !_infoVisualLines[^1].IsSpacer)
                    AddSpacer();
                var scale = level == 1 ? 1.45f : level == 2 ? 1.22f : 1.08f;
                AddWrapped(headingText, scale, level == 1 ? headingColor : subheadingColor);
                AddSpacer();
                continue;
            }

            var bullet = Regex.Match(trimmed, @"^[-+*]\s+(.*)$");
            if (bullet.Success)
            {
                AddWrapped(StripMarkdownInline(bullet.Groups[1].Value), 1f, baseColor, "- ", "  ");
                continue;
            }
            var numbered = Regex.Match(trimmed, @"^(\d+\.)\s+(.*)$");
            if (numbered.Success)
            {
                var prefix = numbered.Groups[1].Value + " ";
                AddWrapped(StripMarkdownInline(numbered.Groups[2].Value), 1f, baseColor, prefix, new string(' ', prefix.Length));
                continue;
            }
            if (trimmed.StartsWith("> ", StringComparison.Ordinal))
            {
                AddWrapped(StripMarkdownInline(trimmed[2..]), 1f, new Color(170, 178, 195), "  ", "  ");
                continue;
            }

            AddWrapped(StripMarkdownInline(trimmed), 1f, baseColor);
        }
        while (_infoVisualLines.Count > 0 && _infoVisualLines[^1].IsSpacer)
            _infoVisualLines.RemoveAt(_infoVisualLines.Count - 1);

        // Keep ordinary Markdown on the built-in SpriteFont path. Eagerly preloading
        // every line forces a serial GDI rasterization and GPU texture upload pass
        // whenever the Info page opens. Uncommon Unicode runs can use the renderer's
        // existing lazy fallback only when they are actually drawn.
        EnsureInfoLineLayout(UnicodeTextRenderer.GetLogicalLineSpacing(_font));
    }

    private static string StripMarkdownInline(string text)
    {
        text = Regex.Replace(text, @"!\[([^\]]*)\]\([^)]+\)", "$1");
        text = Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");
        text = text.Replace("**", string.Empty, StringComparison.Ordinal)
            .Replace("__", string.Empty, StringComparison.Ordinal)
            .Replace("~~", string.Empty, StringComparison.Ordinal)
            .Replace("`", string.Empty, StringComparison.Ordinal)
            .Replace("*", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);
        return text;
    }

    private void UpdateMenu(KeyboardState keyboard)
    {
        if (!IsWindowInputActive())
            return;

        TryPromptForMissingFfmpegAtStartup();
        TryPromptForUpdate();
        var mouse = GlobalInput.Mouse;
        var mousePressed = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
                           GlobalInput.PreviousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;

        if (EnsureMainMenuRuntime())
        {
            // The GitHub check runs in the background, so keep this live field
            // refreshed while the main menu is open. This changes the footer from
            // "Checking for updates" to either "Update available" or no text.
            _mainMenuRuntime!.UpdateMainMenuUpdateStatus();
            _mainMenuRuntime.UpdateScreen(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
            _mainMenuRuntime.UpdateUiPointer(
                mouse.Position.X,
                mouse.Position.Y,
                mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed);
            _mainMenuRuntime.Update(1.0 / 60.0);

            if (mousePressed && _mainMenuRuntime.HandleUiPointerPressed(mouse.Position.X, mouse.Position.Y))
            {
                var action = _mainMenuRuntime.ConsumeUiAction();
                if (_mainMenuRuntime.HandleMainMenuScreenAction(action))
                    return;
                HandleMainMenuAction(action);
                return;
            }

            if (Pressed(keyboard, Keys.F10))
            {
                _mainMenuRuntime.Reload();
                return;
            }
        }

        // Skin-owned menu pages get first refusal on keyboard/controller input.
        // If no page consumes the action, the original native selection behavior runs.
        if (KeybindSettings.IsPressed("menu_back") || Pressed(keyboard, Keys.Escape))
        {
            if (_mainMenuRuntime?.HandleMainMenuScreenInput("back") == true)
                return;
        }
        if (KeybindSettings.IsPressed("menu_up"))
        {
            if (_mainMenuRuntime?.HandleMainMenuScreenInput("up") == true)
                return;
        }
        else if (KeybindSettings.IsPressed("menu_left"))
        {
            if (_mainMenuRuntime?.HandleMainMenuScreenInput("left") == true)
                return;
        }
        if (KeybindSettings.IsPressed("menu_left") || KeybindSettings.IsPressed("menu_up"))
        {
            _mainMenuSelectedIndex = (_mainMenuSelectedIndex + MainMenuItemCount - 1) % MainMenuItemCount;
            _mainMenuRuntime?.UpdateMainMenuState(_errorMessage, _mainMenuSelectedIndex);
            return;
        }
        if (KeybindSettings.IsPressed("menu_down"))
        {
            if (_mainMenuRuntime?.HandleMainMenuScreenInput("down") == true)
                return;
        }
        else if (KeybindSettings.IsPressed("menu_right"))
        {
            if (_mainMenuRuntime?.HandleMainMenuScreenInput("right") == true)
                return;
        }
        if (KeybindSettings.IsPressed("menu_right") || KeybindSettings.IsPressed("menu_down"))
        {
            _mainMenuSelectedIndex = (_mainMenuSelectedIndex + 1) % MainMenuItemCount;
            _mainMenuRuntime?.UpdateMainMenuState(_errorMessage, _mainMenuSelectedIndex);
            return;
        }
        if (KeybindSettings.IsPressed("menu_confirm"))
        {
            if (_mainMenuRuntime?.HandleMainMenuScreenInput("confirm") == true)
                return;
            ActivateMainMenuItem(_mainMenuSelectedIndex);
            return;
        }

        // Keep the old C# mouse hitboxes only as a fallback if mainMenu.lua could
        // not be loaded. A working Lua menu owns the hitboxes completely.
        if (_mainMenuRuntime is null || !_mainMenuRuntime.IsLoaded)
        {
            var activatePlay = mousePressed && PlayButtonBounds().Contains(mouse.Position);
#if TSC_ANDROID
            var activateOpen = false;
#else
            var activateOpen = mousePressed && ChartEditorButtonBounds().Contains(mouse.Position);
#endif
            var activateSettings = mousePressed && SettingsButtonBounds().Contains(mouse.Position);
            var activateInfo = mousePressed && InfoButtonBounds().Contains(mouse.Position);
            var activateExit = mousePressed && ExitButtonBounds().Contains(mouse.Position);

            if (activatePlay)
            {
                BeginMainMenuPlayTransition();
                return;
            }

            if (activateOpen)
            {
                OpenChartEditorSourcePicker();
                return;
            }

            if (activateSettings)
            {
                _mainMenuSelectedIndex = MainMenuSettingsIndex;
                _startupScreen = StartupScreen.SettingsMenu;
                return;
            }

            if (activateInfo)
            {
                _mainMenuSelectedIndex = MainMenuInfoIndex;
                _startupScreen = StartupScreen.Info;
                _infoScroll.Reset();
                _infoScrollOffset = 0;
                return;
            }

            if (activateExit)
            {
                Exit();
                return;
            }
        }
    }

    private void TryPromptForMissingFfmpegAtStartup()
    {
        if (_ffmpegStartupPromptChecked)
            return;

        // Only Windows has the built-in FFmpeg Essentials downloader. Check the
        // same resolver used by actions so an environment variable, PATH entry,
        // existing executable, or bundled archive prevents an unnecessary prompt.
        _ffmpegStartupPromptChecked = true;
        if (!OperatingSystem.IsWindows() || FfmpegExecutableResolver.FindExecutable() is not null)
            return;

        Program.LogRuntime("FFMPEG_MISSING_STARTUP_PROMPT");
        var result = ShowFfmpegPrompt("use TSC's audio and media conversion features");
        if (result.Installed)
            Program.LogRuntime("FFMPEG_STARTUP_INSTALL_SUCCEEDED");
        else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            Program.LogRuntime($"FFMPEG_STARTUP_INSTALL_FAILED error={result.ErrorMessage}");
    }

    private void TryPromptForUpdate()
    {
        if (_updatePromptShown || !UpdateCheckService.ShouldPromptAutomatically)
            return;

        // Allow one frame for the main-menu footer to render "Update available"
        // before opening the confirmation dialog.
        if (_updateAvailableFrames++ == 0)
            return;

        _updatePromptShown = true;
        PromptToInstallUpdate();
    }

    private void PromptToInstallUpdate()
    {
        if (!UpdateCheckService.UpdateAvailable)
            return;

        var latestTag = UpdateCheckService.LatestTag ?? "a newer version";
        var result = ShowNativeMessageBox(
            $"A new TSC version ({latestTag}) is available.\n\nUpdate now? The game will close while the updater downloads and installs the update.",
            "TSC update available",
            System.Windows.Forms.MessageBoxButtons.YesNo,
            System.Windows.Forms.MessageBoxIcon.Information);

        if (result != System.Windows.Forms.DialogResult.Yes)
        {
            Program.LogRuntime($"UPDATE_INSTALL declined latest={latestTag}");
            return;
        }

        try
        {
            Program.LogRuntime($"UPDATE_INSTALL requested current={GameVersion.Current} latest={latestTag}");
            var installRoot = UserDataPaths.GameRootDirectory;
            _ = UpdateRunnerLauncher.StartTemporaryHost(
                AppContext.BaseDirectory,
                installRoot,
                UpdateCheckService.RepositoryName,
                GameVersion.Current,
                Environment.ProcessId);
            Program.LogRuntime("UPDATE_INSTALL updater_started");
            Exit();
        }
        catch (Exception ex)
        {
            Program.LogRuntime($"UPDATE_INSTALL failed: {ex}");
            ShowNativeMessageBox(
                $"Could not start the updater: {ex.Message}",
                "TSC updater error",
                System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }
    }

    private void HandleMainMenuAction(SkinUiAction? action)
    {
        if (action is null)
            return;

        switch (action.Name.Trim().ToLowerInvariant())
        {
            case "play":
                // Mouse activation must commit the same selected index as keyboard
                // navigation before the source menu is hidden by the transition.
                _mainMenuSelectedIndex = 0;
                _mainMenuRuntime?.UpdateMainMenuState(_errorMessage, _mainMenuSelectedIndex);
                BeginMainMenuPlayTransition();
                break;
            case "chart_editor":
            case "open_fpk": // Backward compatibility with older menu scripts.
#if !TSC_ANDROID
                _mainMenuSelectedIndex = 1;
                _mainMenuRuntime?.UpdateMainMenuState(_errorMessage, _mainMenuSelectedIndex);
                OpenChartEditorSourcePicker();
#endif
                break;
            case "settings":
                _mainMenuSelectedIndex = MainMenuSettingsIndex;
                _mainMenuRuntime?.UpdateMainMenuState(_errorMessage, _mainMenuSelectedIndex);
                _startupScreen = StartupScreen.SettingsMenu;
                break;
            case "info":
                _mainMenuSelectedIndex = MainMenuInfoIndex;
                _mainMenuRuntime?.UpdateMainMenuState(_errorMessage, _mainMenuSelectedIndex);
                _infoScroll.Reset();
                _infoScrollOffset = 0;
                _startupScreen = StartupScreen.Info;
                break;
            case "exit":
                Exit();
                break;
        }
    }

    private void ActivateMainMenuItem(int index)
    {
#if TSC_ANDROID
        switch (Math.Clamp(index, 0, MainMenuItemCount - 1))
        {
            case 0: BeginMainMenuPlayTransition(); break;
            case MainMenuSettingsIndex:
                _mainMenuSelectedIndex = MainMenuSettingsIndex;
                _startupScreen = StartupScreen.SettingsMenu;
                break;
            case MainMenuInfoIndex:
                _mainMenuSelectedIndex = MainMenuInfoIndex;
                _infoScroll.Reset();
                _infoScrollOffset = 0;
                _startupScreen = StartupScreen.Info;
                break;
            case MainMenuExitIndex: Exit(); break;
        }
#else
        switch (Math.Clamp(index, 0, MainMenuItemCount - 1))
        {
            case 0: BeginMainMenuPlayTransition(); break;
            case 1: OpenChartEditorSourcePicker(); break;
            case MainMenuSettingsIndex:
                _mainMenuSelectedIndex = MainMenuSettingsIndex;
                _startupScreen = StartupScreen.SettingsMenu;
                break;
            case MainMenuInfoIndex:
                _mainMenuSelectedIndex = MainMenuInfoIndex;
                _infoScroll.Reset();
                _infoScrollOffset = 0;
                _startupScreen = StartupScreen.Info;
                break;
            case MainMenuExitIndex: Exit(); break;
        }
#endif
    }

    private bool EnsureMainMenuRuntime()
    {
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        if (_mainMenuRuntime is not null)
        {
            _mainMenuRuntime.UpdateMainMenuState(_errorMessage, _mainMenuSelectedIndex);
            return _mainMenuRuntime.IsLoaded;
        }

        try
        {
            var gameConfigPath = UserDataPaths.GameConfigPath;
            _mainMenuRuntime = new SkinRuntime(
                _skin.SkinDirectory,
                GraphicsDevice,
                "mainMenu.lua",
                _skin.GameConfig,
                gameConfigPath,
                GraphicsDevice.Viewport.Width,
                GraphicsDevice.Viewport.Height,
                skinSparklesEffect: _skinSparklesEffect,
            skinQuad3DEffect: _skinQuad3DEffect);
            _mainMenuRuntime.UpdateMainMenuState(_errorMessage, _mainMenuSelectedIndex);
            return _mainMenuRuntime.IsLoaded;
        }
        catch (Exception ex)
        {
            Program.LogFatal("MAIN_MENU_SKIN_INIT", ex);
            _mainMenuRuntime = null;
            return false;
        }
    }

    private bool EnsureSettingsMenuRuntime()
    {
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        if (_settingsMenuRuntime is not null)
            return _settingsMenuRuntime.IsLoaded;

        try
        {
            var gameConfigPath = UserDataPaths.GameConfigPath;
            _settingsMenuRuntime = new SkinRuntime(
                _skin.SkinDirectory,
                GraphicsDevice,
                "settingsMenu.lua",
                _skin.GameConfig,
                gameConfigPath,
                GraphicsDevice.Viewport.Width,
                GraphicsDevice.Viewport.Height,
                skinSparklesEffect: _skinSparklesEffect,
                skinQuad3DEffect: _skinQuad3DEffect);
            _settingsMenuRuntime.SetUiScrollHandlerResolver(id => id switch
            {
                "settings_keybind_scrollbar" => _keybindScrollState,
                "settings_skin_dropdown_scrollbar" => _skinDropdownScrollState,
                "settings_skin_scrollbar" => _settingsSkinScrollState,
                _ => null
            });
            return _settingsMenuRuntime.IsLoaded;
        }
        catch (Exception ex)
        {
            Program.LogFatal("SETTINGS_MENU_SKIN_INIT", ex);
            _settingsMenuRuntime = null;
            return false;
        }
    }

    private void UpdateSettingsMenu(KeyboardState keyboard, GameTime gameTime)
    {
        if (!IsWindowInputActive())
            return;

        if (!EnsureSettingsMenuRuntime() || _settingsMenuRuntime is null || !_settingsMenuRuntime.IsLoaded)
        {
            UpdateFallbackSettingsMenu(keyboard);
            return;
        }

        var mouse = GlobalInput.Mouse;
        var previousMouse = GlobalInput.PreviousMouse;
        var mousePressed = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
                           previousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        var mouseDown = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        var wheelDelta = mouse.ScrollWheelValue - previousMouse.ScrollWheelValue;
        var logicalLineSpacing = _font is null ? 21.0 : UnicodeTextRenderer.GetLogicalLineSpacing(_font);
        var wheelPixelsPerNotch = SmoothScrollHandler.GetWheelPixelsPerNotch(logicalLineSpacing);
        var dropdownWheelConsumed = wheelDelta != 0 &&
            _settingsMenuRuntime.HandleUiScrollWheel(mouse.Position.X, mouse.Position.Y,
                wheelDelta, wheelPixelsPerNotch);
        var settingsRowsForScroll = KeybindSettings.GetUiRows(_keybindCategory, _keybindEditorSubcategory);
        var keybindScrollMetrics = GetSettingsKeybindScrollMetrics(settingsRowsForScroll.Count);
        _keybindScrollState.SetMaximum(Math.Max(0.0, keybindScrollMetrics.ContentExtent - keybindScrollMetrics.ViewportExtent));
        var skinSettingsScrollMetrics = GetSettingsSkinScrollMetrics(
            GraphicsDevice.Viewport.Height, _settingsMenuRuntime.GetSkinSettingsContentRowCount());
        _settingsSkinScrollState.SetMaximum(Math.Max(0.0,
            skinSettingsScrollMetrics.ContentExtent - skinSettingsScrollMetrics.ViewportExtent));

        var skinRowHeight = 46.0;
        var skinRowGap = 6.0;
        var skinRowPitch = skinRowHeight + skinRowGap;
        var skinVisibleRowLimit = Math.Max(1, (int)Math.Floor((Math.Max(skinRowHeight, GraphicsDevice.Viewport.Height - 180.0) + skinRowGap) / skinRowPitch));
        var skinVisibleRows = Math.Min(_availableSettingsSkins.Count, skinVisibleRowLimit);
        var skinContentExtent = _availableSettingsSkins.Count > 0
            ? _availableSettingsSkins.Count * skinRowPitch - skinRowGap
            : 0.0;
        var skinViewportExtent = skinVisibleRows > 0
            ? skinVisibleRows * skinRowHeight + (skinVisibleRows - 1) * skinRowGap
            : 0.0;
        _skinDropdownScrollState.SetMaximum(Math.Max(0.0, skinContentExtent - skinViewportExtent));

        if (Pressed(keyboard, Keys.F10))
            _settingsMenuRuntime.Reload();

        var handlingKeybindCapture = _keybindCaptureAction is not null;
        if (handlingKeybindCapture)
        {
            var down = PhysicalKeyboard.DownScancodes();
            var newlyPressed = PhysicalKeyboard.NewlyPressedScancodes();
            var escapeDown = PhysicalKeyboard.IsDown(41);
            _keybindEscapeHoldSeconds = escapeDown ? _keybindEscapeHoldSeconds + gameTime.ElapsedGameTime.TotalSeconds : 0;
            if (_keybindEscapeHoldSeconds >= 2.0)
            {
                ResetKeybindCapture();
                _keybindEscapeHoldSeconds = 0;
                down = Array.Empty<int>();
                newlyPressed = Array.Empty<int>();
                handlingKeybindCapture = false;
            }

            // The click that opens a slot is not itself the chosen mouse binding.
            // First wait for all input to be released, then show the candidate chord
            // live as keys/buttons are pressed and confirm it on the final release.
            if (_keybindCaptureAction is null) { }
            else if (!_keybindCaptureArmed)
            {
                _keybindCapturePreview = down.Length == 0 ? "PRESS KEYS / MOUSE" : "RELEASE TO ARM";
                if (down.Length == 0)
                    _keybindCaptureArmed = true;
            }
            else if (down.Length == 0)
            {
                if (_keybindPendingScancodes.Length > 0)
                {
                    KeybindSettings.SetSlot(_keybindCaptureAction!, _keybindCaptureSlot, _keybindPendingScancodes);
                    ResetKeybindCapture();
                }
                else
                {
                    _keybindCapturePreview = "PRESS KEYS / MOUSE";
                }
            }
            else
            {
                // Keep released members of a candidate chord visible while another
                // member (usually Shift/Ctrl/Alt) remains held. This makes sequential
                // chord entry easy to understand before final release confirms it.
                _keybindCapturePreview = KeybindSettings.FormatSlot(
                    _keybindPendingScancodes.Concat(down).Distinct().ToArray());
                if (_keybindPendingScancodes.Length == 0 && newlyPressed.Length > 0)
                {
                    // A modifier by itself is a valid binding. If another key is
                    // pressed before release, it becomes a modifier combination.
                    _keybindPendingScancodes = down.Distinct().ToArray();
                }
                else if (_keybindPendingScancodes.Length > 0 &&
                         _keybindPendingScancodes.Any(scan => PhysicalKeyboard.IsDown(scan)) &&
                         newlyPressed.Length > 0)
                {
                    // Extend a chord only while at least one key already in the
                    // candidate is still held. Sequential taps remain separate.
                    _keybindPendingScancodes = _keybindPendingScancodes
                        .Concat(down)
                        .Distinct()
                        .ToArray();
                }
            }
        }

        if (!handlingKeybindCapture && _keybindCaptureAction is null && _settingsKeybindsOpen)
        {
            if (wheelDelta != 0 && !dropdownWheelConsumed)
                _keybindScrollState.HandleWheel(wheelDelta, wheelPixelsPerNotch);
            if (KeybindSettings.IsPressed("menu_up"))
                _keybindScrollState.ScrollBy(-keybindScrollMetrics.RowPitch);
            else if (KeybindSettings.IsPressed("menu_down"))
                _keybindScrollState.ScrollBy(keybindScrollMetrics.RowPitch);
        }
        else if (_settingsSkinDropdownOpen)
        {
            if (wheelDelta != 0 && !dropdownWheelConsumed)
                _skinDropdownScrollState.HandleWheel(wheelDelta, wheelPixelsPerNotch);
        }
        else if (string.Equals(_settingsTab, "skin", StringComparison.OrdinalIgnoreCase))
        {
            if (wheelDelta != 0 && !dropdownWheelConsumed)
                _settingsSkinScrollState.HandleWheel(wheelDelta, wheelPixelsPerNotch);
            if (KeybindSettings.IsPressed("menu_up"))
                _settingsSkinScrollState.ScrollBy(-skinSettingsScrollMetrics.RowPitch);
            else if (KeybindSettings.IsPressed("menu_down"))
                _settingsSkinScrollState.ScrollBy(skinSettingsScrollMetrics.RowPitch);
        }

        _keybindScrollState.Update(gameTime.ElapsedGameTime.TotalSeconds);
        _skinDropdownScrollState.Update(gameTime.ElapsedGameTime.TotalSeconds);
        _settingsSkinScrollState.Update(gameTime.ElapsedGameTime.TotalSeconds);
        _keybindScroll = _keybindScrollState.Position;
        _settingsSkinDropdownScroll = _skinDropdownScrollState.Position;
        _settingsSkinScroll = _settingsSkinScrollState.Position;

        if (!handlingKeybindCapture && _keybindCaptureAction is null && _settingsEditingKey is not null)
        {
            if (KeybindSettings.IsTextFieldCommitPressed() || Pressed(keyboard, Keys.Enter))
            {
                CommitSettingsValueEdit();
                return;
            }
            _settingsTextEditor.HandleKeyDown(keyboard, _previousKeyboard, AllowSettingsCharacter, gameTime.ElapsedGameTime.TotalSeconds);
            _settingsEditingText = _settingsTextEditor.Text;
        }

        var settingsTextMetrics = _settingsEditingKey is null
            ? (TextWidth: 0f, CaretOffset: 0f, SelectionOffset: 0f, SelectionWidth: 0f)
            : GetSettingsEditorTextMetrics();
        try
        {
            _settingsMenuRuntime.UpdateSettingsMenuState(
                _settingsEditingKey,
                _settingsEditingText,
                _skin?.SkinName ?? "Default",
                _availableSettingsSkins,
                _settingsSkinDropdownOpen,
                _settingsSkinDropdownScroll,
                KeybindSettings.GetUiRows(_keybindCategory, _keybindEditorSubcategory),
                _settingsKeybindsOpen,
                _keybindCaptureAction,
                _keybindCaptureSlot,
                _keybindScroll,
                _settingsTextEditor.Caret,
                _settingsTextEditor.SelectionStart,
                _settingsTextEditor.SelectionEnd,
                settingsTextMetrics.TextWidth,
                settingsTextMetrics.CaretOffset,
                settingsTextMetrics.SelectionOffset,
                settingsTextMetrics.SelectionWidth,
                _keybindCategory,
                _keybindEditorSubcategory,
                _keybindCapturePreview,
                _settingsTab,
                _graphicsApiRelaunchConfirmOpen,
                GetGraphicsApiRelaunchConfirmationMessage(),
                _settingsSkinScroll);

            _settingsMenuRuntime.UpdateScreen(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
            _settingsMenuRuntime.UpdateUiPointer(mouse.Position.X, mouse.Position.Y, mouseDown);
            _settingsMenuRuntime.Update(1.0 / 60.0);
        }
        catch (Exception ex)
        {
            Program.LogFatal("SETTINGS_MENU_SKIN_UPDATE", ex);
            UpdateFallbackSettingsMenu(keyboard);
            return;
        }

        if (!_settingsMenuRuntime.IsLoaded)
        {
            UpdateFallbackSettingsMenu(keyboard);
            return;
        }

        if (_graphicsApiRelaunchConfirmOpen)
        {
            if (KeybindSettings.IsPressed("menu_back") || Pressed(keyboard, Keys.Escape))
            {
                CancelGraphicsApiRelaunch();
                return;
            }
            if (KeybindSettings.IsPressed("menu_confirm") || Pressed(keyboard, Keys.Enter))
            {
                ConfirmGraphicsApiRelaunch();
                return;
            }
        }

        if (!handlingKeybindCapture && _keybindCaptureAction is null && !_settingsKeybindsOpen &&
            _settingsEditingKey is null && !_graphicsApiRelaunchConfirmOpen)
        {
            if (KeybindSettings.IsPressed("menu_back") || Pressed(keyboard, Keys.Escape))
            {
                if (_settingsMenuRuntime.HandleSettingsMenuScreenInput("back"))
                    return;
                ReturnToMainMenuFromSettings();
                return;
            }
            if (KeybindSettings.IsPressed("menu_up") && _settingsMenuRuntime.HandleSettingsMenuScreenInput("up")) return;
            if (KeybindSettings.IsPressed("menu_down") && _settingsMenuRuntime.HandleSettingsMenuScreenInput("down")) return;
            if (KeybindSettings.IsPressed("menu_left") && _settingsMenuRuntime.HandleSettingsMenuScreenInput("left")) return;
            if (KeybindSettings.IsPressed("menu_right") && _settingsMenuRuntime.HandleSettingsMenuScreenInput("right")) return;
            if (KeybindSettings.IsPressed("menu_confirm") && _settingsMenuRuntime.HandleSettingsMenuScreenInput("confirm")) return;
        }

        if (mousePressed)
        {
            if (handlingKeybindCapture || _keybindCaptureAction is not null)
                return;
            var hit = _settingsMenuRuntime.HandleUiPointerPressed(mouse.Position.X, mouse.Position.Y);
            var action = hit ? _settingsMenuRuntime.ConsumeUiAction() : null;
            HandleSettingsMenuAction(action, mouse.Position.X, mouse.Position.Y);
            return;
        }

        if (ReferenceEquals(_mouseSelectingTextInput, _settingsTextEditor))
        {
            if (mouseDown)
            {
                UpdateTextInputMouseSelection(mouse.Position.X);
                return;
            }
            ClearTextInputMouseSelection(_settingsTextEditor);
        }

        if (_mouseSelectingTextInput is null && mouseDown && previousMouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
            _settingsMenuRuntime.HandleUiPointerDrag(mouse.Position.X, mouse.Position.Y))
        {
            HandleSettingsMenuAction(_settingsMenuRuntime.ConsumeUiAction(), mouse.Position.X, mouse.Position.Y);
        }
    }

    private void DrawFallbackSettingsMenu()
    {
        if (_font is null || _startupPixel is null || _startupSpriteBatch is null)
            return;

        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        var viewport = GraphicsDevice.Viewport;
        var width = viewport.Width;
        var height = viewport.Height;
        var panelWidth = Math.Min(1000, Math.Max(320, width - 48));
        var panelLeft = (width - panelWidth) / 2;
        var rowHeight = Math.Clamp((int)(height * 0.045f), 30, 50);
        var gap = Math.Clamp((int)(height * 0.005f), 3, 6);
        var rowWidth = Math.Min(850, panelWidth - 40);
        var rowLeft = (width - rowWidth) / 2;
        var labels = GetFallbackSettingsLabels();
        var totalRowsHeight = labels.Length * rowHeight + (labels.Length - 1) * gap;
        var titleY = Math.Max(24, (int)(height * 0.055f));
        var listTop = Math.Max(titleY + 70, (height - totalRowsHeight) / 2 + 20);
        if (listTop + totalRowsHeight > height - 60)
            listTop = Math.Max(titleY + 62, height - 60 - totalRowsHeight);

        _startupSpriteBatch!.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.NonPremultiplied);
        _startupSpriteBatch.Draw(_startupPixel!, new Rectangle(0, 0, width, height), new Color(9, 12, 18));
        _startupSpriteBatch.Draw(_startupPixel!, new Rectangle(panelLeft, titleY + 38, panelWidth, 2), new Color(72, 78, 91));
        const string title = "SETTINGS";
        var titleSize = UnicodeTextRenderer.MeasureString(_font, title);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, title,
            new Vector2((width - titleSize.X) * 0.5f, titleY), new Color(244, 197, 27));

        var mouse = GlobalInput.Mouse;
        var config = _skin.GameConfig;
        for (var i = 0; i < labels.Length; i++)
        {
            var row = new Rectangle(rowLeft, listTop + i * (rowHeight + gap), rowWidth, rowHeight);
            var hovered = row.Contains(mouse.Position);
            var selected = i == _fallbackSettingsSelectedIndex;
            var fill = selected || hovered ? new Color(44, 48, 57) : new Color(25, 29, 37);
            _startupSpriteBatch.Draw(_startupPixel!, row, fill);
            if (selected || hovered)
                _startupSpriteBatch.Draw(_startupPixel!, new Rectangle(row.X, row.Y, 4, row.Height), new Color(244, 197, 27));

            var label = labels[i];
            var value = GetFallbackSettingsValue(i, config);
            var color = selected || hovered ? Color.White : new Color(187, 195, 208);
            var labelSize = UnicodeTextRenderer.MeasureString(_font, label);
            var labelScale = Math.Min(1f, Math.Max(0.65f, (row.Height - 8f) / Math.Max(1f, labelSize.Y)));
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, label,
                new Vector2(row.X + 18, row.Center.Y - labelSize.Y * labelScale * 0.5f), color,
                0f, Vector2.Zero, labelScale, SpriteEffects.None, 0f);
            var valueSize = UnicodeTextRenderer.MeasureString(_font, value);
            var valueScale = Math.Min(1f, Math.Max(0.65f, (row.Height - 8f) / Math.Max(1f, valueSize.Y)));
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, value,
                new Vector2(row.Right - 18 - valueSize.X * valueScale, row.Center.Y - valueSize.Y * valueScale * 0.5f),
                selected ? new Color(244, 197, 27) : new Color(153, 164, 181),
                0f, Vector2.Zero, valueScale, SpriteEffects.None, 0f);
        }

        var hint = "UP/DOWN: SELECT    LEFT/RIGHT: CHANGE    CONFIRM: CHANGE    BACK: RETURN";
        var hintSize = UnicodeTextRenderer.MeasureString(_font, hint);
        var hintScale = Math.Min(0.85f, Math.Max(0.55f, (width - 24f) / Math.Max(1f, hintSize.X)));
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, hint,
            new Vector2((width - hintSize.X * hintScale) * 0.5f, height - hintSize.Y * hintScale - 16f),
            new Color(130, 140, 157), 0f, Vector2.Zero, hintScale, SpriteEffects.None, 0f);
        _startupSpriteBatch.End();
    }

    private static string NextGraphicsApi(string? current)
        => GameConfig.NormalizeGraphicsApi(current) switch
        {
            "DesktopGL" => "DesktopVK",
            "DesktopVK" => "WindowsDX12",
            _ => "DesktopGL"
        };

    private void SetGraphicsApiSetting(string requestedApi)
    {
        var config = _skin?.GameConfig;
        if (config is null)
            return;

        var previousApi = config.GraphicsApi;
        config.GraphicsApi = GameConfig.NormalizeGraphicsApi(requestedApi);
        try
        {
            SkinConfigStore.SaveGameConfig(UserDataPaths.GameConfigPath, config);
            var apiName = GetGraphicsApiDisplayName(config.GraphicsApi);
            _errorMessage = $"Graphics API set to {apiName}. Leave Settings to restart TSC.";
        }
        catch (Exception ex)
        {
            config.GraphicsApi = previousApi;
            _errorMessage = $"Could not save graphics API: {ex.Message}";
            Program.LogFatal("GRAPHICS_API_SAVE", ex);
        }
    }

    private static string GetGraphicsApiDisplayName(string? value)
        => GameConfig.NormalizeGraphicsApi(value) switch
        {
            "DesktopVK" => "Vulkan",
            "WindowsDX12" => "Direct3D 12",
            _ => "OpenGL"
        };

    private string GetFallbackSettingsValue(int index, GameConfig config)
        => index switch
        {
            0 => $"{config.ScrollSpeedScale:0.00}x",
            1 => GameConfig.NormalizeScrollMode(config.ScrollMode).ToUpperInvariant(),
            2 => $"{config.MusicVolume * 100:0}%",
            3 => $"{config.TapVolume * 100:0}%",
            4 => $"{config.LinkVolume * 100:0}%",
            5 => $"{config.LaneSwitchVolume * 100:0}%",
            6 => $"{config.MetronomeVolume * 100:0}%",
            7 => config.MaxFrameRate <= 0 ? "DEFAULT" : $"{config.MaxFrameRate} FPS",
            8 => config.VSync ? "ON" : "OFF",
            9 => GameConfig.NormalizeGaugeType(config.Gauge).ToUpperInvariant(),
            10 => GameConfig.NormalizeDisplayMode(config.DisplayMode).ToUpperInvariant(),
            11 => GameConfig.NormalizeGraphicsApi(config.GraphicsApi) switch
            {
                "DesktopVK" => "VULKAN",
                "WindowsDX12" => "DIRECT3D 12",
                _ => "OPENGL"
            },
            12 => string.IsNullOrWhiteSpace(config.Skin) ? "Default" : config.Skin,
#if !TSC_ANDROID
            13 => UpdateCheckService.IsChecking ? "CHECKING..." : "CHECK NOW",
            14 when UpdateCheckService.UpdateAvailable => "UPDATE NOW",
#endif
            _ => "OPEN"
        };

    private void UpdateFallbackSettingsMenu(KeyboardState keyboard)
    {
        var mouse = GlobalInput.Mouse;
        var previousMouse = GlobalInput.PreviousMouse;
        var mousePressed = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
                           previousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;

        if (Pressed(keyboard, Keys.F10) && _settingsMenuRuntime is not null)
        {
            _settingsMenuRuntime.Reload();
            if (_settingsMenuRuntime.IsLoaded)
                return;
        }

        if (KeybindSettings.IsPressed("menu_back") || Pressed(keyboard, Keys.Escape))
        {
            ReturnToMainMenuFromSettings();
            return;
        }

        var labels = GetFallbackSettingsLabels();
        _fallbackSettingsSelectedIndex = Math.Clamp(_fallbackSettingsSelectedIndex, 0, labels.Length - 1);
        if (KeybindSettings.IsPressed("menu_up"))
            _fallbackSettingsSelectedIndex = (_fallbackSettingsSelectedIndex + labels.Length - 1) % labels.Length;
        else if (KeybindSettings.IsPressed("menu_down"))
            _fallbackSettingsSelectedIndex = (_fallbackSettingsSelectedIndex + 1) % labels.Length;

        if (mousePressed)
        {
            var width = GraphicsDevice.Viewport.Width;
            var height = GraphicsDevice.Viewport.Height;
            var rowHeight = Math.Clamp((int)(height * 0.045f), 30, 50);
            var gap = Math.Clamp((int)(height * 0.005f), 3, 6);
            var rowWidth = Math.Min(850, Math.Max(280, width - 88));
            var rowLeft = (width - rowWidth) / 2;
            var totalRowsHeight = labels.Length * rowHeight + (labels.Length - 1) * gap;
            var titleY = Math.Max(24, (int)(height * 0.055f));
            var listTop = Math.Max(titleY + 70, (height - totalRowsHeight) / 2 + 20);
            if (listTop + totalRowsHeight > height - 60)
                listTop = Math.Max(titleY + 62, height - 60 - totalRowsHeight);
            for (var i = 0; i < labels.Length; i++)
            {
                var bounds = new Rectangle(rowLeft, listTop + i * (rowHeight + gap), rowWidth, rowHeight);
                if (!bounds.Contains(mouse.Position)) continue;
                _fallbackSettingsSelectedIndex = i;
                if (i == labels.Length - 1)
                    ReturnToMainMenuFromSettings();
#if !TSC_ANDROID
                else if (UpdateCheckService.UpdateAvailable && i == labels.Length - 2)
                    PromptToInstallUpdate();
                else if (i == 13)
                    UpdateCheckService.CheckNow();
#endif
                else
                    AdjustFallbackSettings(mouse.Position.X < bounds.Center.X ? -1 : 1);
                return;
            }
        }

        if (KeybindSettings.IsPressed("menu_left"))
            AdjustFallbackSettings(-1);
        else if (KeybindSettings.IsPressed("menu_right") || KeybindSettings.IsPressed("menu_confirm"))
            AdjustFallbackSettings(1);
    }

    private void AdjustFallbackSettings(int direction)
    {
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        var config = _skin.GameConfig;
        direction = direction < 0 ? -1 : 1;

        switch (_fallbackSettingsSelectedIndex)
        {
            case 0:
                config.ScrollSpeedScale = Math.Clamp(config.ScrollSpeedScale + direction * 0.25f, 0.25f, 9.0f);
                break;
            case 1:
                config.ScrollMode = string.Equals(GameConfig.NormalizeScrollMode(config.ScrollMode), "mmod", StringComparison.OrdinalIgnoreCase) ? "xmod" : "mmod";
                break;
            case 2:
                config.MusicVolume = Math.Clamp(config.MusicVolume + direction * 0.05f, 0f, 1f);
                break;
            case 3:
                config.TapVolume = Math.Clamp(config.TapVolume + direction * 0.05f, 0f, 1f);
                break;
            case 4:
                config.LinkVolume = Math.Clamp(config.LinkVolume + direction * 0.05f, 0f, 1f);
                break;
            case 5:
                config.LaneSwitchVolume = Math.Clamp(config.LaneSwitchVolume + direction * 0.05f, 0f, 1f);
                break;
            case 6:
                config.MetronomeVolume = Math.Clamp(config.MetronomeVolume + direction * 0.05f, 0f, 1f);
                break;
            case 7:
            {
                var current = GameConfig.NormalizeMaxFrameRate(config.MaxFrameRate);
                var currentIndex = Array.IndexOf(FallbackFrameRateOptions, current);
                if (currentIndex < 0)
                {
                    currentIndex = Array.FindIndex(FallbackFrameRateOptions, value => value >= current);
                    if (currentIndex < 0) currentIndex = FallbackFrameRateOptions.Length - 1;
                }
                config.MaxFrameRate = FallbackFrameRateOptions[Math.Clamp(currentIndex + direction, 0, FallbackFrameRateOptions.Length - 1)];
                break;
            }
            case 8:
                config.VSync = !config.VSync;
                break;
            case 9:
                config.Gauge = string.Equals(GameConfig.NormalizeGaugeType(config.Gauge), "hard", StringComparison.OrdinalIgnoreCase) ? "easy" : "hard";
                break;
            case 10:
            {
                var current = GameConfig.NormalizeDisplayMode(config.DisplayMode);
                var modes = new[] { "windowed", "borderless", "fullscreen" };
                var index = Array.FindIndex(modes, value => string.Equals(value, current, StringComparison.OrdinalIgnoreCase));
                var next = modes[(Math.Max(0, index) + (direction > 0 ? 1 : modes.Length - 1)) % modes.Length];
                ApplyDisplayMode(next, persistConfiguration: true);
                ApplyMaxFrameRateConfig();
                return;
            }
            case 11:
            {
                var previousApi = config.GraphicsApi;
                config.GraphicsApi = NextGraphicsApi(config.GraphicsApi);
                if (!SaveFallbackSettings())
                    config.GraphicsApi = previousApi;
                else
                {
                    var apiName = GetGraphicsApiDisplayName(config.GraphicsApi);
                    _errorMessage = $"Graphics API set to {apiName}. Leave Settings to restart TSC.";
                }
                return;
            }
#if !TSC_ANDROID
            case 13:
                UpdateCheckService.CheckNow();
                return;
            case 14 when UpdateCheckService.UpdateAvailable:
                PromptToInstallUpdate();
                return;
#endif
            case 12:
            {
                var skins = GetAvailableSkinNames();
                if (skins.Count == 0) return;
                var current = Array.FindIndex(skins.ToArray(), value => string.Equals(value, config.Skin, StringComparison.OrdinalIgnoreCase));
                var next = skins[(Math.Max(0, current) + (direction > 0 ? 1 : skins.Count - 1)) % skins.Count];
                if (string.Equals(next, config.Skin, StringComparison.OrdinalIgnoreCase)) return;
                config.Skin = next;
                SaveFallbackSettings();
                ReloadActiveSkinFromSettings();
                return;
            }
#if TSC_ANDROID
            case 13:
#else
            case 14 when !UpdateCheckService.UpdateAvailable:
            case 15:
#endif
                ReturnToMainMenuFromSettings();
                return;
            default:
                return;
        }

        SaveFallbackSettings();
    }

    private bool SaveFallbackSettings()
    {
        try
        {
            if (_skin is not null)
                SkinConfigStore.SaveGameConfig(UserDataPaths.GameConfigPath, _skin.GameConfig);
            _appliedMaxFrameRate = int.MinValue;
            _appliedVSync = null;
            ApplyMaxFrameRateConfig();
            return true;
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not save settings: {ex.Message}";
            Program.LogFatal("FALLBACK_SETTINGS_SAVE", ex);
            return false;
        }
    }

    private (double ContentExtent, double ViewportExtent, double RowPitch) GetSettingsKeybindScrollMetrics(int rowCount)
    {
        // Mirror settingsMenu.lua's keybind-list geometry, but keep the shared
        // handler's position in pixels rather than row units.
        var panelTop = string.Equals(_keybindCategory, "editor", StringComparison.OrdinalIgnoreCase) ? 146 : 110;
        var panelHeight = Math.Max(260, GraphicsDevice.Viewport.Height - panelTop - 92 - 20);
        const double rowViewTop = 60.0;
        const double rowGap = 5.0;
        const double rowHeight = 48.0;
        const double rowPitch = rowHeight + rowGap;
        var rowViewBottom = panelHeight - 20.0;
        var viewportExtent = Math.Max(1.0, rowViewBottom - rowViewTop);
        var contentExtent = rowCount > 0 ? rowCount * rowPitch - rowGap : 0.0;
        return (contentExtent, viewportExtent, rowPitch);
    }

    private static (double ContentExtent, double ViewportExtent, double RowPitch) GetSettingsSkinScrollMetrics(int viewportHeight, int contentRowCount)
    {
        // Keep this geometry in sync with settingsMenu.lua. Each category header
        // and each declared setting occupies one row; both columns share a scroll.
        const double panelTop = 176.0;
        const double panelBottomPadding = 115.0;
        const double panelPadding = 24.0;
        const double rowGap = 7.0;
        const double baseRowHeight = 66.0;
        const double sizingRowCount = 10.0;
        var safeContentRowCount = Math.Max(0, contentRowCount);
        var panelRowCount = Math.Max(14, safeContentRowCount);

        var availablePanelHeight = Math.Max(1.0, viewportHeight - panelTop - panelBottomPadding);
        var rowHeight = Math.Min(baseRowHeight, Math.Max(24.0,
            (availablePanelHeight - panelPadding * 2.0 - rowGap * (sizingRowCount - 1.0)) / sizingRowCount));
        var panelHeight = Math.Min(panelPadding * 2.0 + rowHeight * panelRowCount + rowGap * (panelRowCount - 1.0),
            availablePanelHeight);
        var viewportExtent = Math.Max(1.0, panelHeight - panelPadding * 2.0);
        var rowPitch = rowHeight + rowGap;
        var contentExtent = safeContentRowCount > 0 ? safeContentRowCount * rowPitch - rowGap : 0.0;
        return (contentExtent, viewportExtent, rowPitch);
    }

    private void ResetKeybindCapture()
    {
        _keybindCaptureAction = null;
        _keybindCaptureSlot = "primary";
        _keybindPendingScancodes = Array.Empty<int>();
        _keybindCaptureArmed = false;
        _keybindCapturePreview = string.Empty;
        _keybindEscapeHoldSeconds = 0;
    }

    private static bool AllowSettingsCharacter(string text, char character)
    {
        if (text.Length >= 16) return false;
        if (char.IsDigit(character)) return true;
        return (character == '.' || character == ',') && !text.Contains('.') && !text.Contains(',');
    }

    private static string SettingsValueInputId(string settingKey) => settingKey switch
    {
        "scroll_speed" => "setting_scroll_speed_value",
        "music_volume" => "setting_music_volume_value",
        "tap_volume" => "setting_tap_volume_value",
        "link_volume" => "setting_link_volume_value",
        "lane_switch_volume" => "setting_lane_switch_volume_value",
        "metronome_volume" => "setting_metronome_volume_value",
        "max_frame_rate" => "setting_max_frame_rate_value",
        _ => string.Empty
    };

    private float MeasureSettingsEditorText(string text) =>
        MeasureTextInputText(text, _settingsMenuRuntime);

    private (float TextWidth, float CaretOffset, float SelectionOffset, float SelectionWidth) GetSettingsEditorTextMetrics()
    {
        var text = _settingsTextEditor.Text;
        var caret = Math.Clamp(_settingsTextEditor.Caret, 0, text.Length);
        var selectionStart = Math.Clamp(_settingsTextEditor.SelectionStart, 0, text.Length);
        var selectionEnd = Math.Clamp(_settingsTextEditor.SelectionEnd, selectionStart, text.Length);
        return (
            MeasureSettingsEditorText(text),
            MeasureSettingsEditorText(text[..caret]),
            MeasureSettingsEditorText(text[..selectionStart]),
            MeasureSettingsEditorText(text[selectionStart..selectionEnd]));
    }

    private static int TextInputCaretFromMouse(
        TextInputController editor,
        Rectangle bounds,
        int mouseX,
        Func<string, float> measureText)
    {
        var text = editor.Text;
        if (text.Length == 0)
            return 0;

        var textWidth = measureText(text);
        var textLeft = bounds.X + (bounds.Width - textWidth) * 0.5f;
        var clickOffset = Math.Max(0f, mouseX - textLeft);
        var previousWidth = 0f;
        for (var index = 1; index <= text.Length; index++)
        {
            var nextWidth = measureText(text[..index]);
            if (clickOffset < (previousWidth + nextWidth) * 0.5f)
                return index - 1;
            previousWidth = nextWidth;
        }
        return text.Length;
    }

    private float MeasureTextInputText(string text, SkinRuntime? runtime)
    {
        const float textSize = 16f;
        var measured = runtime?.MeasureTextWidthForUi(text, "Roboto-Medium.ttf", textSize) ?? 0f;
        if (measured > 0f || string.IsNullOrEmpty(text))
            return measured;
        if (_font is null)
            return text.Length * textSize * 0.55f;

        var referenceHeight = UnicodeTextRenderer.MeasureString(_font, "Ag").Y;
        var fallbackWidth = UnicodeTextRenderer.MeasureString(_font, text).X;
        return fallbackWidth * (textSize / Math.Max(1f, referenceHeight));
    }

    private void BeginTextInputMouseSelection(
        TextInputController editor,
        Rectangle bounds,
        int mouseX,
        Func<string, float> measureText,
        Action<string> onTextChanged,
        Func<bool> isActive)
    {
        editor.SetCaret(TextInputCaretFromMouse(editor, bounds, mouseX, measureText), extendSelection: false);
        _mouseSelectingTextInput = editor;
        _mouseSelectingTextBounds = bounds;
        _mouseSelectingTextMeasure = measureText;
        _mouseSelectingTextChanged = onTextChanged;
        _mouseSelectingTextIsActive = isActive;
    }

    private void UpdateTextInputMouseSelection(int mouseX)
    {
        var editor = _mouseSelectingTextInput;
        var measureText = _mouseSelectingTextMeasure;
        if (editor is null || measureText is null)
            return;

        if (GlobalInput.Mouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed ||
            _mouseSelectingTextIsActive?.Invoke() == false)
        {
            ClearTextInputMouseSelection(editor);
            return;
        }

        editor.SetCaret(TextInputCaretFromMouse(editor, _mouseSelectingTextBounds, mouseX, measureText),
            extendSelection: true);
        _mouseSelectingTextChanged?.Invoke(editor.Text);
    }

    private void ClearTextInputMouseSelection(TextInputController? editor = null)
    {
        if (editor is not null && !ReferenceEquals(_mouseSelectingTextInput, editor))
            return;
        _mouseSelectingTextInput = null;
        _mouseSelectingTextBounds = Rectangle.Empty;
        _mouseSelectingTextMeasure = null;
        _mouseSelectingTextChanged = null;
        _mouseSelectingTextIsActive = null;
    }

    private void HandleSettingsMenuAction(SkinUiAction? action, int mouseX = 0, int mouseY = 0)
    {
        if (action is null || _settingsMenuRuntime is null)
        {
            CommitSettingsValueEdit();
            ClearTextInputMouseSelection(_settingsTextEditor);
            return;
        }

        var name = action.Name.Trim().ToLowerInvariant();
        if (name == "cancel_graphics_api_relaunch")
        {
            CancelGraphicsApiRelaunch();
            return;
        }
        if (name == "confirm_graphics_api_relaunch")
        {
            ConfirmGraphicsApiRelaunch();
            return;
        }
        if (name == "edit_setting_value")
        {
            var settingKey = action.Value as string;
            if (string.IsNullOrWhiteSpace(settingKey))
                return;

            if (!string.Equals(_settingsEditingKey, settingKey, StringComparison.OrdinalIgnoreCase))
            {
                CommitSettingsValueEdit();
                _settingsEditingKey = settingKey;
                _settingsTextEditor.Begin(GetSettingsValueForEditing(settingKey));
                _settingsTextEditor.Focus();
                _settingsEditingText = _settingsTextEditor.Text;
            }
            var inputId = SettingsValueInputId(settingKey);
            if (_settingsMenuRuntime.TryGetUiInputBounds(inputId, out var bounds) ||
                _settingsMenuRuntime.TryGetUiButtonBounds(inputId, out bounds))
            {
                BeginTextInputMouseSelection(
                    _settingsTextEditor,
                    bounds,
                    mouseX,
                    MeasureSettingsEditorText,
                    text => _settingsEditingText = text,
                    () => _settingsEditingKey is not null);
            }
            else
            {
                _settingsTextEditor.SetCaret(_settingsTextEditor.Text.Length, extendSelection: false);
                ClearTextInputMouseSelection();
            }
            return;
        }

        if (_settingsMenuRuntime.HandleSettingsMenuScreenAction(action))
            return;

#if !TSC_ANDROID
        if (name == "check_for_updates")
        {
            UpdateCheckService.CheckNow();
            _settingsTab = "updates";
            return;
        }

        if (name == "install_update")
        {
            PromptToInstallUpdate();
            return;
        }
#endif

        CommitSettingsValueEdit();
        ClearTextInputMouseSelection(_settingsTextEditor);

        if (name == "back_main_menu")
        {
            ReturnToMainMenuFromSettings();
            return;
        }

        if (name == "set_settings_tab" && action.Value is string settingsTab &&
            settingsTab is "general" or "audio" or "display" or "skin" or "updates")
        {
            _settingsTab = settingsTab;
            _settingsSkinDropdownOpen = false;
            _settingsSkinScrollState.Reset();
            _settingsSkinScroll = 0;
            return;
        }

        if (name == "open_keybinds")
        {
            _settingsKeybindsOpen = true;
            _keybindCategory = "navigation";
            _keybindEditorSubcategory = "file";
            _keybindScrollState.Reset();
            _keybindScroll = 0;
            _settingsSkinDropdownOpen = false;
            return;
        }
        if (name == "keybind_tab_navigation" || name == "keybind_tab_gameplay" || name == "keybind_tab_editor")
        {
            _keybindCategory = name == "keybind_tab_gameplay" ? "gameplay" :
                name == "keybind_tab_editor" ? "editor" : "navigation";
            _keybindScrollState.Reset();
            _keybindScroll = 0;
            ResetKeybindCapture();
            return;
        }
        if (name == "keybind_editor_subcategory" && action.Value is string subcategory)
        {
            if (subcategory is "file" or "editing" or "view" or "selection" or "note_tools" or "edit_tools" or "tempo" or "panels" or "debug")
            {
                _keybindEditorSubcategory = subcategory;
                _keybindScrollState.Reset();
                _keybindScroll = 0;
                ResetKeybindCapture();
            }
            return;
        }
        if (name == "close_keybinds")
        {
            _settingsKeybindsOpen = false;
            _keybindScrollState.Reset();
            _keybindScroll = 0;
            ResetKeybindCapture();
            return;
        }
        if (name == "reset_keybind" && action.Value is string resetValue)
        {
            var parts = resetValue.Split('|', 2);
            if (parts.Length == 2)
                KeybindSettings.ResetSlot(parts[0], parts[1]);
            ResetKeybindCapture();
            return;
        }
        if (name == "clear_keybind" && action.Value is string clearValue)
        {
            var parts = clearValue.Split('|', 2);
            if (parts.Length == 2)
                KeybindSettings.ClearSlot(parts[0], parts[1]);
            ResetKeybindCapture();
            return;
        }
        if (name == "capture_keybind" && action.Value is string captureValue)
        {
            var parts = captureValue.Split('|', 2);
            if (parts.Length == 2)
            {
                ResetKeybindCapture();
                _keybindCaptureAction = parts[0];
                _keybindCaptureSlot = string.Equals(parts[1], "secondary", StringComparison.OrdinalIgnoreCase) ? "secondary" : "primary";
            }
            return;
        }

        if (name == "toggle_skin_display" && action.Value is string skinDisplaySetting)
        {
            _settingsMenuRuntime.ToggleSkinDisplaySetting(skinDisplaySetting);
            return;
        }

        if (name == "cycle_skin_choice" && action.Value is string skinChoiceSetting)
        {
            if (_settingsMenuRuntime.CycleSkinDisplayChoice(skinChoiceSetting))
                ReloadActiveSkinFromSettings();
            return;
        }
        const string setSkinChoicePrefix = "set_skin_choice:";
        if (name.StartsWith(setSkinChoicePrefix, StringComparison.Ordinal) &&
            action.Value is string selectedSkinChoice)
        {
            var settingId = name[setSkinChoicePrefix.Length..];
            if (_settingsMenuRuntime.SetSkinDisplayChoice(settingId, selectedSkinChoice))
                ReloadActiveSkinFromSettings();
            return;
        }

        if (name == "toggle_vsync")
        {
            var enabled = _skin?.GameConfig.VSync ?? false;
            _settingsMenuRuntime.SetGameSetting("vsync", !enabled);
            return;
        }

        if (name == "set_display_mode" && action.Value is string selectedDisplayMode)
        {
            ApplyDisplayMode(GameConfig.NormalizeDisplayMode(selectedDisplayMode), persistConfiguration: true);
            return;
        }

        if (name == "toggle_display_mode")
        {
            var currentMode = GameConfig.NormalizeDisplayMode(_skin?.GameConfig.DisplayMode ?? _appliedDisplayMode);
            var nextMode = currentMode switch
            {
                "windowed" => "borderless",
                "borderless" => "fullscreen",
                _ => "windowed"
            };
            ApplyDisplayMode(nextMode, persistConfiguration: true);
            return;
        }

        if (name == "set_graphics_api" && action.Value is string selectedGraphicsApi)
        {
            SetGraphicsApiSetting(selectedGraphicsApi);
            return;
        }
        if (name == "set_early_late_judgement_threshold" && action.Value is string earlyLateThreshold)
        {
            _settingsMenuRuntime.SetGameSetting("early_late_judgement_threshold", earlyLateThreshold);
            return;
        }

        if (name == "set_timing_offset_judgement_threshold" && action.Value is string timingOffsetThreshold)
        {
            _settingsMenuRuntime.SetGameSetting("timing_offset_judgement_threshold", timingOffsetThreshold);
            return;
        }


        if (name == "toggle_graphics_api")
        {
            var config = _skin?.GameConfig;
            if (config is not null)
                SetGraphicsApiSetting(NextGraphicsApi(config.GraphicsApi));
            return;
        }

        if (name == "toggle_gauge")
        {
            var gauge = _skin?.GameConfig.Gauge ?? "hard";
            _settingsMenuRuntime.SetGameSetting("gauge", string.Equals(gauge, "hard", StringComparison.OrdinalIgnoreCase) ? "easy" : "hard");
            return;
        }

        if (name == "toggle_scroll_mode")
        {
            var mode = _skin?.GameConfig.ScrollMode ?? "xmod";
            _settingsMenuRuntime.SetGameSetting("scroll_mode", string.Equals(GameConfig.NormalizeScrollMode(mode), "mmod", StringComparison.OrdinalIgnoreCase) ? "xmod" : "mmod");
            return;
        }

        if (name == "toggle_skin_dropdown")
        {
            _settingsSkinDropdownOpen = !_settingsSkinDropdownOpen;
            if (_settingsSkinDropdownOpen)
            {
                _skinDropdownScrollState.Reset();
                _settingsSkinDropdownScroll = 0;
                _availableSettingsSkins = GetAvailableSkinNames();
            }
            return;
        }

        if (name == "scroll_skin_dropdown")
        {
            // Preserve the legacy action's row-based value while the handler itself
            // stores a continuous pixel offset.
            _skinDropdownScrollState.SetPosition(action.Value is double scrollValue
                ? scrollValue * 52.0
                : _settingsSkinDropdownScroll);
            return;
        }
        if (name == "keybinds.scroll_to")
        {
            // Preserve the legacy action's row-based value while the handler itself
            // stores a continuous pixel offset.
            _keybindScrollState.SetPosition(action.Value is double keybindValue
                ? keybindValue * 53.0
                : _keybindScroll);
            return;
        }

        if (name == "close_skin_dropdown")
        {
            _settingsSkinDropdownOpen = false;
            _skinDropdownScrollState.Reset();
            _settingsSkinDropdownScroll = 0;
            return;
        }

        if (name == "select_skin" && action.Value is string selectedSkin)
        {
            _settingsSkinDropdownOpen = false;
            _skinDropdownScrollState.Reset();
            _settingsSkinDropdownScroll = 0;
            var available = GetAvailableSkinNames();
            if (!available.Contains(selectedSkin, StringComparer.OrdinalIgnoreCase))
                return;

            if (!string.Equals(_skin?.SkinName, selectedSkin, StringComparison.OrdinalIgnoreCase))
            {
                if (_settingsMenuRuntime.SetGameSetting("skin", selectedSkin))
                    ReloadActiveSkinFromSettings();
            }
            return;
        }

        const string skinSettingPrefix = "set_skin_setting_";
        if (name.StartsWith(skinSettingPrefix, StringComparison.OrdinalIgnoreCase) &&
            action.Value is double skinValue && double.IsFinite(skinValue))
        {
            _settingsMenuRuntime.SetSkinDisplayNumber(name[skinSettingPrefix.Length..], skinValue);
            return;
        }

        if (!name.StartsWith("set_", StringComparison.OrdinalIgnoreCase) ||
            action.Value is not double value || !double.IsFinite(value))
            return;

        _settingsMenuRuntime.SetGameSetting(name[4..], value);
    }

    private void ReturnToMainMenuFromSettings()
    {
        CommitSettingsValueEdit();

        var selectedGraphicsApi = GameConfig.NormalizeGraphicsApi(_skin?.GameConfig.GraphicsApi);
        var runningGraphicsApi = GetRunningGraphicsApi();
        var graphicsApiChanged = !string.Equals(selectedGraphicsApi, runningGraphicsApi, StringComparison.OrdinalIgnoreCase);
        if (graphicsApiChanged)
        {
            // Keep Settings open and show the same skin-rendered confirmation used by
            // Song Select and the chart editor. This lets the popup match the active UI theme.
            _graphicsApiRelaunchConfirmOpen = true;
            _settingsSkinDropdownOpen = false;
            _settingsKeybindsOpen = false;
            ResetKeybindCapture();
            return;
        }

        CompleteReturnToMainMenuFromSettings(errorMessage: null);
    }

    private string GetGraphicsApiRelaunchConfirmationMessage()
    {
        var selectedGraphicsApi = GameConfig.NormalizeGraphicsApi(_skin?.GameConfig.GraphicsApi);
        var runningGraphicsApi = GetRunningGraphicsApi();
        var currentName = GetGraphicsApiDisplayName(runningGraphicsApi);
        var selectedName = GetGraphicsApiDisplayName(selectedGraphicsApi);
        return $"Graphics API changed from {currentName} to {selectedName}.\n\nRelaunch TSC now to apply this change?";
    }

    private void CancelGraphicsApiRelaunch()
    {
        if (!_graphicsApiRelaunchConfirmOpen)
            return;

        _graphicsApiRelaunchConfirmOpen = false;
        var selectedName = GetGraphicsApiDisplayName(_skin?.GameConfig.GraphicsApi);
        CompleteReturnToMainMenuFromSettings(
            $"Graphics API set to {selectedName}. Restart TSC to apply it.");
    }

    private void ConfirmGraphicsApiRelaunch()
    {
        if (!_graphicsApiRelaunchConfirmOpen)
            return;

        var selectedGraphicsApi = GameConfig.NormalizeGraphicsApi(_skin?.GameConfig.GraphicsApi);
        _graphicsApiRelaunchConfirmOpen = false;
        try
        {
            StartGraphicsApiRelaunch(selectedGraphicsApi);
            Exit();
        }
        catch (Exception ex)
        {
            Program.LogFatal("GRAPHICS_API_RELAUNCH", ex);
            CompleteReturnToMainMenuFromSettings(
                $"Could not relaunch TSC: {ex.Message}. The selected API is saved; close and start TSC again to apply it.");
        }
    }

    private void CompleteReturnToMainMenuFromSettings(string? errorMessage)
    {
        var shouldReturnToEditor = _returnToEditorFromSettings;
        _graphicsApiRelaunchConfirmOpen = false;
        _settingsSkinDropdownOpen = false;
        _skinDropdownScrollState.Reset();
        _settingsSkinDropdownScroll = 0;
        _settingsKeybindsOpen = false;
        ResetKeybindCapture();
        _keybindScrollState.Reset();
        _keybindScroll = 0;

        _errorMessage = errorMessage;
        _startupScreen = shouldReturnToEditor ? StartupScreen.Gameplay : StartupScreen.Menu;
        _returnToEditorFromSettings = false;
        _mainMenuSelectedIndex = MainMenuSettingsIndex;
    }

    private static string GetRunningGraphicsApi()
    {
#if TSC_WINDOWS_DX12
        return "WindowsDX12";
#elif TSC_DESKTOP_VK
        return "DesktopVK";
#else
        return "DesktopGL";
#endif
    }

    private static void StartGraphicsApiRelaunch(string graphicsApi)
    {
        // Installed builds must go through the root launcher. It reads gameConfig.json
        // and starts the matching backend executable; starting this backend executable
        // directly would simply reopen the same graphics API.
        var installRoot = UserDataPaths.GameRootDirectory;
        var launcherPath = Path.Combine(installRoot, "TSC.exe");
        if (File.Exists(launcherPath))
        {
            var launcherStart = new ProcessStartInfo
            {
                FileName = launcherPath,
                WorkingDirectory = installRoot,
                UseShellExecute = false
            };
            _ = Process.Start(launcherStart)
                ?? throw new InvalidOperationException("The TSC launcher could not be started.");
            Program.LogRuntime($"GRAPHICS_API_RELAUNCH_STARTED backend={graphicsApi} launcher=installed");
            return;
        }

#if !TSC_PUBLISH && !TSC_ANDROID
        // Developer builds are started from a backend-specific bin/<backend>/<config>
        // folder. Re-run the project with the selected backend so its package references,
        // content pipeline, and output directory all match the requested API.
        var projectRoot = FindDeveloperProjectRoot();
        if (projectRoot is not null)
        {
            var outputDirectory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            var configuration = outputDirectory.Parent?.Name;
            if (configuration is not ("Debug" or "Release" or "Publish"))
                configuration = "Debug";

            var dotnetHost = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            var start = new ProcessStartInfo
            {
                FileName = string.IsNullOrWhiteSpace(dotnetHost) ? "dotnet" : dotnetHost.Trim('"'),
                WorkingDirectory = projectRoot,
                UseShellExecute = false
            };
            start.ArgumentList.Add("run");
            start.ArgumentList.Add("--no-launch-profile");
            start.ArgumentList.Add("--project");
            start.ArgumentList.Add(Path.Combine(projectRoot, "TSC.csproj"));
            start.ArgumentList.Add("--configuration");
            start.ArgumentList.Add(configuration);
            start.ArgumentList.Add($"--property:TSCBackend={graphicsApi}");

            _ = Process.Start(start)
                ?? throw new InvalidOperationException("The .NET CLI could not be started.");
            Program.LogRuntime($"GRAPHICS_API_RELAUNCH_STARTED backend={graphicsApi} launcher=dotnet configuration={configuration}");
            return;
        }
#endif

        throw new InvalidOperationException(
            "The TSC launcher or developer project could not be found. Start TSC again manually to apply the saved graphics API.");
    }

#if !TSC_PUBLISH && !TSC_ANDROID
    private static string? FindDeveloperProjectRoot()
    {
        DirectoryInfo? directory = new DirectoryInfo(Path.GetFullPath(AppContext.BaseDirectory));
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "TSC.csproj")))
                return directory.FullName;
            directory = directory.Parent;
        }
        return null;
    }
#endif

    private string GetSettingsValueForEditing(string settingKey)
    {
        var config = _skin?.GameConfig;
        if (config is null)
            return string.Empty;

        var value = settingKey switch
        {
            "scroll_speed" => config.ScrollSpeedScale.ToString("0.##", CultureInfo.InvariantCulture),
            "music_volume" => (config.MusicVolume * 100.0f).ToString("0.##", CultureInfo.InvariantCulture),
            "tap_volume" => (config.TapVolume * 100.0f).ToString("0.##", CultureInfo.InvariantCulture),
            "link_volume" => (config.LinkVolume * 100.0f).ToString("0.##", CultureInfo.InvariantCulture),
            "lane_switch_volume" => (config.LaneSwitchVolume * 100.0f).ToString("0.##", CultureInfo.InvariantCulture),
            "metronome_volume" => (config.MetronomeVolume * 100.0f).ToString("0.##", CultureInfo.InvariantCulture),
            "max_frame_rate" => config.MaxFrameRate.ToString(CultureInfo.InvariantCulture),
            _ => string.Empty
        };
        return value;
    }

    private void CommitSettingsValueEdit()
    {
        var settingKey = _settingsEditingKey;
        var text = _settingsTextEditor.Text;
        _settingsTextEditor.Commit();
        _settingsEditingKey = null;
        _settingsEditingText = string.Empty;
        ClearTextInputMouseSelection(_settingsTextEditor);

        text = text.Replace(',', '.');
        if (string.IsNullOrWhiteSpace(settingKey) || _settingsMenuRuntime is null ||
            !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !double.IsFinite(value))
            return;

        const string skinSettingKeyPrefix = "skin:";
        if (settingKey.StartsWith(skinSettingKeyPrefix, StringComparison.OrdinalIgnoreCase))
        {
            _settingsMenuRuntime.SetSkinDisplayNumber(settingKey[skinSettingKeyPrefix.Length..], value);
            return;
        }

        if (settingKey == "scroll_speed")
            value = Math.Clamp(value, 0.25, 9.0);
        else if (settingKey is "music_volume" or "tap_volume" or "link_volume" or "lane_switch_volume" or "metronome_volume")
            value = Math.Clamp(value / 100.0, 0.0, 1.0);
        else if (settingKey == "max_frame_rate")
            value = Math.Clamp(value, 0.0, 1000.0);

        _settingsMenuRuntime.SetGameSetting(settingKey, value);
    }

    private IReadOnlyList<string> GetAvailableSkinNames()
    {
        var root = _skin?.RootDirectory;
        if (string.IsNullOrWhiteSpace(root))
            return new[] { "Default" };

        var directory = SkinScriptPathResolver.SkinsDirectory(root);
        try
        {
            var names = Directory.Exists(directory)
                ? Directory.EnumerateDirectories(directory)
                    .Select(path => Path.GetFileName(path))
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : new List<string>();
            if (!names.Contains("Default", StringComparer.OrdinalIgnoreCase))
                names.Insert(0, "Default");
            else
            {
                var defaultIndex = names.FindIndex(name => name.Equals("Default", StringComparison.OrdinalIgnoreCase));
                if (defaultIndex > 0)
                {
                    var defaultName = names[defaultIndex];
                    names.RemoveAt(defaultIndex);
                    names.Insert(0, defaultName);
                }
            }
            return names;
        }
        catch (Exception ex)
        {
            Program.LogSkin($"SETTINGS_SKIN_LIST_FAILED{Environment.NewLine}{ex}");
            return new[] { "Default" };
        }
    }

    private void ReloadActiveSkinFromSettings()
    {
        _settingsEditingKey = null;
        _settingsEditingText = string.Empty;
        _settingsTextEditor.Begin(string.Empty);
        _settingsTextEditor.Blur();
        ClearTextInputMouseSelection(_settingsTextEditor);
        ResetKeybindCapture();
        _settingsKeybindsOpen = false;
        _settingsSkinDropdownOpen = false;
        _skinDropdownScrollState.Reset();
        _settingsSkinDropdownScroll = 0;
        _settingsSkinScrollState.Reset();
        _settingsSkinScroll = 0;
        _settingsMenuRuntime?.Dispose();
        _settingsMenuRuntime = null;
        _mainMenuRuntime?.Dispose();
        _mainMenuRuntime = null;
        _editorMenuRuntime?.Dispose();
        _editorMenuRuntime = null;
        _transitionRuntime?.Dispose();
        _transitionRuntime = null;

        var activeSkin = SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        _skin = activeSkin;
        _availableSettingsSkins = GetAvailableSkinNames();
        PrewarmTransitionRuntime();
        _appliedMaxFrameRate = int.MinValue;
        _appliedVSync = null;
        ApplyMaxFrameRateConfig();

        // The editor remains alive underneath Settings. Its scripts, Lua asset
        // caches, note textures, fonts, and hit sounds all belong to the old skin,
        // so replace those resources without discarding the open chart or edits.
        var playfieldSkinReloadOk = _playfield?.ApplySkinContext(activeSkin) ?? true;
        var loadingPlayfieldSkinReloadOk = true;
        if (_chartEditorLoadPlayfield is not null && !ReferenceEquals(_chartEditorLoadPlayfield, _playfield))
            loadingPlayfieldSkinReloadOk = _chartEditorLoadPlayfield.ApplySkinContext(activeSkin);
        var songSelectSkinReloadOk = _songSelect?.ApplySkinContext(activeSkin.SkinDirectory, activeSkin.GameConfig) ?? true;

        _mainMenuRuntime = null;
        _errorMessage = !playfieldSkinReloadOk || !loadingPlayfieldSkinReloadOk || !songSelectSkinReloadOk
            ? $"Skin '{activeSkin.SkinName}' was selected, but one or more skin components failed to load. Check the runtime log for details."
            : null;
    }

    private bool EnsureEditorMenuRuntime()
    {
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        if (_editorMenuRuntime is not null)
            return _editorMenuRuntime.IsLoaded;

        try
        {
            var gameConfigPath = UserDataPaths.GameConfigPath;
            _editorMenuRuntime = new SkinRuntime(
                _skin.SkinDirectory,
                GraphicsDevice,
                "chartEditorMenu.lua",
                _skin.GameConfig,
                gameConfigPath,
                GraphicsDevice.Viewport.Width,
                GraphicsDevice.Viewport.Height,
                skinSparklesEffect: _skinSparklesEffect,
                skinQuad3DEffect: _skinQuad3DEffect);
            return _editorMenuRuntime.IsLoaded;
        }
        catch (Exception ex)
        {
            Program.LogFatal("EDITOR_MENU_SKIN_INIT", ex);
            _editorMenuRuntime = null;
            return false;
        }
    }

    private bool TryUpdateEditorMenuUi(
        string page,
        string title,
        string hint,
        int selectedIndex,
        IReadOnlyList<(string Label, string Description)> items,
        double rowHeight,
        double rowGap,
        KeyboardState keyboard,
        out SkinUiAction? action)
    {
        action = null;
        if (!EnsureEditorMenuRuntime() || _editorMenuRuntime is null)
        {
            // Allow F10 to recover from a broken or edited script without restarting.
            if (_editorMenuRuntime is not null && Pressed(keyboard, Keys.F10))
                _editorMenuRuntime.Reload();
            return false;
        }

        var width = GraphicsDevice.Viewport.Width;
        var height = GraphicsDevice.Viewport.Height;
        if (Pressed(keyboard, Keys.F10))
            _editorMenuRuntime.Reload();

        _editorMenuRuntime.UpdateStartupMenuState(
            page, title, hint, selectedIndex, items, _errorMessage, rowHeight, rowGap);
        if (string.Equals(page, "new_chart", StringComparison.Ordinal))
            UpdateEditorNewChartMenuRuntimeState();
        _editorMenuRuntime.UpdateScreen(width, height);
        var mouse = GlobalInput.Mouse;
        var previousMouse = GlobalInput.PreviousMouse;
        var wheelDelta = mouse.ScrollWheelValue - previousMouse.ScrollWheelValue;
        var newChartModalOpen = string.Equals(page, "new_chart", StringComparison.Ordinal) &&
            (_chartEditorNewPackDialogOpen || _chartEditorSongFolderNameDialogOpen || _chartEditorUnsortedConfirmOpen);
        if (wheelDelta != 0 && !newChartModalOpen)
        {
            _editorMenuRuntime.HandleUiScrollWheel(
                mouse.Position.X, mouse.Position.Y, wheelDelta,
                TSC.UI.SmoothScrollHandler.DefaultWheelPixelsPerNotch);
        }
        _editorMenuRuntime.UpdateUiPointer(
            mouse.Position.X,
            mouse.Position.Y,
            mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed);
        _editorMenuRuntime.Update(1.0 / 60.0);

        var mousePressed = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
                           GlobalInput.PreviousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        if (mousePressed && _editorMenuRuntime.HandleUiPointerPressed(mouse.Position.X, mouse.Position.Y))
            action = _editorMenuRuntime.ConsumeUiAction();

        return true;
    }

    private static bool TryGetMenuItemIndex(SkinUiAction? action, out int index)
    {
        index = -1;
        if (action is null || !string.Equals(action.Name, "choose_item", StringComparison.OrdinalIgnoreCase) ||
            action.Value is not double value || !double.IsFinite(value))
            return false;

        index = (int)Math.Round(value);
        return index >= 0;
    }

    private void BeginMainMenuPlayTransition()
    {
        _chartEditorMode = false;
        _returnToSongSelectAfterEditor = false;
        _pendingPlayMode = false;
        BeginTransition(
            StartupScreen.Menu,
            StartupScreen.SongSelect,
            "play",
            PrepareSongSelectForTransition);
    }

    private void UpdateSongSelect(KeyboardState keyboard, GameTime gameTime)
    {
        if (_songSelect is null)
        {
            OpenSongSelect();
            return;
        }

        var mouse = GlobalInput.Mouse;
        _songSelect.Update(keyboard, _previousKeyboard, mouse, GlobalInput.PreviousMouse,
            Math.Clamp(gameTime.ElapsedGameTime.TotalSeconds, 0.0, 0.25));
        if (_songSelect.ConsumeEditorRequest(out var editorChartPath))
        {
            // Song Select has already resolved the chosen difficulty to a playable
            // chart path. TSC files use the text loader; extracted TSTS charts use
            // the ARES loader so their parent song.json and shared media are found.
            if (string.IsNullOrWhiteSpace(editorChartPath) || !File.Exists(editorChartPath))
            {
                _songSelect.SetError("No chart file is available for the selected difficulty.");
                return;
            }

            // Keep Song Select alive beneath the outgoing transition. A failed
            // editor load can then reveal the exact same source screen again.
            _returnToSongSelectAfterEditor = true;
            BeginSimpleChartLoad(editorChartPath,
                isTsc: string.Equals(Path.GetExtension(editorChartPath), ".tsc", StringComparison.OrdinalIgnoreCase));
            return;
        }

        var playPath = _songSelect.ConsumePlayRequest();
        if (!string.IsNullOrWhiteSpace(playPath))
        {
            // Capture the resolved images before Song Select is disposed for the
            // gameplay transition. Gameplay Result uses these same paths, so its
            // backdrop does not depend on metadata being rediscovered from a chart.
            var selectedArtwork = _songSelect.GetSelectedArtworkPaths();
            var selectedSongBaseBpm = _songSelect.SelectedSongBaseBpm;
            var autoplay = _songSelect.Autoplay;
            BeginTransition(
                StartupScreen.SongSelect,
                StartupScreen.Gameplay,
                "play",
                () => LoadSongChartFromMenu(playPath, selectedArtwork, autoplay, selectedSongBaseBpm));
        }
    }

    private void OpenSongSelect(bool disposePlayfield = true)
    {
        try
        {
            if (disposePlayfield)
            {
                _playfield?.Dispose();
                _playfield = null;
            }
            _pendingPlayMode = false;
            _errorMessage = null;
            _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
            _songSelect?.Dispose();
            _songSelect = new SongSelectMenu(
                GraphicsDevice, _font!, _skin.SkinDirectory, _skin.GameConfig,
                _skinSparklesEffect, _skinQuad3DEffect,
                UserDataPaths.GameConfigPath);
            _songSelect.Open();
            _startupScreen = StartupScreen.SongSelect;
            Window.Title = "TSC | SONG SELECT";
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not open song select: {ex.Message}";
            _startupScreen = StartupScreen.Menu;
        }
    }

    private void BeginGameplayRetryTransition(StartupScreen from)
    {
        BeginTransition(
            from,
            StartupScreen.Gameplay,
            "retry_gameplay",
            () =>
            {
                if (_playfield is null)
                    return false;

                // This runs only after the outgoing wipe has covered the screen.
                // Retry resets the skin panels to their hidden waiting state before
                // the reveal starts, then the normal gameplay intro opens them.
                _playfield.RetryGameplayForTransition();
                _startupScreen = StartupScreen.Gameplay;
                Window.Title = "TSC | GAMEPLAY";
                return true;
            });
    }

    private bool PrepareSongSelectForTransition()
    {
        try
        {
            _pendingPlayMode = false;
            _preparedFpk = null;
            _pendingFpkPath = null;
            _pendingChartName = null;
            _errorMessage = null;

            // Keep the current Playfield alive until the transition is opaque
            // and Song Select is fully ready. This prevents a failed preparation
            // from destroying the outgoing screen.
            OpenSongSelect(disposePlayfield: false);
            return _startupScreen == StartupScreen.SongSelect && _songSelect is not null;
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not prepare song select: {ex.Message}";
            return false;
        }
    }

    private void CommitSongSelectTransition()
    {
        _playfield?.CommitGameplayResultTransition();
        _playfield?.Dispose();
        _playfield = null;
        _pendingPlayMode = false;
        _preparedFpk = null;
        _pendingFpkPath = null;
        _pendingChartName = null;
        _errorMessage = null;
        Window.Title = "TSC | SONG SELECT";
    }

    private void BeginReturnToSongSelectTransition()
    {
        BeginTransition(
            _startupScreen,
            StartupScreen.SongSelect,
            "return_to_song_select",
            PrepareSongSelectForTransition,
            CommitSongSelectTransition);
    }

    private void CloseSongSelect()
    {
        BeginTransition(
            StartupScreen.SongSelect,
            StartupScreen.Menu,
            "return_to_main_menu",
            () => true,
            CommitCloseSongSelect);
    }

    private void CommitCloseSongSelect()
    {
        _songSelect?.Dispose();
        _songSelect = null;
        _errorMessage = null;
        Window.Title = "TSC";
    }

    private bool LoadSongChartFromMenu(string path, (string? AlbumPath, string? AlbumBigPath) selectedArtwork, bool autoplay, double selectedSongBaseBpm)
    {
        try
        {
            _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
            _playfield?.Dispose();
            _playfield = new Playfield(GraphicsDevice, _font!, _skin, _laneLineEffect!, _skinSparklesEffect, _skinQuad3DEffect);
            _playfield.ConfigureMenuPlayMode(true, autoplay);
            _playfield.SetSongBaseBpm(selectedSongBaseBpm);
            _playfield.SetScoreRecordPath(path);
            _playfield.OpenFpkRequested += HandlePlayfieldOpenFpk;
            _playfield.OpenAresRequested += HandlePlayfieldOpenAres;
            if (string.Equals(Path.GetExtension(path), ".tsc", StringComparison.OrdinalIgnoreCase))
                _playfield.LoadTsc(path);
            else
                _playfield.LoadChart(path);
            _playfield.SetResultArtworkPaths(selectedArtwork.AlbumPath, selectedArtwork.AlbumBigPath);
            // Song Select may have been opened before the window was resized.
            // Re-run the same renderConfig + Lua reload path used by F10 after
            // the chart is loaded, so gameplay starts with the current viewport.
            _playfield.ReloadSkinForCurrentViewport();
            // Keep the decorative cards hidden while the PREPARING screen fades
            // away. The playfield starts its intro only after that transition ends.
            _playfield.OnGameplayPreparing();

            _songSelect?.Dispose();
            _songSelect = null;
            _pendingPlayMode = true;
            _errorMessage = null;
            _startupScreen = StartupScreen.Gameplay;
            Window.Title = "TSC | GAMEPLAY";
            return true;
        }
        catch (Exception ex)
        {
            _playfield?.Dispose();
            _playfield = null;
            _errorMessage = $"Song load failed: {ex.Message}";
            // The source menu remains alive beneath this transition. Do not call
            // Open(), which would restart its async initialization and clear the
            // displayed error; just surface the failure in its gallery.
            _songSelect?.SetError(_errorMessage);
            _startupScreen = StartupScreen.SongSelect;
            Window.Title = "TSC | SONG SELECT";
            return false;
        }
    }

    private void BeginTransition(
        StartupScreen from,
        StartupScreen to,
        string reason,
        Func<bool> targetLoader,
        Action? targetCommit = null)
    {
        if (_transitionPhase != TransitionPhase.None)
            return;

        // A mouse click may request a transition before the pointer-up frame is
        // processed. Release all captured controls now so an outgoing button does
        // not remain visually pressed when the source menu is shown again.
        _mainMenuRuntime?.CancelUiPointerInteraction();
        _settingsMenuRuntime?.CancelUiPointerInteraction();
        _editorMenuRuntime?.CancelUiPointerInteraction();
        _songSelect?.CancelUiPointerInteraction();

        EnsureTransitionRuntime();
        if (_transitionRuntime is null || !_transitionRuntime.IsLoaded)
        {
            if (!targetLoader())
                return;
            targetCommit?.Invoke();
            _startupScreen = to;
            // When a transition skin is unavailable there is no fade to overlap
            // with playback. Release the intro hold so the ordinary warm-up and
            // intro path can proceed instead of waiting for a transition that
            // will never run.
            if (to == StartupScreen.Gameplay && !string.Equals(reason, "chart_editor_load", StringComparison.Ordinal))
                _playfield?.ReleaseGameplayIntroTransitionHold();
            return;
        }

        _transitionFromScreen = from;
        _transitionToScreen = to;
        _transitionReason = reason ?? string.Empty;
        _transitionStartedTimestamp = Stopwatch.GetTimestamp();
        _transitionTargetLoadStartedTimestamp = 0;
        _transitionTargetLoader = targetLoader;
        _transitionTargetCommit = targetCommit;
        _transitionTargetStarted = false;
        _transitionElapsed = 0.0;
        _transitionProgress = 0.0;
        _transitionDuration = Math.Max(0.0, _transitionRuntime.GetTransitionDuration("out", 0.35));
        Program.LogRuntime(
            $"TRANSITION_BEGIN from={_transitionFromScreen.ToString().ToLowerInvariant()} " +
            $"to={_transitionToScreen.ToString().ToLowerInvariant()} reason={_transitionReason} " +
            $"outDurationMs={_transitionDuration * 1000.0:0.00}");
        _transitionLoadPending = false;
        _transitionTargetReady = false;
        _transitionError = null;
        _transitionPhase = TransitionPhase.Out;
        _transitionFrameDrawnSinceUpdate = false;
        ResetTransitionClock();
        UpdateTransitionRuntimeState();
    }

    private void EnsureTransitionRuntime()
    {
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        if (_transitionRuntime is not null)
            return;

        var gameConfigPath = UserDataPaths.GameConfigPath;
        _transitionRuntime = new SkinRuntime(
            _skin.SkinDirectory,
            GraphicsDevice,
            "transition.lua",
            _skin.GameConfig,
            gameConfigPath,
            GraphicsDevice.Viewport.Width,
            GraphicsDevice.Viewport.Height,
            skinSparklesEffect: _skinSparklesEffect,
            skinQuad3DEffect: _skinQuad3DEffect);

    }

    private void PrewarmTransitionRuntime()
    {
        try
        {
            ResetDisplayViewport();
            EnsureTransitionRuntime();
            var runtime = _transitionRuntime;
            if (runtime is null || !runtime.IsLoaded || _startupSpriteBatch is null ||
                _startupPixel is null || _font is null)
                return;

            var width = GraphicsDevice.Viewport.Width;
            var height = GraphicsDevice.Viewport.Height;
            if (width <= 0 || height <= 0)
                return;

            runtime.UpdateScreen(width, height);
            runtime.UpdateTransitionState(
                "in", 0.5, 0.15, runtime.GetTransitionDuration("in", 0.35),
                "menu", "gameplay", "chart_editor_load", true, false, 1.0,
                string.Empty, string.Empty);

            var previousTargets = GraphicsDevice.GetRenderTargets();
            var previousViewport = GraphicsDevice.Viewport;
            var previousScissor = GraphicsDevice.ScissorRectangle;
            var previousBlend = GraphicsDevice.BlendState;
            var previousDepth = GraphicsDevice.DepthStencilState;
            var previousRasterizer = GraphicsDevice.RasterizerState;
            var previousSampler0 = GraphicsDevice.SamplerStates[0];
            var previousSampler1 = GraphicsDevice.SamplerStates[1];

            try
            {
                GraphicsDevice.SetRenderTarget(null);
                ResetDisplayViewport();
                GraphicsDevice.Clear(Color.Black);
                var rendered = runtime.RenderDrawCommands(
                    _startupSpriteBatch, _startupPixel, _font, width, height);
                Program.LogRuntime($"TRANSITION_RUNTIME_PREWARM loaded=true rendered={rendered} size={width}x{height}");
                // LoadContent runs before the first presented frame. Clear the
                // temporary warm-up draw so it cannot leak onto the startup menu.
                GraphicsDevice.Clear(new Color(9, 12, 18));
            }
            finally
            {
                if (previousTargets.Length == 0)
                    GraphicsDevice.SetRenderTarget(null);
                else
                    GraphicsDevice.SetRenderTargets(previousTargets);
                GraphicsDevice.Viewport = previousViewport;
                GraphicsDevice.ScissorRectangle = previousScissor;
                GraphicsDevice.BlendState = previousBlend;
                GraphicsDevice.DepthStencilState = previousDepth;
                GraphicsDevice.RasterizerState = previousRasterizer;
                GraphicsDevice.SamplerStates[0] = previousSampler0;
                GraphicsDevice.SamplerStates[1] = previousSampler1;
            }

            runtime.UpdateTransitionState(
                "idle", 0.0, 0.0, 0.0,
                "menu", "menu", string.Empty, false, false, 0.0,
                string.Empty, string.Empty);
        }
        catch (Exception ex)
        {
            // Transition prewarming is an optimization. Keep the normal lazy
            // transition/fallback path available if a custom skin cannot warm.
            Program.LogRuntime($"TRANSITION_RUNTIME_PREWARM_FAILED error={ex}");
        }
    }

    private void BeginTransitionInPhase()
    {
        _transitionElapsed = 0.0;
        _transitionProgress = _transitionDuration <= 0.0 ? 0.0 : 1.0;
        _transitionPhase = TransitionPhase.In;

        // Publish the destination reveal state immediately. Previously the Lua
        // runtime could retain its old opaque hold state until the next update,
        // which made the first destination frame depend on when the runtime was
        // last synchronized (most noticeable on the first editor open).
        ResetTransitionClock();
        UpdateTransitionRuntimeState();
        Program.LogRuntime(
            $"TRANSITION_IN_BEGIN to={_transitionToScreen.ToString().ToLowerInvariant()} " +
            $"reason={_transitionReason} durationMs={_transitionDuration * 1000.0:0.00}");
    }

    private void ResetTransitionClock()
    {
        _transitionLastClockTimestamp = Stopwatch.GetTimestamp();
    }

    private double GetTransitionClockDeltaSeconds(GameTime gameTime)
    {
        var now = Stopwatch.GetTimestamp();
        var previous = _transitionLastClockTimestamp;
        _transitionLastClockTimestamp = now;

        if (previous <= 0)
            return Math.Max(0.0, gameTime.ElapsedGameTime.TotalSeconds);

        var elapsed = Stopwatch.GetElapsedTime(previous, now).TotalSeconds;
        if (!double.IsFinite(elapsed) || elapsed < 0.0)
            return 0.0;

        // Native dialogs and debugger pauses must not consume the transition.
        // Unlike the old 50 ms clamp, this still preserves the full elapsed time
        // at low refresh rates (for example, 30 Hz or 24 Hz).
        return elapsed > 0.25 ? 0.0 : elapsed;
    }

    private void UpdateTransition(GameTime gameTime)
    {
        if (!_transitionFrameDrawnSinceUpdate)
            return;
        _transitionFrameDrawnSinceUpdate = false;

        // The transition advances once per actually drawn frame. Measure the
        // wall-clock interval between those frames rather than using the fixed
        // update step, which can be much shorter than a display frame when the
        // configured FPS limit exceeds the monitor refresh rate.
        var dt = GetTransitionClockDeltaSeconds(gameTime);

        if (_transitionRuntime is null || !_transitionRuntime.IsLoaded)
        {
            if (_transitionPhase != TransitionPhase.None && _transitionReason == "chart_editor_load")
            {
                UpdateFallbackChartEditorTransition(dt);
                return;
            }

            _transitionPhase = TransitionPhase.None;
            return;
        }

        switch (_transitionPhase)
        {
            case TransitionPhase.Out:
                _transitionElapsed += dt;
                _transitionProgress = _transitionDuration <= 0.0
                    ? 1.0
                    : Math.Clamp(_transitionElapsed / _transitionDuration, 0.0, 1.0);
                UpdateTransitionRuntimeState();
                _transitionRuntime.Update(dt);
                if (_transitionProgress >= 1.0)
                {
                    _transitionPhase = TransitionPhase.Hold;
                    _transitionElapsed = 0.0;
                    _transitionProgress = 1.0;
                    _transitionLoadPending = true;
                    UpdateTransitionRuntimeState();
                }
                break;

            case TransitionPhase.Hold:
                if (_transitionLoadPending)
                {
                    _transitionLoadPending = false;
                    var loader = _transitionTargetLoader;
                    _transitionTargetLoadStartedTimestamp = Stopwatch.GetTimestamp();
                    var targetLoaded = loader is not null && loader();
                    if (!targetLoaded)
                    {
                        _transitionError = _errorMessage ?? "Transition target failed to load.";
                        _transitionTargetReady = false;
                        if (_transitionToScreen == StartupScreen.SongSelect)
                        {
                            // The target was only prepared, not committed. Drop
                            // the failed Song Select instance so the source
                            // screen can remain intact underneath the transition.
                            _songSelect?.Dispose();
                            _songSelect = null;
                        }
                        _transitionDuration = Math.Max(0.0, _transitionRuntime.GetTransitionDuration("in", 0.35));
                        _startupScreen = _transitionFromScreen;
                        BeginTransitionInPhase();
                    }
                    else
                    {
                        _transitionTargetStarted = true;
                    }
                }

                // Some targets (currently Song Select) finish their preparation
                // asynchronously. Keep the transition opaque and pump only the
                // destination's loading/initialization work until it reports ready.
                if (_transitionTargetStarted && !_transitionTargetReady)
                    UpdateTransitionTargetPreparation();

                // Gameplay has an additional one-second startup warm-up. Run the
                // real gameplay Update during the opaque transition hold so all
                // gameplay rendering/resources are exercised before the screen
                // is revealed. The transition's PREPARING... overlay remains on
                // top, so the warm-up is completely invisible to the player.
                if (_transitionTargetStarted &&
                    _transitionToScreen == StartupScreen.Gameplay &&
                    _transitionReason != "chart_editor_load" &&
                    !_transitionTargetReady &&
                    _playfield is not null)
                {
                    _playfield.Update(gameTime);
                }

                UpdateTransitionRuntimeState();
                _transitionRuntime.Update(dt);

                if (_transitionTargetStarted && !_transitionTargetReady && IsTransitionTargetFailed())
                {
                    _transitionError = GetTransitionTargetError() ?? "Transition target failed to load.";
                    if (_transitionToScreen == StartupScreen.SongSelect)
                    {
                        _songSelect?.Dispose();
                        _songSelect = null;
                    }
                    _transitionDuration = Math.Max(0.0, _transitionRuntime.GetTransitionDuration("in", 0.35));
                    // Reveal the original screen after a failed preparation,
                    // not the destination that failed to load.
                    _transitionToScreen = _transitionFromScreen;
                    _startupScreen = _transitionFromScreen;
                    BeginTransitionInPhase();
                    if (_transitionReason == "chart_editor_load" &&
                        _transitionFromScreen != StartupScreen.ChartPicker)
                    {
                        _returnToGameplayAfterLoad = false;
                        if (_transitionFromScreen == StartupScreen.SongSelect)
                        {
                            _chartEditorMode = false;
                            _returnToSongSelectAfterEditor = false;
                        }
                    }
                }
                else if (_transitionTargetStarted && IsTransitionTargetReady())
                {
                    Program.LogRuntime(
                        $"TRANSITION_TARGET_READY to={_transitionToScreen.ToString().ToLowerInvariant()} reason={_transitionReason} " +
                        $"elapsedMs={(_transitionStartedTimestamp > 0 ? Stopwatch.GetElapsedTime(_transitionStartedTimestamp).TotalMilliseconds : 0):0.00} " +
                        $"loadMs={(_transitionTargetLoadStartedTimestamp > 0 ? Stopwatch.GetElapsedTime(_transitionTargetLoadStartedTimestamp).TotalMilliseconds : 0):0.00}");
                    _transitionTargetReady = true;
                    _transitionTargetCommit?.Invoke();
                    _startupScreen = _transitionToScreen;
                    _transitionDuration = Math.Max(0.0, _transitionRuntime.GetTransitionDuration("in", 0.35));
                    BeginTransitionInPhase();
                }
                break;

            case TransitionPhase.In:
                _transitionElapsed += dt;
                _transitionProgress = _transitionDuration <= 0.0
                    ? 0.0
                    : Math.Clamp(1.0 - (_transitionElapsed / _transitionDuration), 0.0, 1.0);
                UpdateTransitionRuntimeState();
                _transitionRuntime.Update(dt);
                if (_transitionProgress <= 0.0)
                {
                    Program.LogRuntime(
                        $"TRANSITION_COMPLETE to={_transitionToScreen.ToString().ToLowerInvariant()} reason={_transitionReason} " +
                        $"elapsedMs={(_transitionStartedTimestamp > 0 ? Stopwatch.GetElapsedTime(_transitionStartedTimestamp).TotalMilliseconds : 0):0.00}");
                    _transitionStartedTimestamp = 0;
                    _transitionTargetLoadStartedTimestamp = 0;
                    _transitionPhase = TransitionPhase.None;
                    _transitionTargetLoader = null;
                    _transitionTargetCommit = null;
                    _transitionTargetStarted = false;
                    _transitionError = null;
                    _transitionTargetReady = false;
                    if (_transitionReason == "chart_editor_load" &&
                        !(_transitionToScreen == StartupScreen.ChartPicker &&
                          (_chartEditorLoadKind is ChartEditorLoadKind.FpkPicker or ChartEditorLoadKind.ZipPicker)))
                    {
                        _chartEditorLoadKind = ChartEditorLoadKind.None;
                        _chartEditorLoadSourcePath = null;
                    }
                    _transitionElapsed = 0.0;
                    _transitionProgress = 0.0;
                    UpdateTransitionRuntimeState();
                }
                break;
        }
    }

    private void BeginFallbackChartEditorLoadingTransition(StartupScreen target)
    {
        _transitionFromScreen = _startupScreen;
        _transitionToScreen = target;
        _transitionReason = "chart_editor_load";
        _transitionTargetLoader = StartChartEditorLoadTransition;
        _transitionTargetCommit = null;
        _transitionTargetStarted = false;
        _transitionElapsed = 0.0;
        _transitionProgress = 0.0;
        _transitionDuration = 0.30;
        _transitionLoadPending = false;
        _transitionTargetReady = false;
        _transitionError = null;
        _transitionPhase = TransitionPhase.Out;
        _transitionFrameDrawnSinceUpdate = false;
        ResetTransitionClock();
    }

    private void UpdateFallbackChartEditorTransition(double dt)
    {

        switch (_transitionPhase)
        {
            case TransitionPhase.Out:
                _transitionElapsed += dt;
                _transitionProgress = _transitionDuration <= 0.0
                    ? 1.0
                    : Math.Clamp(_transitionElapsed / _transitionDuration, 0.0, 1.0);
                if (_transitionProgress >= 1.0)
                {
                    _transitionPhase = TransitionPhase.Hold;
                    _transitionElapsed = 0.0;
                    _transitionProgress = 1.0;
                    _transitionLoadPending = true;
                }
                break;

            case TransitionPhase.Hold:
                if (_transitionLoadPending)
                {
                    _transitionLoadPending = false;
                    var loader = _transitionTargetLoader;
                    if (loader is null || !loader())
                    {
                        FailFallbackChartEditorTransition();
                        break;
                    }

                    _transitionTargetStarted = true;
                }

                if (_transitionTargetStarted && !_transitionTargetReady)
                    UpdateTransitionTargetPreparation();

                if (_transitionTargetStarted && IsTransitionTargetFailed())
                {
                    FailFallbackChartEditorTransition();
                }
                else if (_transitionTargetStarted && IsTransitionTargetReady())
                {
                    _transitionTargetReady = true;
                    _transitionTargetCommit?.Invoke();
                    _startupScreen = _transitionToScreen;
                    _transitionDuration = 0.45;
                    BeginTransitionInPhase();
                }
                break;

            case TransitionPhase.In:
                _transitionElapsed += dt;
                _transitionProgress = _transitionDuration <= 0.0
                    ? 0.0
                    : Math.Clamp(1.0 - (_transitionElapsed / _transitionDuration), 0.0, 1.0);
                if (_transitionProgress <= 0.0)
                {
                    _transitionPhase = TransitionPhase.None;
                    _transitionTargetLoader = null;
                    _transitionTargetCommit = null;
                    _transitionTargetStarted = false;
                    _transitionTargetReady = false;
                    _transitionElapsed = 0.0;
                    _transitionProgress = 0.0;
                    if (_transitionReason == "chart_editor_load" &&
                        !(_transitionToScreen == StartupScreen.ChartPicker &&
                          (_chartEditorLoadKind is ChartEditorLoadKind.FpkPicker or ChartEditorLoadKind.ZipPicker)))
                    {
                        _chartEditorLoadKind = ChartEditorLoadKind.None;
                        _chartEditorLoadSourcePath = null;
                    }
                    _transitionError = null;
                    _transitionReason = string.Empty;
                }
                break;
        }
    }

    private void FailFallbackChartEditorTransition()
    {
        _transitionError = _chartEditorLoadError ?? _errorMessage ?? "Chart/editor load failed.";
        _transitionTargetReady = false;
        _transitionTargetStarted = false;
        _transitionDuration = 0.45;
        _transitionToScreen = _transitionFromScreen;
        _startupScreen = _transitionFromScreen;
        BeginTransitionInPhase();

        if (_transitionFromScreen == StartupScreen.SongSelect)
        {
            _chartEditorMode = false;
            _returnToSongSelectAfterEditor = false;
        }
    }

    private void DrawFallbackChartEditorTransitionOverlay()
    {
        if (_font is null || _startupPixel is null || _startupSpriteBatch is null)
            return;

        var width = GraphicsDevice.Viewport.Width;
        var height = GraphicsDevice.Viewport.Height;
        var progress = (float)Math.Clamp(_transitionProgress, 0.0, 1.0);
        var alpha = _transitionPhase switch
        {
            TransitionPhase.Out => (byte)Math.Clamp((int)Math.Round(progress * 255.0), 0, 255),
            TransitionPhase.Hold => (byte)255,
            TransitionPhase.In => (byte)Math.Clamp((int)Math.Round(progress * 255.0), 0, 255),
            _ => (byte)0
        };

        _startupSpriteBatch.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.AlphaBlend);
        _startupSpriteBatch.Draw(_startupPixel, new Rectangle(0, 0, width, height), new Color(0, 0, 0, (int)alpha));

        void DrawCentered(string text, float y, Color color)
        {
            var size = UnicodeTextRenderer.MeasureString(_font, text);
            UnicodeTextRenderer.DrawString(
                _startupSpriteBatch,
                _font,
                text,
                new Vector2(Math.Max(0f, (width - size.X) * 0.5f), y),
                color);
        }

        if (_transitionPhase == TransitionPhase.Out)
        {
            if (progress >= 0.52f)
                DrawCentered("PREPARING...", height * 0.5f, Color.White);
        }
        else if (_transitionPhase == TransitionPhase.Hold)
        {
            DrawCentered("CHART EDITOR", height * 0.5f - 92f, new Color(138, 138, 138));
            DrawCentered(_chartEditorLoadStageLabel, height * 0.5f - 55f, Color.White);

            var barWidth = Math.Max(120, (int)Math.Round(width * 0.42));
            const int barHeight = 14;
            var barX = (width - barWidth) / 2;
            var barY = (int)(height * 0.5f);
            _startupSpriteBatch.Draw(_startupPixel, new Rectangle(barX, barY, barWidth, barHeight), new Color(38, 38, 38));
            var fillWidth = (int)Math.Round(barWidth * Math.Clamp(_chartEditorLoadProgress, 0.0, 1.0));
            if (fillWidth > 0)
                _startupSpriteBatch.Draw(_startupPixel, new Rectangle(barX, barY, Math.Min(barWidth, fillWidth), barHeight), Color.White);

            DrawCentered($"{Math.Clamp((int)Math.Round(_chartEditorLoadProgress * 100.0), 0, 100)}%", barY + 22f, Color.White);
            if (!string.IsNullOrWhiteSpace(_chartEditorLoadItem))
            {
                var item = _chartEditorLoadItem;
                if (item.Length > 90)
                    item = item[^90..];
                DrawCentered(item, barY + 54f, new Color(138, 138, 138));
            }
        }
        else if (_transitionPhase == TransitionPhase.In && !string.IsNullOrWhiteSpace(_transitionError))
        {
            DrawCentered("LOAD FAILED", height * 0.5f - 24f, Color.White);
            var error = _transitionError!;
            error = string.Join(" ", error.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (error.Length > 110)
                error = error[..107] + "...";
            DrawCentered(error, height * 0.5f + 14f, new Color(240, 160, 160));
        }

        _startupSpriteBatch.End();
    }

    private void UpdateTransitionTargetPreparation()
    {
        if (_transitionReason == "chart_editor_load")
        {
            AdvanceChartEditorLoadTransition();
            return;
        }

        if (_transitionToScreen == StartupScreen.SongSelect)
            _songSelect?.UpdateTransitionPreparation();
    }

    private bool IsTransitionTargetReady()
    {
        if (_transitionReason == "chart_editor_load")
            return _chartEditorLoadReady;

        if (_transitionToScreen == StartupScreen.SongSelect)
            return _songSelect?.IsReadyForTransition == true;

        if (_transitionToScreen == StartupScreen.Gameplay)
            return _playfield?.StartupWarmupComplete == true;

        // Other current targets are prepared synchronously by their loader.
        return true;
    }

    private bool IsTransitionTargetFailed()
    {
        if (_transitionReason == "chart_editor_load")
            return _chartEditorLoadFailed;

        if (_transitionToScreen == StartupScreen.SongSelect)
        {
            // Song Select has a C# fallback renderer, so a song-list or skin error
            // is content to display there rather than a failed navigation target.
            return _songSelect is null || !_songSelect.IsOpen;
        }

        return false;
    }

    private string? GetTransitionTargetError()
    {
        if (_transitionReason == "chart_editor_load")
            return _chartEditorLoadError;

        if (_transitionToScreen == StartupScreen.SongSelect)
            return _songSelect?.TransitionLoadError;

        return null;
    }

    private void UpdateTransitionRuntimeState()
    {
        if (_transitionRuntime is null)
            return;

        var phase = _transitionPhase switch
        {
            TransitionPhase.Out => "out",
            TransitionPhase.Hold => "hold",
            TransitionPhase.In => "in",
            _ => "idle"
        };

        var editorChartLoading = _transitionReason == "chart_editor_load";
        var songSelectLoading = _transitionToScreen == StartupScreen.SongSelect;
        var targetLoading = _transitionTargetStarted && !_transitionTargetReady && (songSelectLoading || editorChartLoading);
        var targetProgress = editorChartLoading
            ? _chartEditorLoadProgress
            : songSelectLoading ? (_songSelect?.TransitionLoadProgress ?? 0.0) : (_transitionTargetReady ? 1.0 : 0.0);
        var targetStage = editorChartLoading
            ? _chartEditorLoadStageLabel
            : songSelectLoading ? (_songSelect?.TransitionLoadStage ?? string.Empty) : string.Empty;
        var targetItem = editorChartLoading
            ? _chartEditorLoadItem
            : songSelectLoading ? (_songSelect?.TransitionLoadItem ?? string.Empty) : string.Empty;

        _transitionRuntime.UpdateTransitionState(
            phase,
            _transitionProgress,
            _transitionElapsed,
            _transitionDuration,
            ScreenName(_transitionFromScreen),
            ScreenName(_transitionToScreen),
            _transitionReason,
            _transitionTargetReady,
            targetLoading,
            targetProgress,
            targetStage,
            targetItem,
            _transitionError);

    }

    private static string ScreenName(StartupScreen screen)
        => screen switch
        {
            StartupScreen.Menu => "menu",
            StartupScreen.SettingsMenu => "settings_menu",
            StartupScreen.SongSelect => "song_select",
            StartupScreen.ChartPicker => "chart_picker",
            StartupScreen.ChartEditorSource => "chart_editor_source",
            StartupScreen.ChartEditorNewChart => "chart_editor_new_chart",
            StartupScreen.ChartEditorBundleTemplate => "chart_editor_bundle_template",
            StartupScreen.ChartEditorDifficulty => "chart_editor_difficulty",
            StartupScreen.Gameplay => "gameplay",
            StartupScreen.LoadingTextures => "loading_textures",
            StartupScreen.LoadingFpk => "loading_fpk",
            StartupScreen.LoadingAudio => "loading_audio",
            StartupScreen.GameplayResult => "gameplay_result",
            _ => "unknown"
        };

    private void HandleTextInput(object? sender, TextInputEventArgs e)
    {
        if (_startupScreen == StartupScreen.SettingsMenu && _settingsEditingKey is not null)
        {
            _settingsTextEditor.HandleCharacter(e.Character == ',' ? '.' : e.Character, AllowSettingsCharacter);
            _settingsEditingText = _settingsTextEditor.Text;
            return;
        }

        if (_startupScreen == StartupScreen.ChartEditorNewChart &&
            _chartEditorNewPackDialogOpen && _chartEditorNewPackNameEditing)
        {
            var previousName = _chartEditorNewPackNameEditor.Text;
            _chartEditorNewPackNameEditor.HandleCharacter(e.Character, AllowNewChartFolderNameCharacter);
            _chartEditorNewPackName = _chartEditorNewPackNameEditor.Text;
            if (!string.Equals(previousName, _chartEditorNewPackName, StringComparison.Ordinal))
                _errorMessage = null;
            return;
        }

        if (_startupScreen == StartupScreen.ChartEditorNewChart && _chartEditorSongFolderNameEditing)
        {
            _chartEditorSongFolderNameEditor.HandleCharacter(e.Character, AllowNewChartFolderNameCharacter);
            _chartEditorSongFolderName = _chartEditorSongFolderNameEditor.Text;
            return;
        }

        if (_startupScreen == StartupScreen.SongSelect)
            _songSelect?.HandleTextInput(e);
    }

    private static readonly string[] ChartEditorSourceLabels =
    {
        "New Chart",
        "Open Chart"
    };

    private static readonly string[] ChartEditorSourceDescriptions =
    {
        "Create a blank chart inside a pack, or save it unsorted in the songs folder.",
        "Open a .tsc, .ares, .tsts, or .zip file; the bundle type is detected automatically."
    };

    private void OpenChartEditorSourcePicker()
    {
        ClearChartEditorTextInputMouseSelection();
        _chartEditorMode = true;
        _returnToSongSelectAfterEditor = false;
        _pendingPlayMode = false;
        _returnToGameplayAfterLoad = false;
        _preparedFpk = null;
        _pendingFpkPath = null;
        _pendingTscPath = null;
        _pendingAresPath = null;
        _pendingChartName = null;
        _chartEditorSourceIndex = 0;
        _chartEditorBundleTemplateIndex = 0;
        _chartEditorBundleTemplate = ChartEditorBundleTemplates[0];
        _chartEditorDifficultyIndex = Array.IndexOf(ChartEditorDifficultyNames, "Expert");
        if (_chartEditorDifficultyIndex < 0)
            _chartEditorDifficultyIndex = 0;
        _chartEditorSelectedPackIndex = -1;
        _chartEditorSelectedPackPath = null;
        _chartEditorCustomDestinationFolder = null;
        _chartEditorSongFolderName = string.Empty;
        _chartEditorSongFolderNameEditor.Begin(string.Empty);
        _chartEditorSongFolderNameEditor.Blur();
        _chartEditorSongFolderNameEditing = false;
        _chartEditorSongFolderNameDialogOpen = false;
        _chartEditorNewPackName = string.Empty;
        _chartEditorNewPackNameEditor.Begin(string.Empty);
        _chartEditorNewPackNameEditor.Blur();
        _chartEditorNewPackNameEditing = false;
        _chartEditorNewPackDialogOpen = false;
        _chartEditorWarningIncludesUnsorted = false;
        _chartEditorWarningIncludesUnnamed = false;
        _chartEditorUnsortedConfirmOpen = false;
        _errorMessage = null;
        _startupScreen = StartupScreen.ChartEditorSource;
    }

    private void RefreshChartEditorPackList()
    {
        _chartEditorSongsRoot = FindSongsRootForChartZipCache();
        Directory.CreateDirectory(_chartEditorSongsRoot);
        var previouslySelectedPath = _chartEditorSelectedPackPath;
        _chartEditorPacks.Clear();

        foreach (var directory in Directory.EnumerateDirectories(_chartEditorSongsRoot)
                     .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(directory);
            if (string.IsNullOrWhiteSpace(name) || name.StartsWith(".", StringComparison.Ordinal) ||
                string.Equals(name, "_cache", StringComparison.OrdinalIgnoreCase))
                continue;

            var songCount = CountSongsInEditorPack(directory);
            // A folder directly under songs that already contains chart data or
            // song.json is a loose song folder, not a pack. Packs contain song
            // folders one level below them.
            if (songCount < 0)
                continue;

            _chartEditorPacks.Add((name, Path.GetFullPath(directory), songCount));
        }

        _chartEditorSelectedPackIndex = -1;
        _chartEditorSelectedPackPath = null;
        if (!string.IsNullOrWhiteSpace(previouslySelectedPath))
        {
            var previousIndex = _chartEditorPacks.FindIndex(pack =>
                string.Equals(pack.Path, previouslySelectedPath, StringComparison.OrdinalIgnoreCase));
            if (previousIndex >= 0)
            {
                _chartEditorSelectedPackIndex = previousIndex;
                _chartEditorSelectedPackPath = _chartEditorPacks[previousIndex].Path;
            }
        }
    }

    private static int CountSongsInEditorPack(string packPath)
    {
        var songs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chartExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".tsc", ".ares", ".fpk", ".tsts", ".zip" };

        try
        {
            // A song can store TSC/ARES/FPK charts directly in its own folder,
            // or use the TSTS song.json + charts/ layout. Neither is a pack.
            var topLevelFiles = Directory.EnumerateFiles(packPath, "*", SearchOption.TopDirectoryOnly).ToArray();
            if (File.Exists(Path.Combine(packPath, "song.json")) ||
                File.Exists(Path.Combine(packPath, "music.opus")) ||
                topLevelFiles.Any(file => chartExtensions.Contains(Path.GetExtension(file)) &&
                    !string.Equals(Path.GetExtension(file), ".zip", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(Path.GetExtension(file), ".tsts", StringComparison.OrdinalIgnoreCase)))
                return -1;

            // Standalone song bundles stored directly in a pack remain countable.
            foreach (var file in Directory.EnumerateFiles(packPath, "*", SearchOption.TopDirectoryOnly))
            {
                var extension = Path.GetExtension(file);
                if (extension.Equals(".tsts", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    songs.Add("file:" + Path.GetFullPath(file));
            }

            foreach (var songDirectory in Directory.EnumerateDirectories(packPath))
            {
                try
                {
                    if (Directory.EnumerateFiles(songDirectory, "*", SearchOption.AllDirectories)
                        .Any(file => chartExtensions.Contains(Path.GetExtension(file))))
                        songs.Add(Path.GetFullPath(songDirectory));
                }
                catch
                {
                    // One unreadable song folder should not hide the rest of the pack list.
                }
            }

        }
        catch
        {
            return songs.Count;
        }

        return songs.Count;
    }

    private void UpdateEditorNewChartMenuRuntimeState()
    {
        if (_editorMenuRuntime is null)
            return;

        var formatOptions = ChartEditorBundleTemplateLabels
            .Select((label, index) => (Label: label, Value: index)).ToList();
        var difficultyOptions = ChartEditorDifficultyNames
            .Select((label, index) => (Label: label, Value: index)).ToList();

        _editorMenuRuntime.UpdateNewChartMenuState(
            selectedPackIndex: _chartEditorSelectedPackIndex,
            destinationPath: GetNewChartDestinationDisplayPath(),
            formatIndex: _chartEditorBundleTemplateIndex,
            formatLabel: ChartEditorBundleTemplateLabels[_chartEditorBundleTemplateIndex],
            formatOptions: formatOptions,
            difficultyIndex: _chartEditorDifficultyIndex,
            difficultyLabel: ChartEditorDifficultyNames[_chartEditorDifficultyIndex],
            difficultyOptions: difficultyOptions,
            unsortedConfirmationOpen: _chartEditorUnsortedConfirmOpen,
            songFolderNameDialogOpen: _chartEditorSongFolderNameDialogOpen,
            songFolderNameInput: CreateChartEditorTextInputState(
                _chartEditorSongFolderNameEditor, _chartEditorSongFolderNameEditing, _chartEditorSongFolderName),
            warningTitle: _chartEditorWarningIncludesUnnamed ? "CONFIRM SONG FOLDER NAME?" : "SAVE UNSORTED CHART?",
            warningMessage: GetNewChartWarningMessage(),
            warningConfirmLabel: "CREATE CHART",
            createPackDialogOpen: _chartEditorNewPackDialogOpen,
            createPackNameInput: CreateChartEditorTextInputState(
                _chartEditorNewPackNameEditor, _chartEditorNewPackNameEditing, _chartEditorNewPackName));
    }

    private string GetNewChartWarningMessage()
    {
        var warningParts = new List<string>();
        if (_chartEditorWarningIncludesUnsorted)
            warningParts.Add("No pack is selected, so the chart will be saved in the root songs folder (unsorted).");
        if (_chartEditorWarningIncludesUnnamed)
            warningParts.Add("No folder name was entered, so the song folder will be named \"Untitled Song\".");
        return warningParts.Count == 0
            ? "Continue?"
            : string.Join(" ", warningParts) + " Destination: " + GetNewChartDestinationDisplayPath() + " Continue?";
    }

    private SkinTextInputState CreateChartEditorTextInputState(
        TextInputController editor,
        bool editing,
        string committedText)
    {
        var text = editing ? editor.Text : committedText ?? string.Empty;
        var caret = editing ? Math.Clamp(editor.Caret, 0, text.Length) : text.Length;
        var selectionStart = editing ? Math.Clamp(editor.SelectionStart, 0, text.Length) : caret;
        var selectionEnd = editing ? Math.Clamp(editor.SelectionEnd, selectionStart, text.Length) : caret;
        return new SkinTextInputState(
            text,
            editing,
            caret,
            selectionStart,
            selectionEnd,
            MeasureChartEditorInputText(text),
            MeasureChartEditorInputText(text[..caret]),
            MeasureChartEditorInputText(text[..selectionStart]),
            MeasureChartEditorInputText(text[selectionStart..selectionEnd]));
    }

    private float MeasureChartEditorInputText(string text) =>
        MeasureTextInputText(text, _editorMenuRuntime);

    private bool TryGetChartEditorTextInputBounds(string inputId, Rectangle? fallbackBounds, out Rectangle bounds)
    {
        if (_editorMenuRuntime is not null && _editorMenuRuntime.TryGetUiInputBounds(inputId, out bounds))
            return true;
        if (fallbackBounds is { } fallback && !fallback.IsEmpty)
        {
            bounds = fallback;
            return true;
        }
        bounds = Rectangle.Empty;
        return false;
    }

    private void BeginNewPackNameEdit(int mouseX, Rectangle? fallbackBounds = null)
    {
        if (!_chartEditorNewPackNameEditing)
        {
            _chartEditorNewPackNameEditor.Begin(_chartEditorNewPackName);
            _chartEditorNewPackNameEditing = true;
        }
        _chartEditorNewPackNameEditor.Focus();

        const string inputId = "new_chart_create_pack_modal_name_input";
        if (TryGetChartEditorTextInputBounds(inputId, fallbackBounds, out var bounds))
        {
            BeginTextInputMouseSelection(
                _chartEditorNewPackNameEditor,
                bounds,
                mouseX,
                MeasureChartEditorInputText,
                text => _chartEditorNewPackName = text,
                () => _chartEditorNewPackNameEditing);
        }
        else
        {
            _chartEditorNewPackNameEditor.SetCaret(_chartEditorNewPackNameEditor.Text.Length, extendSelection: false);
            ClearTextInputMouseSelection();
        }
        UpdateEditorNewChartMenuRuntimeState();
    }

    private void OpenNewPackDialog()
    {
        ClearChartEditorTextInputMouseSelection();
        _chartEditorNewPackName = string.Empty;
        _chartEditorNewPackNameEditor.Begin(string.Empty);
        _chartEditorNewPackNameEditing = true;
        _chartEditorNewPackNameEditor.Focus();
        _chartEditorNewPackDialogOpen = true;
        _errorMessage = null;
        UpdateEditorNewChartMenuRuntimeState();
    }

    private void CommitNewPackNameEdit()
    {
        if (!_chartEditorNewPackNameEditing)
            return;
        _chartEditorNewPackNameEditor.Commit();
        _chartEditorNewPackName = _chartEditorNewPackNameEditor.Text.Trim();
        _chartEditorNewPackNameEditing = false;
        ClearChartEditorTextInputMouseSelection();
    }

    private void CancelNewPackDialog()
    {
        _chartEditorNewPackNameEditor.Cancel();
        _chartEditorNewPackName = string.Empty;
        _chartEditorNewPackNameEditing = false;
        ClearChartEditorTextInputMouseSelection();
        _chartEditorNewPackDialogOpen = false;
        _errorMessage = null;
        UpdateEditorNewChartMenuRuntimeState();
    }

    private void ConfirmCreateEditorPack()
    {
        try
        {
            CommitNewPackNameEdit();
            var name = (_chartEditorNewPackName ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new IOException("Enter a name for the new pack.");
            if (!IsValidNewChartFolderName(name) || name.StartsWith(".", StringComparison.Ordinal) ||
                string.Equals(name, "_cache", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Enter a valid pack name. Names starting with a dot and the name _cache are reserved.");

            var songsRoot = Path.GetFullPath(_chartEditorSongsRoot ?? FindSongsRootForChartZipCache());
            Directory.CreateDirectory(songsRoot);
            var existingDirectory = Directory.EnumerateDirectories(songsRoot).FirstOrDefault(path =>
                string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase));
            var packPath = Path.GetFullPath(Path.Combine(songsRoot, name));
            if (existingDirectory is not null || Directory.Exists(packPath) || File.Exists(packPath))
                throw new IOException($"A folder named \"{name}\" already exists inside the songs folder.");

            Directory.CreateDirectory(packPath);
            _chartEditorSelectedPackPath = packPath;
            _chartEditorCustomDestinationFolder = null;
            RefreshChartEditorPackList();
            _chartEditorSelectedPackIndex = _chartEditorPacks.FindIndex(pack =>
                string.Equals(pack.Path, packPath, StringComparison.OrdinalIgnoreCase));
            _chartEditorSelectedPackPath = _chartEditorSelectedPackIndex >= 0 ? packPath : null;
            _chartEditorNewPackDialogOpen = false;
            _chartEditorNewPackNameEditing = false;
            ClearChartEditorTextInputMouseSelection();
            _chartEditorNewPackName = string.Empty;
            _errorMessage = null;
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not create pack: {ex.Message}";
            if (_chartEditorNewPackDialogOpen)
            {
                _chartEditorNewPackNameEditor.Begin(_chartEditorNewPackName);
                _chartEditorNewPackNameEditing = true;
                _chartEditorNewPackNameEditor.Focus();
            }
        }
        UpdateEditorNewChartMenuRuntimeState();
    }

    private (Rectangle Panel, Rectangle NameInput, Rectangle Cancel, Rectangle Confirm) GetNewPackDialogLayout(
        int width, int height, bool includeDestination = false)
    {
        var panelWidth = Math.Min(560, Math.Max(1, width - 32));
        var detailLineCount = 0;
        if (includeDestination)
        {
            var destinationText = "Chart will be saved to " + GetNewChartDestinationDisplayPath();
            detailLineCount = Math.Max(1, WrapFallbackTextLines(destinationText, panelWidth - 48, 0.7f).Count);
        }
        var panelHeight = Math.Min(280 + detailLineCount * 20, Math.Max(1, height - 32));
        var panel = new Rectangle((width - panelWidth) / 2, (height - panelHeight) / 2, panelWidth, panelHeight);
        var input = new Rectangle(panel.X + 24, panel.Y + 132 + detailLineCount * 18, panel.Width - 48, 42);
        var buttonGap = 12;
        var buttonWidth = (panel.Width - 48 - buttonGap) / 2;
        var buttonY = panel.Bottom - 62;
        var cancel = new Rectangle(panel.X + 24, buttonY, buttonWidth, 42);
        var confirm = new Rectangle(panel.X + 24 + buttonWidth + buttonGap, buttonY, buttonWidth, 42);
        return (panel, input, cancel, confirm);
    }

    private void OpenNewChartSongFolderNameDialog()
    {
        ClearChartEditorTextInputMouseSelection();
        _chartEditorSongFolderNameEditor.Begin(_chartEditorSongFolderName ?? string.Empty);
        _chartEditorSongFolderNameEditing = true;
        _chartEditorSongFolderNameEditor.Focus();
        _chartEditorSongFolderNameDialogOpen = true;
        _errorMessage = null;
        UpdateEditorNewChartMenuRuntimeState();
    }

    private void CancelNewChartSongFolderNameDialog()
    {
        if (_chartEditorSongFolderNameEditing)
        {
            _chartEditorSongFolderNameEditor.Cancel();
            _chartEditorSongFolderName = _chartEditorSongFolderNameEditor.Text;
        }
        else
        {
            _chartEditorSongFolderNameEditor.Blur();
        }
        _chartEditorSongFolderNameEditing = false;
        _chartEditorSongFolderNameDialogOpen = false;
        ClearChartEditorTextInputMouseSelection();
        _errorMessage = null;
        UpdateEditorNewChartMenuRuntimeState();
    }

    private void BeginNewChartFolderNameEdit(int mouseX, Rectangle? fallbackBounds = null)
    {
        if (!_chartEditorSongFolderNameEditing)
        {
            _chartEditorSongFolderNameEditor.Begin(_chartEditorSongFolderName);
            _chartEditorSongFolderNameEditing = true;
        }
        _chartEditorSongFolderNameEditor.Focus();

        const string inputId = "new_chart_song_folder_name_modal_name_input";
        if (TryGetChartEditorTextInputBounds(inputId, fallbackBounds, out var bounds))
        {
            BeginTextInputMouseSelection(
                _chartEditorSongFolderNameEditor,
                bounds,
                mouseX,
                MeasureChartEditorInputText,
                text => _chartEditorSongFolderName = text,
                () => _chartEditorSongFolderNameEditing);
        }
        else
        {
            _chartEditorSongFolderNameEditor.SetCaret(_chartEditorSongFolderNameEditor.Text.Length, extendSelection: false);
            ClearTextInputMouseSelection();
        }
    }

    private void UpdateChartEditorTextInputMouseSelection()
    {
        if (ReferenceEquals(_mouseSelectingTextInput, _chartEditorNewPackNameEditor) ||
            ReferenceEquals(_mouseSelectingTextInput, _chartEditorSongFolderNameEditor))
            UpdateTextInputMouseSelection(GlobalInput.Mouse.Position.X);
    }

    private void ClearChartEditorTextInputMouseSelection()
    {
        ClearTextInputMouseSelection(_chartEditorNewPackNameEditor);
        ClearTextInputMouseSelection(_chartEditorSongFolderNameEditor);
    }

    private static bool AllowNewChartFolderNameCharacter(string text, char character)
    {
        if (text.Length >= 64 || char.IsControl(character))
            return false;
        return character is not ('/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|');
    }

    private void CommitNewChartFolderNameEdit()
    {
        if (!_chartEditorSongFolderNameEditing)
            return;
        _chartEditorSongFolderNameEditor.Commit();
        _chartEditorSongFolderName = _chartEditorSongFolderNameEditor.Text.Trim();
        _chartEditorSongFolderNameEditing = false;
        ClearChartEditorTextInputMouseSelection();
    }

    private void CancelNewChartFolderNameEdit()
    {
        if (!_chartEditorSongFolderNameEditing)
            return;
        _chartEditorSongFolderNameEditor.Cancel();
        _chartEditorSongFolderName = _chartEditorSongFolderNameEditor.Text;
        _chartEditorSongFolderNameEditing = false;
        ClearChartEditorTextInputMouseSelection();
    }

    private string GetNewChartDestinationFolder()
    {
        var root = _chartEditorSongsRoot ?? FindSongsRootForChartZipCache();
        var parent = !string.IsNullOrWhiteSpace(_chartEditorCustomDestinationFolder)
            ? Path.GetDirectoryName(Path.GetFullPath(_chartEditorCustomDestinationFolder)) ?? root
            : _chartEditorSelectedPackIndex >= 0 && _chartEditorSelectedPackIndex < _chartEditorPacks.Count
                ? _chartEditorPacks[_chartEditorSelectedPackIndex].Path
                : root;
        var folderName = GetProposedNewChartFolderName();
        return Path.GetFullPath(Path.Combine(parent, folderName));
    }

    private string GetProposedNewChartFolderName()
    {
        var name = (_chartEditorSongFolderName ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(name) || !IsValidNewChartFolderName(name)
            ? "Untitled Song"
            : name;
    }

    private static bool IsValidNewChartFolderName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Length > 64 ||
            name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal))
            return false;

        // Apply Windows' invalid filename rules on every platform so projects
        // created on Linux/Android remain portable to Windows installations.
        return !name.Any(character => char.IsControl(character) || character is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|');
    }

    private string GetNewChartDestinationDisplayPath()
    {
        var destination = GetNewChartDestinationFolder();
        var songsRoot = Path.GetFullPath(_chartEditorSongsRoot ?? FindSongsRootForChartZipCache());
        var relative = Path.GetRelativePath(songsRoot, destination);
        var isInsideSongs = relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);

        if (isInsideSongs)
        {
            var suffix = relative == "." ? string.Empty : relative;
            suffix = suffix.Replace(Path.DirectorySeparatorChar, '\\').Replace(Path.AltDirectorySeparatorChar, '\\');
            return suffix.Length == 0 ? @".\songs\" : @".\songs\" + suffix.TrimEnd('\\') + @"\";
        }

        return Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
    }

    private void UpdateChartEditorSourceChooser(KeyboardState keyboard)
    {
        if (!IsWindowInputActive())
            return;

        if (KeybindSettings.IsPressed("menu_back"))
        {
            _errorMessage = null;
            if (_returnToSongSelectAfterEditor)
            {
                _returnToSongSelectAfterEditor = false;
                _chartEditorMode = false;
                BeginReturnToSongSelectTransition();
            }
            else
            {
                _chartEditorMode = false;
                _startupScreen = StartupScreen.Menu;
            }
            return;
        }

        if (KeybindSettings.IsPressed("menu_up"))
            _chartEditorSourceIndex = (_chartEditorSourceIndex + ChartEditorSourceLabels.Length - 1) % ChartEditorSourceLabels.Length;
        else if (KeybindSettings.IsPressed("menu_down"))
            _chartEditorSourceIndex = (_chartEditorSourceIndex + 1) % ChartEditorSourceLabels.Length;
        else if (KeybindSettings.IsPressed("menu_confirm"))
        {
            SelectChartEditorSource(_chartEditorSourceIndex);
            return;
        }

        var items = ChartEditorSourceLabels.Select((label, i) =>
            (Label: label, Description: ChartEditorSourceDescriptions[i])).ToList();
        if (TryUpdateEditorMenuUi(
                "source", "Chart Editor",
                "Choose what to open or create  |  Up/Down + Enter  |  Esc to go back",
                _chartEditorSourceIndex, items, 0, ChartEditorSourceRowGap, keyboard, out var action))
        {
            if (TryGetMenuItemIndex(action, out var selected) && selected < ChartEditorSourceLabels.Length)
                SelectChartEditorSource(selected);
            return;
        }

        var mouse = GlobalInput.Mouse;
        var clicked = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
                      GlobalInput.PreviousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        if (!clicked)
            return;

        var viewport = GraphicsDevice.Viewport;
        var contentWidth = Math.Min(1120, viewport.Width - 96);
        var left = (viewport.Width - contentWidth) / 2;
        var rowY = (int)(viewport.Height * 0.31f);
        if (mouse.Position.X < left || mouse.Position.X > left + contentWidth)
            return;

        for (var i = 0; i < ChartEditorSourceLabels.Length; i++)
        {
            var rowHeight = GetChartEditorSourceFallbackRowHeight(i);
            if (mouse.Position.Y >= rowY && mouse.Position.Y < rowY + rowHeight)
            {
                SelectChartEditorSource(i);
                return;
            }
            rowY += rowHeight + ChartEditorSourceRowGap;
        }
    }

    private void SelectChartEditorSource(int index)
    {
        if (index < 0 || index >= ChartEditorSourceLabels.Length)
            return;

        _chartEditorSourceIndex = index;
        _errorMessage = null;
        if (index == 0)
        {
            RefreshChartEditorPackList();
            _startupScreen = StartupScreen.ChartEditorNewChart;
            return;
        }

        OpenChartFilePicker();
    }

    private void UpdateChartEditorNewChartPicker(KeyboardState keyboard, GameTime gameTime)
    {
        if (!IsWindowInputActive())
            return;

        if (_chartEditorNewPackDialogOpen)
        {
            if (KeybindSettings.IsPressed("menu_back"))
            {
                CancelNewPackDialog();
                return;
            }
            if (KeybindSettings.IsTextFieldCommitPressed() || Pressed(keyboard, Keys.Enter))
            {
                ConfirmCreateEditorPack();
                return;
            }
            if (_chartEditorNewPackNameEditing)
            {
                var previousName = _chartEditorNewPackNameEditor.Text;
                _chartEditorNewPackNameEditor.HandleKeyDown(
                    keyboard, _previousKeyboard, AllowNewChartFolderNameCharacter, gameTime.ElapsedGameTime.TotalSeconds);
                _chartEditorNewPackName = _chartEditorNewPackNameEditor.Text;
                if (!string.Equals(previousName, _chartEditorNewPackName, StringComparison.Ordinal))
                    _errorMessage = null;
            }
        }
        else if (_chartEditorUnsortedConfirmOpen)
        {
            if (KeybindSettings.IsPressed("menu_back"))
            {
                CancelUnsortedChartConfirmation();
                return;
            }
            if (KeybindSettings.IsPressed("menu_confirm"))
            {
                ConfirmNewChartCreation(
                    allowUnsorted: _chartEditorWarningIncludesUnsorted,
                    allowUnnamed: _chartEditorWarningIncludesUnnamed);
                return;
            }
        }
        else if (_chartEditorSongFolderNameDialogOpen)
        {
            if (_chartEditorSongFolderNameEditing)
            {
                if (KeybindSettings.IsTextFieldCommitPressed() || Pressed(keyboard, Keys.Enter))
                {
                    ConfirmNewChartCreation(allowUnsorted: false);
                    return;
                }

                var previousName = _chartEditorSongFolderNameEditor.Text;
                _chartEditorSongFolderNameEditor.HandleKeyDown(
                    keyboard, _previousKeyboard, AllowNewChartFolderNameCharacter, gameTime.ElapsedGameTime.TotalSeconds);
                _chartEditorSongFolderName = _chartEditorSongFolderNameEditor.Text;
                if (!string.Equals(previousName, _chartEditorSongFolderName, StringComparison.Ordinal))
                    _errorMessage = null;
            }
            else
            {
                if (KeybindSettings.IsPressed("menu_back"))
                {
                    CancelNewChartSongFolderNameDialog();
                    return;
                }
                if (KeybindSettings.IsPressed("menu_confirm"))
                {
                    ConfirmNewChartCreation(allowUnsorted: false);
                    return;
                }
            }
        }
        else if (KeybindSettings.IsPressed("menu_back"))
        {
            _errorMessage = null;
            _startupScreen = StartupScreen.ChartEditorSource;
            return;
        }

        var modalOpen = _chartEditorNewPackDialogOpen || _chartEditorSongFolderNameDialogOpen ||
            _chartEditorUnsortedConfirmOpen;
        if (!modalOpen && (KeybindSettings.IsPressed("menu_up") || KeybindSettings.IsPressed("menu_down")))
        {
            if (_chartEditorPacks.Count > 0)
            {
                var direction = KeybindSettings.IsPressed("menu_down") ? 1 : -1;
                var index = _chartEditorSelectedPackIndex < 0
                    ? (direction > 0 ? 0 : _chartEditorPacks.Count - 1)
                    : (_chartEditorSelectedPackIndex + direction + _chartEditorPacks.Count) % _chartEditorPacks.Count;
                _chartEditorSelectedPackIndex = index;
                _chartEditorSelectedPackPath = _chartEditorPacks[index].Path;
                _chartEditorCustomDestinationFolder = null;
            }
            UpdateEditorNewChartMenuRuntimeState();
            return;
        }

        if (!modalOpen && KeybindSettings.IsPressed("menu_confirm"))
        {
            OpenNewChartSongFolderNameDialog();
            return;
        }

        if (TryUpdateEditorMenuUi(
                "new_chart", "Create New Chart",
                "Select a pack, or leave it unselected to use the root songs folder.",
                _chartEditorSelectedPackIndex,
                _chartEditorPacks.Select(pack => (pack.Name, $"{pack.SongCount} {(pack.SongCount == 1 ? "song" : "songs")}")).ToList(),
                64, 8, keyboard, out var action))
        {
            var mouse = GlobalInput.Mouse;
            var mousePressed = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
                GlobalInput.PreviousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;
            if (action is not null)
            {
                if (_chartEditorNewPackNameEditing &&
                    !string.Equals(action.Name, "edit_new_chart_pack_name", StringComparison.OrdinalIgnoreCase))
                    CommitNewPackNameEdit();
                if (_chartEditorSongFolderNameEditing &&
                    !string.Equals(action.Name, "edit_new_chart_song_folder_name", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(action.Name, "cancel_new_chart_song_folder_name", StringComparison.OrdinalIgnoreCase))
                    CommitNewChartFolderNameEdit();
            }
            else if (mousePressed)
            {
                // Clicking outside an input commits it; idle frames keep focus.
                CommitNewPackNameEdit();
                CommitNewChartFolderNameEdit();
            }

            HandleNewChartMenuAction(action, mouse.Position.X);
            UpdateChartEditorTextInputMouseSelection();
            UpdateEditorNewChartMenuRuntimeState();
            return;
        }

        HandleNewChartMenuFallbackInput();
        UpdateChartEditorTextInputMouseSelection();
        UpdateEditorNewChartMenuRuntimeState();
    }

    private void HandleNewChartMenuAction(SkinUiAction? action, int mouseX = 0)
    {
        if (action is null)
            return;

        if (string.Equals(action.Name, "edit_new_chart_pack_name", StringComparison.OrdinalIgnoreCase))
        {
            BeginNewPackNameEdit(mouseX);
            return;
        }
        if (string.Equals(action.Name, "edit_new_chart_song_folder_name", StringComparison.OrdinalIgnoreCase))
        {
            BeginNewChartFolderNameEdit(mouseX);
            return;
        }
        if (string.Equals(action.Name, "continue_new_chart", StringComparison.OrdinalIgnoreCase))
        {
            OpenNewChartSongFolderNameDialog();
            return;
        }
        if (string.Equals(action.Name, "cancel_new_chart_song_folder_name", StringComparison.OrdinalIgnoreCase))
        {
            CancelNewChartSongFolderNameDialog();
            return;
        }

        ClearChartEditorTextInputMouseSelection();

        if (_chartEditorNewPackNameEditing)
            CommitNewPackNameEdit();
        CommitNewChartFolderNameEdit();

        switch (action.Name)
        {
            case "select_editor_pack" when action.Value is double value:
            {
                var index = (int)Math.Round(value);
                if (index < 0 || index >= _chartEditorPacks.Count)
                    return;
                if (_chartEditorSelectedPackIndex == index)
                {
                    _chartEditorSelectedPackIndex = -1;
                    _chartEditorSelectedPackPath = null;
                }
                else
                {
                    _chartEditorSelectedPackIndex = index;
                    _chartEditorSelectedPackPath = _chartEditorPacks[index].Path;
                }
                _chartEditorCustomDestinationFolder = null;
                break;
            }
            case "create_editor_pack":
                OpenNewPackDialog();
                break;
            case "confirm_create_editor_pack":
                ConfirmCreateEditorPack();
                break;
            case "cancel_create_editor_pack":
                CancelNewPackDialog();
                break;
            case "pick_new_chart_destination":
                PickNewChartDestinationFolder();
                break;
            case "select_new_chart_format" when action.Value is double formatValue:
            {
                var index = (int)Math.Round(formatValue);
                if (index >= 0 && index < ChartEditorBundleTemplates.Length)
                {
                    _chartEditorBundleTemplateIndex = index;
                    _chartEditorBundleTemplate = ChartEditorBundleTemplates[index];
                }
                break;
            }
            case "select_new_chart_difficulty" when action.Value is double difficultyValue:
            {
                var index = (int)Math.Round(difficultyValue);
                if (index >= 0 && index < ChartEditorDifficultyNames.Length)
                    _chartEditorDifficultyIndex = index;
                break;
            }
            case "confirm_new_chart":
                ConfirmNewChartCreation(allowUnsorted: false, allowUnnamed: false);
                break;
            case "confirm_new_chart_unsorted":
                ConfirmNewChartCreation(
                    allowUnsorted: _chartEditorWarningIncludesUnsorted,
                    allowUnnamed: _chartEditorWarningIncludesUnnamed);
                break;
            case "cancel_new_chart_unsorted":
                CancelUnsortedChartConfirmation();
                break;
        }
    }

    private void CancelUnsortedChartConfirmation()
    {
        _chartEditorUnsortedConfirmOpen = false;
        _chartEditorWarningIncludesUnsorted = false;
        _chartEditorWarningIncludesUnnamed = false;
        UpdateEditorNewChartMenuRuntimeState();
    }

    private void ConfirmNewChartCreation(bool allowUnsorted, bool allowUnnamed = false)
    {
        try
        {
            CommitNewChartFolderNameEdit();
            var isUnnamed = string.IsNullOrWhiteSpace(_chartEditorSongFolderName);
            var isUnsorted = _chartEditorSelectedPackIndex < 0 &&
                string.IsNullOrWhiteSpace(_chartEditorCustomDestinationFolder);

            if ((isUnnamed && !allowUnnamed) || (isUnsorted && !allowUnsorted))
            {
                _chartEditorWarningIncludesUnnamed = isUnnamed;
                _chartEditorWarningIncludesUnsorted = isUnsorted;
                _chartEditorUnsortedConfirmOpen = true;
                _chartEditorSongFolderNameDialogOpen = true;
                UpdateEditorNewChartMenuRuntimeState();
                return;
            }

            var folderName = isUnnamed ? "Untitled Song" : _chartEditorSongFolderName.Trim();
            if (!IsValidNewChartFolderName(folderName))
                throw new IOException("Enter a valid folder name. Do not use / \\ : * ? \" < > |, or a name ending in a dot or space.");

            var destination = GetNewChartDestinationFolder();
            var hasCustomSource = !string.IsNullOrWhiteSpace(_chartEditorCustomDestinationFolder) &&
                Directory.Exists(_chartEditorCustomDestinationFolder);
            var customSource = hasCustomSource ? Path.GetFullPath(_chartEditorCustomDestinationFolder!) : null;
            var sameAsCustomSource = customSource is not null &&
                string.Equals(customSource, destination, StringComparison.OrdinalIgnoreCase);

            var destinationParent = Path.GetDirectoryName(destination) ?? throw new IOException("The destination folder is invalid.");
            var matchingDirectory = Directory.Exists(destinationParent)
                ? Directory.EnumerateDirectories(destinationParent).FirstOrDefault(path =>
                    string.Equals(Path.GetFileName(path), folderName, StringComparison.OrdinalIgnoreCase))
                : null;
            if (matchingDirectory is not null || Directory.Exists(destination) || File.Exists(destination))
            {
                if (!sameAsCustomSource)
                    throw new IOException($"A folder named \"{folderName}\" already exists at this destination. Choose a different name.");

                if (Directory.EnumerateFileSystemEntries(destination).Any())
                    throw new IOException("The selected destination folder is not empty. Choose an empty song folder.");
            }

            if (customSource is not null && !sameAsCustomSource)
            {
                if (Directory.EnumerateFileSystemEntries(customSource).Any())
                    throw new IOException("The selected destination folder is no longer empty. Choose an empty song folder.");
                Directory.Move(customSource, destination);
                _chartEditorCustomDestinationFolder = destination;
            }

            Directory.CreateDirectory(destination);

            _chartEditorUnsortedConfirmOpen = false;
            _chartEditorWarningIncludesUnsorted = false;
            _chartEditorWarningIncludesUnnamed = false;
            _chartEditorSongFolderNameDialogOpen = false;
            _chartEditorSongFolderNameEditing = false;
            ClearChartEditorTextInputMouseSelection();
            BeginEmptyEditorChart(ChartEditorDifficultyNames[_chartEditorDifficultyIndex], destination);
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not create new chart: {ex.Message}";
            _chartEditorUnsortedConfirmOpen = false;
            _chartEditorWarningIncludesUnsorted = false;
            _chartEditorWarningIncludesUnnamed = false;
            _chartEditorSongFolderNameDialogOpen = true;
            _chartEditorSongFolderNameEditor.Begin(_chartEditorSongFolderName ?? string.Empty);
            _chartEditorSongFolderNameEditing = true;
            _chartEditorSongFolderNameEditor.Focus();
            UpdateEditorNewChartMenuRuntimeState();
        }
    }

    private void PickNewChartDestinationFolder()
    {
        try
        {
            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Choose an empty folder where the new song should be saved",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
                SelectedPath = _chartEditorSelectedPackPath ?? _chartEditorSongsRoot ?? FindSongsRootForChartZipCache()
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
                return;

            var selectedPath = Path.GetFullPath(dialog.SelectedPath);
            if (!Directory.Exists(selectedPath))
                Directory.CreateDirectory(selectedPath);
            if (Directory.EnumerateFileSystemEntries(selectedPath).Any())
                throw new IOException("The selected folder is not empty. Choose an empty folder for the new song.");

            _chartEditorCustomDestinationFolder = selectedPath;
            _chartEditorSongFolderName = Path.GetFileName(selectedPath.TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            _chartEditorSongFolderNameEditor.Begin(_chartEditorSongFolderName);
            _chartEditorSongFolderNameEditor.Blur();
            _chartEditorSongFolderNameEditing = false;
            ClearChartEditorTextInputMouseSelection();
            _chartEditorSelectedPackIndex = -1;
            _chartEditorSelectedPackPath = null;
            _errorMessage = null;
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not select destination: {ex.Message}";
        }
    }

    private void HandleNewChartMenuFallbackInput()
    {
        var mouse = GlobalInput.Mouse;
        var clicked = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
                      GlobalInput.PreviousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        if (!clicked)
            return;

        var width = GraphicsDevice.Viewport.Width;
        var height = GraphicsDevice.Viewport.Height;
        if (_chartEditorNewPackDialogOpen)
        {
            var layout = GetNewPackDialogLayout(width, height);
            if (layout.NameInput.Contains(mouse.Position))
                BeginNewPackNameEdit(mouse.Position.X, layout.NameInput);
            else if (layout.Confirm.Contains(mouse.Position))
                ConfirmCreateEditorPack();
            else if (layout.Cancel.Contains(mouse.Position))
                CancelNewPackDialog();
            else
                CancelNewPackDialog();
            return;
        }

        if (_chartEditorUnsortedConfirmOpen)
        {
            var panel = new Rectangle((width - 560) / 2, (height - 230) / 2, 560, 230);
            var buttonGap = 12;
            var buttonWidth = (panel.Width - 48 - buttonGap) / 2;
            var buttonY = panel.Bottom - 62;
            var confirm = new Rectangle(panel.X + 24 + buttonWidth + buttonGap, buttonY, buttonWidth, 42);
            if (confirm.Contains(mouse.Position))
                ConfirmNewChartCreation(
                    allowUnsorted: _chartEditorWarningIncludesUnsorted,
                    allowUnnamed: _chartEditorWarningIncludesUnnamed);
            else
                CancelUnsortedChartConfirmation();
            return;
        }

        if (_chartEditorSongFolderNameDialogOpen)
        {
            var layout = GetNewPackDialogLayout(width, height, includeDestination: true);
            if (layout.NameInput.Contains(mouse.Position))
                BeginNewChartFolderNameEdit(mouse.Position.X, layout.NameInput);
            else if (layout.Confirm.Contains(mouse.Position))
                ConfirmNewChartCreation(allowUnsorted: false);
            else if (layout.Cancel.Contains(mouse.Position))
                CancelNewChartSongFolderNameDialog();
            else
                CancelNewChartSongFolderNameDialog();
            return;
        }

        var contentWidth = Math.Min(1120, width - 96);
        var left = (width - contentWidth) / 2;

        var listTop = (int)(height * 0.19f);
        var rowHeight = Math.Max(48, (int)(height * 0.065f));
        var visibleRows = Math.Max(1, (int)(height * 0.40f / rowHeight));
        var drawnRows = Math.Min(_chartEditorPacks.Count, visibleRows);
        var rowStride = rowHeight + 7;
        var row = (mouse.Position.Y - listTop) / rowStride;
        if (mouse.Position.X >= left && mouse.Position.X <= left + contentWidth &&
            mouse.Position.Y >= listTop && row >= 0 && row < drawnRows &&
            mouse.Position.Y < listTop + row * rowStride + rowHeight)
        {
            CommitNewChartFolderNameEdit();
            if (_chartEditorSelectedPackIndex == row)
            {
                _chartEditorSelectedPackIndex = -1;
                _chartEditorSelectedPackPath = null;
            }
            else
            {
                _chartEditorSelectedPackIndex = row;
                _chartEditorSelectedPackPath = _chartEditorPacks[row].Path;
            }
            _chartEditorCustomDestinationFolder = null;
            return;
        }

        var createPack = new Rectangle(left, listTop + drawnRows * rowStride, contentWidth, 38);
        if (createPack.Contains(mouse.Position))
        {
            CommitNewChartFolderNameEdit();
            OpenNewPackDialog();
            return;
        }

        var footerY = height - 190;

        var pickerY = footerY + 34;
        var picker = new Rectangle(left, pickerY, contentWidth, 42);
        if (picker.Contains(mouse.Position))
        {
            PickNewChartDestinationFolder();
            return;
        }

        var controlGap = 10;
        var controlWidth = (contentWidth - controlGap * 2) / 3;
        var controlsY = pickerY + 52;
        var format = new Rectangle(left, controlsY, controlWidth, 42);
        var difficulty = new Rectangle(left + controlWidth + controlGap, controlsY, controlWidth, 42);
        var continueButton = new Rectangle(left + (controlWidth + controlGap) * 2, controlsY, controlWidth, 42);
        if (format.Contains(mouse.Position))
        {
            _chartEditorBundleTemplateIndex = (_chartEditorBundleTemplateIndex + 1) % ChartEditorBundleTemplates.Length;
            _chartEditorBundleTemplate = ChartEditorBundleTemplates[_chartEditorBundleTemplateIndex];
        }
        else if (difficulty.Contains(mouse.Position))
        {
            _chartEditorDifficultyIndex = (_chartEditorDifficultyIndex + 1) % ChartEditorDifficultyNames.Length;
        }
        else if (continueButton.Contains(mouse.Position))
        {
            OpenNewChartSongFolderNameDialog();
        }
    }

    private void OpenChartFilePicker()
    {
        using var dialog = new System.Windows.Forms.OpenFileDialog
        {
            Filter = "Supported chart bundles (*.tsc;*.ares;*.tsts;*.fpk;*.zip)|*.tsc;*.ares;*.tsts;*.fpk;*.zip|ZIP chart bundles (*.zip)|*.zip|TSC charts (*.tsc)|*.tsc|ARES charts (*.ares)|*.ares|TSTS bundles (*.tsts)|*.tsts|FPK bundles (*.fpk)|*.fpk|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
            RestoreDirectory = true,
            Title = "Open Chart"
        };

        if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK ||
            string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        var path = dialog.FileName;
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".tsc":
                BeginSimpleChartLoad(path, isTsc: true);
                break;
            case ".ares":
            case ".tsts":
                BeginSimpleChartLoad(path, isTsc: false);
                break;
            case ".fpk":
                BeginFpkLoad(path);
                break;
            case ".zip":
                OpenZipChartBundle(path);
                break;
            default:
                _errorMessage = "Choose a .tsc, .ares, .tsts, .fpk, or .zip chart file.";
                break;
        }
    }

    private void BeginZipChartBundleLoad(string zipPath)
    {
        _pendingFpkPath = null;
        _pendingChartName = null;
        _pendingTscPath = null;
        _pendingAresPath = null;
        _chartNames.Clear();
        _chartPickerPaths.Clear();
        _chartPickerIsTscFolder = false;
        _chartPickerLoadsIntoExistingPlayfield = false;
        _chartPickerTitle = null;
        _chartIndex = 0;
        _pendingPlayMode = false;
        _chartEditorLoadKind = ChartEditorLoadKind.ZipPicker;
        _chartEditorLoadSourcePath = zipPath;
        _preparedFpk = null;
        BeginChartEditorLoadingTransition(StartupScreen.Gameplay, zipPath);
    }

    private (List<string> ChartPaths, string ExtractionRoot, string PickerTitle) InspectZipChartBundle(string zipPath)
    {
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        var songsRoot = FindSongsRootForChartZipCache();
        var extractionRoot = ChartZipBundleSupport.ExtractToCache(
            zipPath, Path.Combine(songsRoot, "_cache", "zip-bundles"));
        var kind = ChartZipBundleSupport.Detect(extractionRoot);
        List<string> chartPaths;
        string pickerTitle;

        if (kind == ChartZipBundleKind.Tsc)
        {
            chartPaths = ChartZipBundleSupport.EnumerateTscCharts(extractionRoot).ToList();
            pickerTitle = "Select TSC Chart from ZIP";
        }
        else if (kind == ChartZipBundleKind.Tsts)
        {
            chartPaths = ChartZipBundleSupport.EnumerateAresCharts(extractionRoot)
                .Where(chartPath => ChartZipBundleSupport.FindTstsSongRootForChart(chartPath, extractionRoot) is not null)
                .OrderBy(chartPath => ZipChartDifficultyRank(chartPath))
                .ThenBy(chartPath => chartPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
            pickerTitle = "Select TSTS Chart from ZIP";
        }
        else
        {
            throw new InvalidDataException("The ZIP does not contain a recognized TSC (.tsc) or TSTS (song.json + charts/*.ares) structure.");
        }

        return (chartPaths, extractionRoot, pickerTitle);
    }

    private void OpenZipChartBundle(string zipPath, bool loadIntoExistingPlayfield = false)
    {
        if (_chartEditorMode)
        {
            BeginZipChartBundleLoad(zipPath);
            return;
        }

        try
        {
            _chartPickerLoadsIntoExistingPlayfield = false;
            _chartPickerTitle = null;
            _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
            var songsRoot = FindSongsRootForChartZipCache();
            var extractionRoot = ChartZipBundleSupport.ExtractToCache(
                zipPath, Path.Combine(songsRoot, "_cache", "zip-bundles"));
            var kind = ChartZipBundleSupport.Detect(extractionRoot);
            List<string> chartPaths;
            string pickerTitle;

            if (kind == ChartZipBundleKind.Tsc)
            {
                chartPaths = ChartZipBundleSupport.EnumerateTscCharts(extractionRoot).ToList();
                pickerTitle = "Select TSC Chart from ZIP";
            }
            else if (kind == ChartZipBundleKind.Tsts)
            {
                chartPaths = ChartZipBundleSupport.EnumerateAresCharts(extractionRoot)
                    .Where(path => ChartZipBundleSupport.FindTstsSongRootForChart(path, extractionRoot) is not null)
                    .OrderBy(path => ZipChartDifficultyRank(path))
                    .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                pickerTitle = "Select TSTS Chart from ZIP";
            }
            else
            {
                throw new InvalidDataException("The ZIP does not contain a recognized TSC (.tsc) or TSTS (song.json + charts/*.ares) structure.");
            }

            if (chartPaths.Count == 0)
                throw new InvalidDataException("No supported difficulty charts were found inside the ZIP.");

            _pendingFpkPath = null;
            _pendingChartName = null;
            _pendingTscPath = null;
            _pendingAresPath = null;
            _chartPickerPaths.Clear();
            _chartPickerPaths.AddRange(chartPaths);
            _chartNames.Clear();
            _chartNames.AddRange(chartPaths.Select(path => ZipChartDisplayName(path, extractionRoot)));
            _chartPickerIsTscFolder = true; // The rows contain direct chart paths, not FPK entries.
            // Editor replacements use the shared transition loader so the
            // current chart remains alive until the new chart is ready.
            _chartPickerLoadsIntoExistingPlayfield = loadIntoExistingPlayfield &&
                _playfield is not null && !_chartEditorMode;
            _chartPickerTitle = pickerTitle;
            _chartIndex = 0;
            _errorMessage = null;

            if (chartPaths.Count == 1)
            {
                var chartPath = chartPaths[0];
                if (_chartPickerLoadsIntoExistingPlayfield)
                {
                    LoadPickedChartIntoExistingPlayfield(chartPath);
                }
                else
                {
                    BeginSimpleChartLoad(chartPath,
                        isTsc: string.Equals(Path.GetExtension(chartPath), ".tsc", StringComparison.OrdinalIgnoreCase));
                }
                return;
            }

            _startupScreen = StartupScreen.ChartPicker;
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not open chart ZIP: {ex.Message}";
        }
    }

    private string FindSongsRootForChartZipCache()
    {
        if (_songSelect is not null && Directory.Exists(_songSelect.SongsRoot))
            return Path.GetFullPath(_songSelect.SongsRoot);

#if TSC_ANDROID
        // Keep Android cache paths aligned with the shared Internal storage/TSC/songs folder.
        return Path.GetFullPath(Path.Combine(UserDataPaths.GameRootDirectory, "songs"));
#elif TSC_PUBLISH
        // Songs are user-managed and live beside the root launcher, not in data/.
        return Path.GetFullPath(Path.Combine(UserDataPaths.GameRootDirectory, "songs"));
#else
        var candidates = new List<string>();
        static void AddCandidateChain(List<string> target, string start)
        {
            try
            {
                var current = new DirectoryInfo(start);
                for (var i = 0; i < 12 && current is not null; i++, current = current.Parent)
                    target.Add(current.FullName);
            }
            catch { }
        }

        AddCandidateChain(candidates, AppContext.BaseDirectory);
        AddCandidateChain(candidates, Environment.CurrentDirectory);
        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var songs = Path.Combine(candidate, "songs");
            if (Directory.Exists(songs))
                return Path.GetFullPath(songs);
        }

        return Path.GetFullPath(Path.Combine(_skin?.RootDirectory ?? Environment.CurrentDirectory, "songs"));
#endif
    }

    private void LoadPickedChartIntoExistingPlayfield(string chartPath)
    {
        if (_chartEditorMode)
        {
            BeginSimpleChartLoad(chartPath,
                isTsc: string.Equals(Path.GetExtension(chartPath), ".tsc", StringComparison.OrdinalIgnoreCase));
            return;
        }

        if (_playfield is null)
        {
            BeginSimpleChartLoad(chartPath,
                isTsc: string.Equals(Path.GetExtension(chartPath), ".tsc", StringComparison.OrdinalIgnoreCase));
            return;
        }

        try
        {
            var extension = Path.GetExtension(chartPath);
            if (string.Equals(extension, ".tsc", StringComparison.OrdinalIgnoreCase))
                _playfield.LoadTsc(chartPath);
            else
                _playfield.LoadChart(chartPath);
            _playfield.ConfigureChartEditor(_chartEditorMode);
            _errorMessage = null;
            _returnToGameplayAfterLoad = false;
            _chartPickerLoadsIntoExistingPlayfield = false;
            _chartPickerIsTscFolder = false;
            _chartPickerTitle = null;
            _chartPickerPaths.Clear();
            _chartNames.Clear();
            _startupScreen = StartupScreen.Gameplay;
            Window.Title = _chartEditorMode
                ? "TSC | Chart Editor"
                : "TSC | GAMEPLAY";
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not load chart from ZIP: {ex.Message}";
            _startupScreen = StartupScreen.Gameplay;
            _returnToGameplayAfterLoad = false;
            _chartPickerLoadsIntoExistingPlayfield = false;
            _chartPickerIsTscFolder = false;
            _chartPickerTitle = null;
            _chartPickerPaths.Clear();
            _chartNames.Clear();
        }
    }

    private static int ZipChartDifficultyRank(string chartPath)
    {
        var stem = Path.GetFileNameWithoutExtension(chartPath).ToLowerInvariant();
        if (stem.StartsWith("pattern_", StringComparison.Ordinal)) stem = stem[8..];
        return stem switch
        {
            "ex" or "expert" => 0,
            "hd" or "hard" => 1,
            "nm" or "normal" => 2,
            "ez" or "easy" => 3,
            "xt" or "sc" or "extra" or "secret" => 4,
            _ => 10
        };
    }

    private static string ZipChartDisplayName(string chartPath, string extractionRoot)
    {
        var stem = Path.GetFileNameWithoutExtension(chartPath).ToLowerInvariant();
        if (stem.StartsWith("pattern_", StringComparison.Ordinal)) stem = stem[8..];
        var difficulty = stem switch
        {
            "ez" or "easy" => "EASY",
            "nm" or "normal" => "NORMAL",
            "hd" or "hard" => "HARD",
            "ex" or "expert" => "EXPERT",
            "xt" or "sc" or "extra" or "secret" => "SC",
            _ => Path.GetFileNameWithoutExtension(chartPath).ToUpperInvariant()
        };
        var relativeDirectory = Path.GetRelativePath(extractionRoot, Path.GetDirectoryName(chartPath) ?? extractionRoot);
        return relativeDirectory == "." ? difficulty : $"{difficulty}  ·  {relativeDirectory.Replace(Path.DirectorySeparatorChar, '/') }";
    }

#if TSC_PUBLISH
    private static readonly ChartBundleTemplate[] ChartEditorBundleTemplates =
    {
        ChartBundleTemplate.Tsc,
        ChartBundleTemplate.Tsts
    };

    private static readonly string[] ChartEditorBundleTemplateLabels =
    {
        "TSC",
        "TSTS"
    };

    private static readonly string[] ChartEditorBundleTemplateDescriptions =
    {
        "Text representation of the Ares B2 chart format, with support for Album Big and Series.\nUse this if you want to edit the chart with a text editor later.",
        "ReSONANCE bundle with raw Ares B2 binary."
    };
#else
    private static readonly ChartBundleTemplate[] ChartEditorBundleTemplates =
    {
        ChartBundleTemplate.Tsc,
        ChartBundleTemplate.Bold,
        ChartBundleTemplate.Tsts
    };

    private static readonly string[] ChartEditorBundleTemplateLabels =
    {
        "TSC",
        "BOLD",
        "TSTS"
    };

    private static readonly string[] ChartEditorBundleTemplateDescriptions =
    {
        "Text representation of the Ares B2 chart format, with support for Album Big and Series.\nUse this if you want to edit the chart with a text editor later.",
        "FPK bundle with pattern_*.ares + song.json (schema 3)  |  Series supported",
        "ReSONANCE bundle with raw Ares B2 binary."
    };
#endif

    private void UpdateChartEditorBundleTemplatePicker(KeyboardState keyboard)
    {
        if (!IsWindowInputActive())
            return;

        if (KeybindSettings.IsPressed("menu_back"))
        {
            _startupScreen = StartupScreen.ChartEditorNewChart;
            _errorMessage = null;
            return;
        }
        if (KeybindSettings.IsPressed("menu_up"))
            _chartEditorBundleTemplateIndex = (_chartEditorBundleTemplateIndex + ChartEditorBundleTemplates.Length - 1) % ChartEditorBundleTemplates.Length;
        else if (KeybindSettings.IsPressed("menu_down"))
            _chartEditorBundleTemplateIndex = (_chartEditorBundleTemplateIndex + 1) % ChartEditorBundleTemplates.Length;
        else if (KeybindSettings.IsPressed("menu_confirm"))
        {
            ChooseChartEditorBundleTemplate(_chartEditorBundleTemplateIndex);
            return;
        }

        var items = ChartEditorBundleTemplateLabels.Select((label, i) =>
            (Label: label, Description: ChartEditorBundleTemplateDescriptions[i])).ToList();
        if (TryUpdateEditorMenuUi(
                "template", "Choose Bundle Template",
                "Choose the target bundle layout  |  Up/Down + Enter  |  Esc to go back",
                _chartEditorBundleTemplateIndex, items, 0, 0, keyboard, out var action))
        {
            if (TryGetMenuItemIndex(action, out var selected) && selected < ChartEditorBundleTemplates.Length)
            {
                ChooseChartEditorBundleTemplate(selected);
            }
            return;
        }

        var mouse = GlobalInput.Mouse;
        var clicked = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
                      GlobalInput.PreviousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        if (!clicked)
            return;
        var row = ChartEditorBundleTemplateRowAt(mouse.Position);
        if (row < 0)
            return;
        _chartEditorBundleTemplateIndex = row;
        ChooseChartEditorBundleTemplate(row);
    }

    private int ChartEditorBundleTemplateRowAt(Microsoft.Xna.Framework.Point point)
    {
        var viewport = GraphicsDevice.Viewport;
        const int rowStride = 140;
        var top = (int)(viewport.Height * 0.31f);
        var row = (point.Y - top) / rowStride;
        if (point.Y < top || row < 0 || row >= ChartEditorBundleTemplates.Length)
            return -1;
        var rowTop = top + row * rowStride;
        if (point.Y >= rowTop + 124)
            return -1;
        var left = Math.Max(80, (viewport.Width - 900) / 2);
        var right = Math.Min(viewport.Width - 80, left + 900);
        return point.X >= left && point.X <= right ? row : -1;
    }

    private void ChooseChartEditorBundleTemplate(int index)
    {
        if (index < 0 || index >= ChartEditorBundleTemplates.Length)
            return;
        _chartEditorBundleTemplateIndex = index;
        _chartEditorBundleTemplate = ChartEditorBundleTemplates[index];
        _chartEditorDifficultyIndex = 0;
        _errorMessage = null;
        _startupScreen = StartupScreen.ChartEditorDifficulty;
    }

    private void DrawChartEditorBundleTemplatePicker()
    {
        if (_font is null || _startupPixel is null || _startupSpriteBatch is null)
            return;

        var viewport = GraphicsDevice.Viewport;
        const string title = "Choose Bundle Template";
        var titleSize = UnicodeTextRenderer.MeasureString(_font, title);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch!, _font, title,
            new Vector2((viewport.Width - titleSize.X) * 0.5f, viewport.Height * 0.16f), Color.White);
        const string hint = "Choose the target bundle layout  |  Up/Down + Enter  |  Esc to go back";
        var hintSize = UnicodeTextRenderer.MeasureString(_font, hint);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch!, _font, hint,
            new Vector2((viewport.Width - hintSize.X) * 0.5f, viewport.Height * 0.24f), new Color(150, 160, 175));

        var left = Math.Max(80, (viewport.Width - 900) / 2);
        var width = Math.Min(900, viewport.Width - 160);
        var top = (int)(viewport.Height * 0.31f);
        for (var i = 0; i < ChartEditorBundleTemplates.Length; i++)
        {
            var row = new Rectangle(left, top + i * 140, width, 124);
            var mouseOver = row.Contains(GlobalInput.Mouse.Position);
            var selected = i == _chartEditorBundleTemplateIndex;
            var fill = selected ? new Color(62, 62, 65) : mouseOver ? new Color(38, 38, 40) : new Color(25, 25, 27);
            _startupSpriteBatch.Draw(_startupPixel!, row, fill);
            _startupSpriteBatch.Draw(_startupPixel!, new Rectangle(row.X, row.Y, 4, row.Height),
                selected ? new Color(255, 215, 0) : new Color(90, 90, 92));
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, ChartEditorBundleTemplateLabels[i],
                new Vector2(row.X + 24, row.Y + 12), Color.White);
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, ChartEditorBundleTemplateDescriptions[i],
                new Vector2(row.X + 24, row.Y + 48), new Color(166, 174, 188));
        }
    }

    private static readonly string[] ChartEditorDifficultyNames =
        { "Easy", "Normal", "Hard", "Expert", "Extra" };
    private static readonly string[] ChartEditorDifficultyCodes =
        { "ez", "nm", "hd", "ex", "xt" };
    private string ChartEditorDifficultyDescriptionAt(int index)
    {
        var code = ChartEditorDifficultyCodes[index];
        var fileName = _chartEditorBundleTemplate switch
        {
            ChartBundleTemplate.Tsc => (code == "xt" ? "sc" : code) + ".tsc",
            ChartBundleTemplate.Bold => $"pattern_{code}.ares",
            ChartBundleTemplate.Tsts => code switch { "ez" => "easy.ares", "nm" => "normal.ares", "hd" => "hard.ares", "ex" => "expert.ares", "xt" => "sc.ares", _ => "expert.ares" },
            _ => code + ".tsc"
        };
        return $"{ChartEditorDifficultyNames[index]} chart  |  {fileName}";
    }

    private void UpdateChartEditorDifficultyPicker(KeyboardState keyboard)
    {
        if (!IsWindowInputActive())
            return;

        if (KeybindSettings.IsPressed("menu_back"))
        {
            _startupScreen = StartupScreen.ChartEditorBundleTemplate;
            _errorMessage = null;
            return;
        }
        if (KeybindSettings.IsPressed("menu_up"))
            _chartEditorDifficultyIndex = (_chartEditorDifficultyIndex + ChartEditorDifficultyNames.Length - 1) % ChartEditorDifficultyNames.Length;
        else if (KeybindSettings.IsPressed("menu_down"))
            _chartEditorDifficultyIndex = (_chartEditorDifficultyIndex + 1) % ChartEditorDifficultyNames.Length;
        else if (KeybindSettings.IsPressed("menu_confirm"))
        {
            BeginEmptyEditorChart(ChartEditorDifficultyNames[_chartEditorDifficultyIndex]);
            return;
        }

        var items = ChartEditorDifficultyNames.Select((label, i) =>
            (Label: label, Description: ChartEditorDifficultyDescriptionAt(i))).ToList();
        if (TryUpdateEditorMenuUi(
                "difficulty", "Choose Chart Difficulty",
                "Choose the difficulty to edit first  |  Up/Down + Enter  |  Esc to go back",
                _chartEditorDifficultyIndex, items, 0, 0, keyboard, out var action))
        {
            if (TryGetMenuItemIndex(action, out var selected) && selected < ChartEditorDifficultyNames.Length)
            {
                _chartEditorDifficultyIndex = selected;
                BeginEmptyEditorChart(ChartEditorDifficultyNames[selected]);
            }
            return;
        }

        var mouse = GlobalInput.Mouse;
        var clicked = mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed &&
                      GlobalInput.PreviousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        if (!clicked)
            return;
        var row = ChartEditorDifficultyRowAt(mouse.Position);
        if (row < 0)
            return;
        _chartEditorDifficultyIndex = row;
        BeginEmptyEditorChart(ChartEditorDifficultyNames[row]);
    }

    private int ChartEditorDifficultyRowAt(Microsoft.Xna.Framework.Point point)
    {
        var viewport = GraphicsDevice.Viewport;
        const int rowHeight = 72;
        var top = (int)(viewport.Height * 0.31f);
        var row = (point.Y - top) / rowHeight;
        if (point.Y < top || row < 0 || row >= ChartEditorDifficultyNames.Length)
            return -1;
        var left = Math.Max(80, (viewport.Width - 900) / 2);
        var right = Math.Min(viewport.Width - 80, left + 900);
        return point.X >= left && point.X <= right ? row : -1;
    }

    private void DrawChartEditorDifficultyPicker()
    {
        if (_font is null || _startupPixel is null || _startupSpriteBatch is null)
            return;

        var viewport = GraphicsDevice.Viewport;
        const string title = "Choose Chart Difficulty";
        var titleSize = UnicodeTextRenderer.MeasureString(_font, title);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch!, _font, title,
            new Vector2((viewport.Width - titleSize.X) * 0.5f, viewport.Height * 0.16f), Color.White);
        const string hint = "Choose the difficulty to edit first  |  Up/Down + Enter  |  Esc to go back";
        var hintSize = UnicodeTextRenderer.MeasureString(_font, hint);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch!, _font, hint,
            new Vector2((viewport.Width - hintSize.X) * 0.5f, viewport.Height * 0.24f), new Color(150, 160, 175));

        var left = Math.Max(80, (viewport.Width - 900) / 2);
        var width = Math.Min(900, viewport.Width - 160);
        var top = (int)(viewport.Height * 0.31f);
        for (var i = 0; i < ChartEditorDifficultyNames.Length; i++)
        {
            var row = new Rectangle(left, top + i * 72, width, 62);
            var mouseOver = row.Contains(GlobalInput.Mouse.Position);
            var selected = i == _chartEditorDifficultyIndex;
            var fill = selected ? new Color(62, 62, 65) : mouseOver ? new Color(38, 38, 40) : new Color(25, 25, 27);
            _startupSpriteBatch.Draw(_startupPixel!, row, fill);
            _startupSpriteBatch.Draw(_startupPixel!, new Rectangle(row.X, row.Y, 4, row.Height),
                selected ? new Color(255, 215, 0) : new Color(90, 90, 92));
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, ChartEditorDifficultyNames[i],
                new Vector2(row.X + 24, row.Y + 6), Color.White);
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, ChartEditorDifficultyDescriptionAt(i),
                new Vector2(row.X + 24, row.Y + 33), new Color(166, 174, 188));
        }
    }

    private void BeginEmptyEditorChart(string difficulty, string? destinationFolder = null)
    {
        destinationFolder ??= GetNewChartDestinationFolder();
        destinationFolder = Path.GetFullPath(destinationFolder);
        _chartEditorMode = true;
        _pendingPlayMode = false;
        _returnToGameplayAfterLoad = false;
        _preparedFpk = null;
        _pendingFpkPath = null;
        _pendingTscPath = null;
        _pendingAresPath = null;
        _pendingChartName = null;
        _pendingEditorEmptyDifficulty = difficulty;
        _pendingEditorEmptyDestinationFolder = destinationFolder;
        _errorMessage = null;
        _chartEditorLoadKind = ChartEditorLoadKind.EmptyChart;
        _chartEditorLoadSourcePath = destinationFolder;
        BeginChartEditorLoadingTransition(StartupScreen.Gameplay, Path.GetFileName(destinationFolder));
    }

    private void BeginSimpleChartLoad(string path, bool isTsc)
    {
        // Keep the picker contents until the replacement chart has loaded. If
        // parsing fails, the transition reveals the same picker so the user can
        // retry or cancel back to the editor without losing the current chart.
        var preserveChartPicker = _chartEditorMode && _startupScreen == StartupScreen.ChartPicker;
        _pendingFpkPath = null;
        _pendingChartName = null;
        _pendingTscPath = isTsc ? path : null;
        _pendingAresPath = isTsc ? null : path;
        if (!preserveChartPicker)
        {
            _chartNames.Clear();
            _chartPickerPaths.Clear();
            _chartPickerIsTscFolder = false;
            _chartPickerTitle = null;
        }
        _chartPickerLoadsIntoExistingPlayfield = false;
        _errorMessage = null;
        if (_startupScreen != StartupScreen.ChartPicker)
            _returnToGameplayAfterLoad = false;
        _pendingPlayMode = false;
        _chartEditorMode = true;
        _pendingEditorEmptyDifficulty = null;
        _chartEditorLoadKind = isTsc ? ChartEditorLoadKind.SimpleTsc : ChartEditorLoadKind.SimpleAres;
        _chartEditorLoadSourcePath = path;
        _preparedFpk = null;
        BeginChartEditorLoadingTransition(StartupScreen.Gameplay, path);
    }

    private void BeginChartEditorLoadingTransition(StartupScreen target, string item)
    {
        _chartEditorLoadStage = 0;
        _chartEditorLoadReady = false;
        _chartEditorLoadFailed = false;
        _chartEditorLoadFinalizationPrepared = false;
        _chartEditorLoadProgress = 0.02;
        _chartEditorLoadStageLabel = "PREPARING EDITOR";
        _chartEditorLoadItem = item ?? string.Empty;
        _chartEditorLoadError = null;
        _errorMessage = null;

        EnsureTransitionRuntime();
        if (_transitionRuntime is null || !_transitionRuntime.IsLoaded)
        {
            // The transition.lua file may exist but still fail to initialize or
            // execute. Do not turn that into a synchronous chart load: keep the
            // staged C# transition visible while each loading stage runs.
            BeginFallbackChartEditorLoadingTransition(target);
            return;
        }

        BeginTransition(_startupScreen, target, "chart_editor_load", StartChartEditorLoadTransition);
    }

    private bool StartChartEditorLoadTransition()
    {
        _chartEditorLoadStage = 0;
        _chartEditorLoadReady = false;
        _chartEditorLoadFailed = false;
        _chartEditorLoadFinalizationPrepared = false;
        _chartEditorLoadProgress = 0.02;
        _chartEditorLoadStageLabel = "PREPARING EDITOR";
        _chartEditorLoadError = null;
        return true;
    }

    private void AdvanceChartEditorLoadTransition()
    {
        if (_chartEditorLoadReady || _chartEditorLoadFailed)
            return;

        try
        {
            switch (_chartEditorLoadStage)
            {
                case 0:
                    if (_chartEditorLoadKind != ChartEditorLoadKind.FpkChart)
                    {
                        _chartEditorLoadPlayfield?.Dispose();
                        _chartEditorLoadPlayfield = null;
                    }

                    if (_chartEditorLoadPlayfield is null)
                    {
                        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
                        _chartEditorLoadPlayfield = new Playfield(GraphicsDevice, _font!, _skin, _laneLineEffect!, _skinSparklesEffect, _skinQuad3DEffect);
                        _chartEditorLoadPlayfield.ConfigureMenuPlayMode(false);
                        // Defer chart-dependent projection paths until the actual
                        // chart is loaded in the next stage; the pre-chart default
                        // view would otherwise build an unused empty-path cache.
                        _chartEditorLoadPlayfield.ConfigureChartEditor(true, deferChartDependentWork: true);
                        _chartEditorLoadPlayfield.SaveTscOnlyRequested += HandleSaveTscOnlyRequested;
                        _chartEditorLoadPlayfield.SaveJsonRequested += HandleSaveJsonRequested;
                        _chartEditorLoadPlayfield.SaveTscZipRequested += HandleSaveTscZipRequested;
                        _chartEditorLoadPlayfield.SaveAresRequested += HandleSaveAresRequested;
#if !TSC_PUBLISH
                        _chartEditorLoadPlayfield.SaveFpkRequested += HandleSaveFpkRequested;
#endif
                        _chartEditorLoadPlayfield.SaveTstsRequested += HandleSaveTstsRequested;
                        _chartEditorLoadPlayfield.QuickSaveRequested += HandleQuickSaveRequested;
                        _chartEditorLoadPlayfield.OpenFpkRequested += HandlePlayfieldOpenFpk;
                        _chartEditorLoadPlayfield.OpenAresRequested += HandlePlayfieldOpenAres;
                        _chartEditorLoadPlayfield.ImportEditorSongRequested += HandleImportEditorSongRequested;
                        _chartEditorLoadPlayfield.EditorMediaPickRequested += HandleEditorMediaPickRequested;
                        _chartEditorLoadPlayfield.EditorPreviewVideoExportRequested += HandleEditorPreviewVideoExportRequested;
                        _chartEditorLoadPlayfield.EditorPreviewSaveRequested += HandleEditorPreviewSaveRequested;
                        _chartEditorLoadPlayfield.EditorExitRequested += HandleEditorExitRequested;
                        _chartEditorLoadPlayfield.EditorSettingsRequested += HandleEditorSettingsRequested;
                    }

                    _chartEditorLoadProgress = 0.15;
                    _chartEditorLoadStageLabel = "INITIALIZING EDITOR";
                    _chartEditorLoadItem = string.IsNullOrWhiteSpace(_chartEditorLoadSourcePath)
                        ? (_pendingEditorEmptyDifficulty ?? "New chart")
                        : Path.GetFileName(_chartEditorLoadSourcePath);
                    _chartEditorLoadStage = 1;
                    return;

                case 1:
                    _chartEditorLoadProgress = 0.30;
                    _chartEditorLoadStageLabel = _chartEditorLoadKind switch
                    {
                        ChartEditorLoadKind.SimpleTsc => "READING TSC CHART",
                        ChartEditorLoadKind.SimpleAres => string.Equals(Path.GetExtension(_chartEditorLoadSourcePath), ".tsts", StringComparison.OrdinalIgnoreCase)
                            ? "READING TSTS BUNDLE" : "READING ARES CHART",
                        ChartEditorLoadKind.EmptyChart => "CREATING NEW CHART",
                        ChartEditorLoadKind.ZipPicker => "INSPECTING ZIP BUNDLE",
                        ChartEditorLoadKind.FpkPicker or ChartEditorLoadKind.FpkChart => "READING FPK BUNDLE",
                        ChartEditorLoadKind.Recovery => "RESTORING EDITOR SESSION",
                        _ => "LOADING CHART"
                    };
                    _chartEditorLoadStage = 2;
                    return;

                case 2:
                    if (_chartEditorLoadPlayfield is null)
                        throw new InvalidOperationException("Chart editor loading did not create a Playfield.");

                    switch (_chartEditorLoadKind)
                    {
                        case ChartEditorLoadKind.Recovery:
                        {
                            var recoveryPath = _chartEditorLoadSourcePath
                                ?? throw new InvalidOperationException("The editor recovery archive path is missing.");
                            var recoveryManifest = _pendingEditorRecoveryManifest;
                            if (recoveryManifest is null &&
                                !EditorRecoveryStorage.TryReadManifest(recoveryPath, out recoveryManifest))
                                throw new InvalidDataException("The editor recovery manifest could not be read.");
                            if (recoveryManifest is null)
                                throw new InvalidDataException("The editor recovery manifest is empty.");

                            _chartEditorLoadPlayfield.LoadChart(recoveryPath);
                            _chartEditorLoadPlayfield.RestoreEditorRecoveryState(recoveryManifest);
                            _pendingEditorRecoveryManifest = null;
                            _chartEditorLoadProgress = 0.78;
                            _chartEditorLoadStageLabel = "EDITOR SESSION RESTORED";
                            _chartEditorLoadStage = 3;
                            Program.LogRuntime(
                                $"EDITOR_RECOVERY_RESTORED difficulty={_chartEditorLoadPlayfield.CurrentEditorDifficultyCode} " +
                                $"source={_chartEditorLoadPlayfield.CurrentEditorSourcePath ?? recoveryPath}");
                            return;
                        }
                        case ChartEditorLoadKind.SimpleTsc:
                        {
                            var path = _pendingTscPath ?? throw new InvalidOperationException("No TSC chart was selected.");
                            _chartEditorLoadPlayfield.LoadTsc(path);
                            _chartEditorLoadProgress = 0.78;
                            _chartEditorLoadStageLabel = "CHART DATA LOADED";
                            _chartEditorLoadStage = 3;
                            return;
                        }
                        case ChartEditorLoadKind.SimpleAres:
                        {
                            var path = _pendingAresPath ?? throw new InvalidOperationException("No ARES/TSTS chart was selected.");
                            _chartEditorLoadPlayfield.LoadChart(path);
                            _chartEditorLoadProgress = 0.78;
                            _chartEditorLoadStageLabel = "CHART DATA LOADED";
                            _chartEditorLoadStage = 3;
                            return;
                        }
                        case ChartEditorLoadKind.EmptyChart:
                        {
                            var difficulty = _pendingEditorEmptyDifficulty ?? "Easy";
                            var destinationFolder = _pendingEditorEmptyDestinationFolder
                                ?? throw new InvalidOperationException("The new chart destination folder was not set.");
                            var songName = Path.GetFileName(destinationFolder.TrimEnd(
                                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                            if (string.IsNullOrWhiteSpace(songName))
                                songName = "Untitled Song";
                            _chartEditorLoadPlayfield.CreateEmptyEditorChart(
                                difficulty, _chartEditorBundleTemplate, songName);
                            _chartEditorLoadPlayfield.SaveEditorQuickToFolder(destinationFolder);
                            Program.LogRuntime(
                                $"EDITOR_NEW_CHART_CREATED format={_chartEditorBundleTemplate} difficulty={difficulty} destination={destinationFolder}");
                            _chartEditorLoadProgress = 0.78;
                            _chartEditorLoadStageLabel = "NEW CHART SAVED";
                            _chartEditorLoadStage = 3;
                            return;
                        }
                        case ChartEditorLoadKind.ZipPicker:
                        {
                            var path = _chartEditorLoadSourcePath ?? throw new InvalidOperationException("No ZIP chart bundle was selected.");
                            var (chartPaths, extractionRoot, pickerTitle) = InspectZipChartBundle(path);
                            if (chartPaths.Count == 0)
                                throw new InvalidDataException("No supported difficulty charts were found inside the ZIP.");

                            _pendingFpkPath = null;
                            _pendingChartName = null;
                            _pendingTscPath = null;
                            _pendingAresPath = null;
                            _chartPickerPaths.Clear();
                            _chartPickerPaths.AddRange(chartPaths);
                            _chartNames.Clear();
                            _chartNames.AddRange(chartPaths.Select(chartPath => ZipChartDisplayName(chartPath, extractionRoot)));
                            _chartPickerIsTscFolder = true;
                            _chartPickerLoadsIntoExistingPlayfield = false;
                            _chartPickerTitle = pickerTitle;
                            _chartIndex = 0;

                            if (chartPaths.Count > 1)
                            {
                                _transitionToScreen = StartupScreen.ChartPicker;
                                _chartEditorLoadProgress = 0.88;
                                _chartEditorLoadStageLabel = "CHARTS FOUND";
                                _chartEditorLoadItem = $"{chartPaths.Count} charts in {Path.GetFileName(path)}";
                                _chartEditorLoadStage = 4;
                                return;
                            }

                            var singleChart = chartPaths[0];
                            var isTsc = string.Equals(Path.GetExtension(singleChart), ".tsc", StringComparison.OrdinalIgnoreCase);
                            _pendingTscPath = isTsc ? singleChart : null;
                            _pendingAresPath = isTsc ? null : singleChart;
                            _returnToGameplayAfterLoad = false;
                            _chartEditorLoadKind = isTsc ? ChartEditorLoadKind.SimpleTsc : ChartEditorLoadKind.SimpleAres;
                            _chartEditorLoadSourcePath = singleChart;
                            _chartEditorLoadProgress = 0.52;
                            _chartEditorLoadStageLabel = "CHART FOUND";
                            _chartEditorLoadItem = _chartNames[0];
                            _chartEditorLoadStage = 6;
                            return;
                        }
                        case ChartEditorLoadKind.FpkPicker:
                        {
                            var path = _pendingFpkPath ?? throw new InvalidOperationException("No FPK bundle was selected.");
                            _chartNames.Clear();
                            _chartNames.AddRange(_chartEditorLoadPlayfield.GetFpkChartNames(path));
                            if (_chartNames.Count == 0)
                                throw new InvalidDataException("The FPK contains no .ares charts.");
                            if (_chartNames.Count > 1)
                            {
                                _chartIndex = 0;
                                _chartPickerIsTscFolder = false;
                                _chartPickerLoadsIntoExistingPlayfield = false;
                                _chartPickerTitle = "Select FPK Chart";
                                _transitionToScreen = StartupScreen.ChartPicker;
                                _chartEditorLoadProgress = 0.90;
                                _chartEditorLoadStageLabel = "CHARTS FOUND";
                                _chartEditorLoadItem = $"{_chartNames.Count} charts in {Path.GetFileName(path)}";
                                _chartEditorLoadStage = 4;
                                return;
                            }

                            _pendingChartName = _chartNames[0];
                            _preparedFpk = _chartEditorLoadPlayfield.PrepareFpk(path, _pendingChartName);
                            _chartEditorLoadProgress = 0.57;
                            _chartEditorLoadStageLabel = "PARSING FPK CHART";
                            _chartEditorLoadItem = _pendingChartName;
                            _chartEditorLoadStage = 3;
                            return;
                        }
                        case ChartEditorLoadKind.FpkChart:
                        {
                            var path = _pendingFpkPath ?? throw new InvalidOperationException("No FPK bundle was selected.");
                            var chartName = _pendingChartName ?? throw new InvalidOperationException("No FPK chart was selected.");
                            _preparedFpk = _chartEditorLoadPlayfield.PrepareFpk(path, chartName);
                            _chartEditorLoadProgress = 0.57;
                            _chartEditorLoadStageLabel = "PARSING FPK CHART";
                            _chartEditorLoadItem = chartName;
                            _chartEditorLoadStage = 3;
                            return;
                        }
                    }
                    throw new InvalidOperationException("Unknown chart editor load type.");

                case 3:
                    if (_chartEditorLoadKind is ChartEditorLoadKind.FpkPicker or ChartEditorLoadKind.FpkChart)
                    {
                        if (_chartEditorLoadPlayfield is null || _preparedFpk is null)
                            throw new InvalidOperationException("The selected FPK chart was not prepared.");
                        _chartEditorLoadPlayfield.LoadPreparedFpk(_preparedFpk);
                        _preparedFpk = null;
                        _chartEditorLoadProgress = 0.82;
                        _chartEditorLoadStageLabel = "CHART LOADED";
                        _chartEditorLoadItem = _pendingChartName ?? _chartEditorLoadItem;
                        _chartEditorLoadStage = 4;
                        return;
                    }

                    _chartEditorLoadProgress = 0.90;
                    _chartEditorLoadStageLabel = "PREPARING EDITOR VIEW";
                    _chartEditorLoadStage = 4;
                    return;

                case 4:
                    if ((_chartEditorLoadKind is ChartEditorLoadKind.FpkPicker or ChartEditorLoadKind.ZipPicker) &&
                        _transitionToScreen == StartupScreen.ChartPicker)
                    {
                        _chartEditorLoadProgress = 0.98;
                        _chartEditorLoadStageLabel = "OPENING CHART LIST";
                        _chartEditorLoadStage = 5;
                        return;
                    }

                    _chartEditorLoadProgress = 0.93;
                    _chartEditorLoadStageLabel = "FINALIZING EDITOR";
                    _chartEditorLoadStage = 5;
                    return;

                case 5:
                    if ((_chartEditorLoadKind is ChartEditorLoadKind.FpkPicker or ChartEditorLoadKind.ZipPicker) &&
                        _transitionToScreen == StartupScreen.ChartPicker)
                    {
                        // FPK selection reuses the prepared Playfield; ZIP selection
                        // only needs the extracted paths, so release its temporary one.
                        if (_chartEditorLoadKind == ChartEditorLoadKind.ZipPicker)
                        {
                            _chartEditorLoadPlayfield?.Dispose();
                            _chartEditorLoadPlayfield = null;
                        }
                        _chartEditorLoadProgress = 1.0;
                        _chartEditorLoadStageLabel = "READY";
                        _chartEditorLoadReady = true;
                        return;
                    }

                    if (_chartEditorLoadPlayfield is null)
                        throw new InvalidOperationException("The loaded chart editor is missing.");

                    // Finish the editor's one-time skin setup while the loading
                    // transition is still covering the screen. The Opus decoder
                    // runs concurrently with chart preparation; wait non-blockingly
                    // here, then create the native SoundEffect/OpenAL source on the
                    // game thread before the editor becomes visible. This prevents
                    // that full-song upload from hitching the first editor frames.
                    if (!_chartEditorLoadFinalizationPrepared)
                    {
                        var preparationStarted = Stopwatch.GetTimestamp();
                        _chartEditorLoadPlayfield.ReloadSkinForCurrentViewport();
                        _chartEditorLoadPlayfield.ConfigureChartEditor(true);
                        _chartEditorLoadFinalizationPrepared = true;
                        Program.LogRuntime(
                            $"CHART_EDITOR_FINALIZATION_PREPARED elapsedMs={Stopwatch.GetElapsedTime(preparationStarted).TotalMilliseconds:0.00}");
                    }

                    // Hit-animation texture uploads, feedback SpriteBatch/JIT setup,
                    // hit-sound voice warm-up, and editor render-target allocation
                    // used to happen lazily during the first visible editor frames.
                    // Complete those small GPU/audio-device tasks under the loading
                    // overlay, independently of the background Opus decoder.
                    if (!_chartEditorLoadPlayfield.PrepareEditorStartupGraphicsResources())
                    {
                        _chartEditorLoadProgress = Math.Max(_chartEditorLoadProgress, 0.955);
                        _chartEditorLoadStageLabel = "PREPARING GAMEPLAY RESOURCES";
                        return;
                    }

                    if (!_chartEditorLoadPlayfield.TryPrepareAudioForEditorActivation())
                    {
                        _chartEditorLoadProgress = Math.Max(_chartEditorLoadProgress, 0.97);
                        _chartEditorLoadStageLabel = "PREPARING MUSIC";
                        return;
                    }

                    Program.LogRuntime(
                        $"CHART_EDITOR_AUDIO_READY_FOR_ACTIVATION loaded={_chartEditorLoadPlayfield.IsAudioReadyForEditorActivation} " +
                        $"failed={_chartEditorLoadPlayfield.IsAudioLoadFailed}");
                    var finalizeStarted = Stopwatch.GetTimestamp();
                    var oldPlayfield = _playfield;
                    _playfield = _chartEditorLoadPlayfield;
                    _chartEditorLoadPlayfield = null;
                    if (oldPlayfield is not null && !ReferenceEquals(oldPlayfield, _playfield))
                    {
                        oldPlayfield.Dispose();
                    }

                    if (_transitionFromScreen == StartupScreen.SongSelect)
                    {
                        _songSelect?.Dispose();
                        _songSelect = null;
                    }

                    _pendingFpkPath = null;
                    _pendingChartName = null;
                    _pendingTscPath = null;
                    _pendingAresPath = null;
                    _pendingEditorEmptyDifficulty = null;
                    _returnToGameplayAfterLoad = false;
                    _chartNames.Clear();
                    _chartPickerPaths.Clear();
                    _chartPickerIsTscFolder = false;
                    _chartPickerLoadsIntoExistingPlayfield = false;
                    _chartPickerTitle = null;
                    _errorMessage = null;
                    _chartEditorLoadProgress = 1.0;
                    _chartEditorLoadStageLabel = "READY";
                    _chartEditorLoadReady = true;
                    Window.Title = "TSC | Chart Editor";
                    Program.LogRuntime(
                        $"CHART_EDITOR_LOAD_READY finalizeElapsedMs={Stopwatch.GetElapsedTime(finalizeStarted).TotalMilliseconds:0.00}");
                    return;

                case 6:
                    _chartEditorLoadProgress = Math.Max(_chartEditorLoadProgress, 0.55);
                    _chartEditorLoadStageLabel = _chartEditorLoadKind switch
                    {
                        ChartEditorLoadKind.SimpleTsc => "READING TSC CHART FROM ZIP",
                        ChartEditorLoadKind.SimpleAres => "READING ARES CHART FROM ZIP",
                        _ => "READING CHART FROM ZIP"
                    };
                    _chartEditorLoadStage = 2;
                    return;
            }
        }
        catch (Exception ex)
        {
            Program.LogRuntime($"CHART_EDITOR_LOAD_FAILED stage={_chartEditorLoadStage} error={ex}");
            _chartEditorLoadFailed = true;
            _chartEditorLoadError = $"Chart/editor load failed: {ex.Message}";
            _errorMessage = _chartEditorLoadError;
            _preparedFpk = null;
            if (_chartEditorLoadPlayfield is not null && !ReferenceEquals(_chartEditorLoadPlayfield, _playfield))
                _chartEditorLoadPlayfield.Dispose();
            _chartEditorLoadPlayfield = null;
            _pendingEditorRecoveryManifest = null;
            _chartEditorLoadStageLabel = "LOAD FAILED";
        }
    }

    private void FinishSimpleChartLoad(string path)
    {
        _pendingFpkPath = null;
        _pendingTscPath = null;
        _pendingAresPath = null;
        _pendingChartName = null;
        _errorMessage = null;
        _playfield?.ConfigureChartEditor(_chartEditorMode);
        Window.Title = "TSC | Chart Editor";
        _startupScreen = StartupScreen.Gameplay;
    }

    private const int ChartEditorSourceRowGap = 14;

    private int GetChartEditorSourceFallbackRowHeight(int index)
    {
        // Keep the fallback card height tied to its actual text bounds. The old
        // fixed 118 px height was much taller than the title/description block.
        const int titleTop = 18;
        const int descriptionTop = 58;
        const int bottomPadding = 18;

        if (_font is null || index < 0 || index >= ChartEditorSourceLabels.Length)
            return descriptionTop + 20 + bottomPadding;

        var titleHeight = UnicodeTextRenderer.MeasureString(_font, ChartEditorSourceLabels[index]).Y;
        var descriptionHeight = UnicodeTextRenderer.MeasureString(_font, ChartEditorSourceDescriptions[index]).Y;
        var contentBottom = Math.Max(titleTop + titleHeight, descriptionTop + descriptionHeight);
        return Math.Max(1, (int)Math.Ceiling(contentBottom + bottomPadding));
    }

    private void DrawChartEditorSourceChooser()
    {
        if (_font is null || _startupPixel is null || _startupSpriteBatch is null)
            return;

        var viewport = GraphicsDevice.Viewport;
        var title = "Chart Editor";
        var titleSize = UnicodeTextRenderer.MeasureString(_font, title);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, title,
            new Vector2((viewport.Width - titleSize.X) * 0.5f, viewport.Height * 0.16f), Color.White);
        var hint = "Choose what to open or create  |  Up/Down + Enter  |  Esc to go back";
        var hintSize = UnicodeTextRenderer.MeasureString(_font, hint);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, hint,
            new Vector2((viewport.Width - hintSize.X) * 0.5f, viewport.Height * 0.24f), new Color(150, 160, 175));

        var width = Math.Min(1120, viewport.Width - 96);
        var left = (viewport.Width - width) / 2;
        var rowY = (int)(viewport.Height * 0.31f);
        for (var i = 0; i < ChartEditorSourceLabels.Length; i++)
        {
            var rowHeight = GetChartEditorSourceFallbackRowHeight(i);
            var row = new Rectangle(left, rowY, width, rowHeight);
            var mouseOver = row.Contains(GlobalInput.Mouse.Position);
            var selected = i == _chartEditorSourceIndex;
            var fill = selected ? new Color(62, 62, 65) : mouseOver ? new Color(38, 38, 40) : new Color(25, 25, 27);
            _startupSpriteBatch.Draw(_startupPixel, row, fill);
            _startupSpriteBatch.Draw(_startupPixel, new Rectangle(row.X, row.Y, 4, row.Height),
                selected ? new Color(255, 215, 0) : new Color(90, 90, 92));
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, ChartEditorSourceLabels[i],
                new Vector2(row.X + 24, row.Y + 18), Color.White);
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, ChartEditorSourceDescriptions[i],
                new Vector2(row.X + 24, row.Y + 58), new Color(166, 174, 188));
            rowY += rowHeight + ChartEditorSourceRowGap;
        }

        if (!string.IsNullOrWhiteSpace(_errorMessage))
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, _errorMessage,
                new Vector2(left, viewport.Height - 24), new Color(255, 150, 150));
    }

    private void DrawChartEditorNewChartPicker()
    {
        if (_font is null || _startupPixel is null || _startupSpriteBatch is null)
            return;

        var viewport = GraphicsDevice.Viewport;
        var width = Math.Min(1120, viewport.Width - 96);
        var left = (viewport.Width - width) / 2;
        var title = "Create New Chart";
        var titleSize = UnicodeTextRenderer.MeasureString(_font, title);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, title,
            new Vector2((viewport.Width - titleSize.X) * 0.5f, 34), Color.White);
        var hint = "Select a pack, then continue to name the song folder.";
        var hintSize = UnicodeTextRenderer.MeasureString(_font, hint);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, hint,
            new Vector2((viewport.Width - hintSize.X) * 0.5f, 78), new Color(150, 160, 175));

        var listTop = (int)(viewport.Height * 0.19f);
        var rowHeight = Math.Max(48, (int)(viewport.Height * 0.065f));
        var visibleRows = Math.Max(1, (int)(viewport.Height * 0.40f / rowHeight));
        var drawnRows = Math.Min(_chartEditorPacks.Count, visibleRows);
        for (var i = 0; i < drawnRows; i++)
        {
            var pack = _chartEditorPacks[i];
            var row = new Rectangle(left, listTop + i * (rowHeight + 7), width, rowHeight);
            var mouseOver = row.Contains(GlobalInput.Mouse.Position);
            var selected = i == _chartEditorSelectedPackIndex;
            var fill = selected ? new Color(62, 62, 65) : mouseOver ? new Color(38, 38, 40) : new Color(25, 25, 27);
            _startupSpriteBatch.Draw(_startupPixel, row, fill);
            _startupSpriteBatch.Draw(_startupPixel,
                new Rectangle(row.X, row.Y, 4, row.Height),
                selected ? new Color(255, 215, 0) : new Color(90, 90, 92));
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, pack.Name,
                new Vector2(row.X + 20, row.Y + 5), Color.White);
            var description = $"{pack.SongCount} {(pack.SongCount == 1 ? "song" : "songs")}";
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, description,
                new Vector2(row.X + 20, row.Y + 28), new Color(166, 174, 188));
        }
        if (_chartEditorPacks.Count == 0)
        {
            const string noPacks = "No packs found yet. Create a pack to organize your charts.";
            var noPacksSize = UnicodeTextRenderer.MeasureString(_font, noPacks);
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, noPacks,
                new Vector2((viewport.Width - noPacksSize.X) * 0.5f, listTop + 24), new Color(166, 174, 188));
        }

        var footerY = viewport.Height - 190;
        var pathLabel = "Chart will be saved to " + GetNewChartDestinationDisplayPath();
        DrawFallbackWrappedText(pathLabel,
            new Rectangle(left, footerY, width, 30), new Color(210, 216, 226), 0.7f);

        void DrawFallbackButton(Rectangle bounds, string label, bool primary = false)
        {
            var over = bounds.Contains(GlobalInput.Mouse.Position);
            _startupSpriteBatch.Draw(_startupPixel, bounds,
                primary ? new Color(47, 87, 136) : over ? new Color(48, 52, 60) : new Color(29, 33, 41));
            var labelSize = UnicodeTextRenderer.MeasureString(_font, label);
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, label,
                new Vector2(bounds.Center.X - labelSize.X * 0.5f, bounds.Center.Y - labelSize.Y * 0.5f), Color.White);
        }

        void DrawFallbackModalBackdrop()
        {
            _startupSpriteBatch.Draw(_startupPixel,
                new Rectangle(0, 0, viewport.Width, viewport.Height), new Color(0, 0, 0, 190));
        }

        void DrawFallbackNameEntryDialog(
            (Rectangle Panel, Rectangle NameInput, Rectangle Cancel, Rectangle Confirm) layout,
            string title, string description, string fieldLabel,
            TextInputController editor, bool editing, string value, string placeholder, string confirmLabel,
            string? detailText = null)
        {
            var detailLineCount = detailText is null
                ? 0
                : Math.Max(1, WrapFallbackTextLines(detailText, layout.Panel.Width - 48, 0.7f).Count);
            DrawFallbackModalBackdrop();
            _startupSpriteBatch.Draw(_startupPixel, layout.Panel, new Color(28, 32, 40));
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, title,
                new Vector2(layout.Panel.X + 24, layout.Panel.Y + 22), Color.White);
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, description,
                new Vector2(layout.Panel.X + 24, layout.Panel.Y + 62), new Color(190, 198, 210));
            if (detailText is not null)
                DrawFallbackWrappedText(detailText,
                    new Rectangle(layout.Panel.X + 24, layout.Panel.Y + 92, layout.Panel.Width - 48,
                        Math.Max(18, detailLineCount * 18)),
                    new Color(190, 198, 210), 0.7f);
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, fieldLabel,
                new Vector2(layout.Panel.X + 24, layout.Panel.Y + 102 + detailLineCount * 18), new Color(166, 174, 188));
            DrawFallbackTextInput(layout.NameInput, editor, editing, value, placeholder);
            if (!string.IsNullOrWhiteSpace(_errorMessage))
                DrawFallbackWrappedText(_errorMessage,
                    new Rectangle(layout.Panel.X + 24, layout.Panel.Y + 178 + detailLineCount * 18,
                        layout.Panel.Width - 48, 34),
                    new Color(255, 150, 150), 0.65f);
            DrawFallbackButton(layout.Cancel, "CANCEL");
            DrawFallbackButton(layout.Confirm, confirmLabel, true);
        }

        var pickerY = footerY + 34;
        DrawFallbackButton(new Rectangle(left, pickerY, width, 42), "PICK FROM FILE EXPLORER");
        var controlGap = 10;
        var controlWidth = (width - controlGap * 2) / 3;
        var controlsY = pickerY + 52;
        DrawFallbackButton(new Rectangle(left, controlsY, controlWidth, 42),
            "FORMAT: " + ChartEditorBundleTemplateLabels[_chartEditorBundleTemplateIndex]);
        DrawFallbackButton(new Rectangle(left + controlWidth + controlGap, controlsY, controlWidth, 42),
            "DIFFICULTY: " + ChartEditorDifficultyNames[_chartEditorDifficultyIndex]);
        DrawFallbackButton(new Rectangle(left + (controlWidth + controlGap) * 2, controlsY, controlWidth, 42), "CONTINUE", true);

        var createPack = new Rectangle(left, listTop + drawnRows * (rowHeight + 7), width, 38);
        DrawFallbackButton(createPack, "+  CREATE NEW PACK");

        if (!string.IsNullOrWhiteSpace(_errorMessage))
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, _errorMessage,
                new Vector2(left, viewport.Height - 18), new Color(255, 150, 150));

        if (_chartEditorUnsortedConfirmOpen)
        {
            var panelWidth = Math.Min(600, Math.Max(1, viewport.Width - 32));
            var maxPanelHeight = Math.Max(1, viewport.Height - 32);
            var warningMessage = GetNewChartWarningMessage();
            var messageWidth = Math.Max(1, panelWidth - 48);
            var messageScale = 0.7f;
            List<string> warningLines = [];
            var lineHeight = 16f;
            var maxMessageHeight = Math.Max(1, maxPanelHeight - 152);

            // Match the shared Lua confirmation layout: fit the complete wrapped
            // description before placing the buttons, shrinking only when a small
            // display cannot accommodate the original message size.
            for (var attempt = 0; attempt < 12; attempt++)
            {
                warningLines = WrapFallbackTextLines(warningMessage, messageWidth, messageScale);
                lineHeight = Math.Max(12f, UnicodeTextRenderer.MeasureString(_font, "Ag").Y * messageScale);
                if (warningLines.Count * lineHeight <= maxMessageHeight + 0.5f || messageScale <= 0.35f)
                    break;
                messageScale = Math.Max(0.35f, messageScale * 0.9f);
            }

            var messageHeight = Math.Max(28f, warningLines.Count * lineHeight);
            var desiredPanelHeight = Math.Max(230, (int)Math.Ceiling(152 + messageHeight));
            var panelHeight = Math.Min(maxPanelHeight, desiredPanelHeight);
            var panel = new Rectangle((viewport.Width - panelWidth) / 2, (viewport.Height - panelHeight) / 2,
                panelWidth, panelHeight);
            DrawFallbackModalBackdrop();
            _startupSpriteBatch.Draw(_startupPixel, panel, new Color(28, 32, 40));
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font,
                _chartEditorWarningIncludesUnnamed ? "CONFIRM SONG FOLDER NAME?" : "SAVE UNSORTED CHART?",
                new Vector2(panel.X + 24, panel.Y + 22), Color.White);
            DrawFallbackWrappedText(warningMessage,
                new Rectangle(panel.X + 24, panel.Y + 68, messageWidth, Math.Max(1, panelHeight - 150)),
                new Color(190, 198, 210), messageScale);
            var buttonGap = 12;
            var buttonWidth = (panel.Width - 48 - buttonGap) / 2;
            var buttonY = panel.Bottom - 62;
            DrawFallbackButton(new Rectangle(panel.X + 24, buttonY, buttonWidth, 42), "CANCEL");
            DrawFallbackButton(new Rectangle(panel.X + 24 + buttonWidth + buttonGap, buttonY, buttonWidth, 42), "CREATE CHART", true);
        }

        if (!_chartEditorUnsortedConfirmOpen && _chartEditorSongFolderNameDialogOpen)
        {
            var layout = GetNewPackDialogLayout(viewport.Width, viewport.Height, includeDestination: true);
            DrawFallbackNameEntryDialog(layout,
                "CREATE NEW SONG", "Enter a name for the song folder.", "SONG FOLDER NAME",
                _chartEditorSongFolderNameEditor, _chartEditorSongFolderNameEditing,
                _chartEditorSongFolderName, "Enter a song folder name", "CREATE CHART",
                "Chart will be saved to " + GetNewChartDestinationDisplayPath());
        }

        if (!_chartEditorUnsortedConfirmOpen && _chartEditorNewPackDialogOpen)
        {
            var layout = GetNewPackDialogLayout(viewport.Width, viewport.Height);
            DrawFallbackNameEntryDialog(layout,
                "CREATE NEW PACK", "Enter a name for the pack inside .\\songs.", "PACK NAME",
                _chartEditorNewPackNameEditor, _chartEditorNewPackNameEditing,
                _chartEditorNewPackName, "Enter a pack name", "CREATE PACK");
        }
    }

    private void DrawFallbackTextInput(
        Rectangle bounds,
        TextInputController editor,
        bool editing,
        string committedText,
        string placeholder)
    {
        if (_startupSpriteBatch is null || _startupPixel is null || _font is null)
            return;

        var hovered = bounds.Contains(GlobalInput.Mouse.Position);
        var background = editing
            ? new Color(52, 60, 72)
            : hovered ? new Color(48, 52, 60) : new Color(29, 33, 41);
        _startupSpriteBatch.Draw(_startupPixel, bounds, background);

        var text = editing ? editor.Text : committedText ?? string.Empty;
        var isPlaceholder = !editing && string.IsNullOrEmpty(text);
        if (isPlaceholder)
            text = placeholder;

        var textSize = UnicodeTextRenderer.MeasureString(_font, text);
        var textLeft = bounds.Center.X - textSize.X * 0.5f;
        var textY = bounds.Center.Y - textSize.Y * 0.5f;
        if (editing)
        {
            var selectionStart = Math.Clamp(editor.SelectionStart, 0, text.Length);
            var selectionEnd = Math.Clamp(editor.SelectionEnd, selectionStart, text.Length);
            if (selectionEnd > selectionStart)
            {
                var selectionLeft = UnicodeTextRenderer.MeasureString(_font, text[..selectionStart]).X;
                var selectionWidth = UnicodeTextRenderer.MeasureString(_font, text[selectionStart..selectionEnd]).X;
                if (selectionWidth > 0)
                {
                    var selection = new Rectangle(
                        (int)MathF.Round(textLeft + selectionLeft),
                        bounds.Y + 4,
                        Math.Max(1, (int)MathF.Ceiling(selectionWidth)),
                        Math.Max(1, bounds.Height - 8));
                    _startupSpriteBatch.Draw(_startupPixel, selection, new Color(90, 104, 126));
                }
            }
        }

        var textColor = isPlaceholder ? new Color(166, 174, 188) : Color.White;
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, text,
            new Vector2(textLeft, textY), textColor);

        if (editing)
        {
            var caret = Math.Clamp(editor.Caret, 0, text.Length);
            var caretOffset = UnicodeTextRenderer.MeasureString(_font, text[..caret]).X;
            var caretBounds = new Rectangle(
                (int)MathF.Round(textLeft + caretOffset),
                bounds.Y + 7,
                2,
                Math.Max(1, bounds.Height - 14));
            _startupSpriteBatch.Draw(_startupPixel, caretBounds, Color.White);
        }
    }

    private List<string> WrapFallbackTextLines(string text, int maxWidth, float fontScale)
    {
        var lines = new List<string>();
        var font = _font;
        if (font is null)
            return lines;

        bool Fits(string value) => UnicodeTextRenderer.MeasureString(font, value).X * fontScale <= Math.Max(1, maxWidth);
        foreach (var paragraph in text.Replace("\r", string.Empty).Split('\n'))
        {
            var current = string.Empty;
            foreach (var word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = string.IsNullOrEmpty(current) ? word : current + " " + word;
                if (Fits(candidate))
                {
                    current = candidate;
                    continue;
                }

                if (!string.IsNullOrEmpty(current))
                    lines.Add(current);

                var chunk = string.Empty;
                foreach (var rune in word.EnumerateRunes())
                {
                    var glyph = rune.ToString();
                    if (!string.IsNullOrEmpty(chunk) && !Fits(chunk + glyph))
                    {
                        lines.Add(chunk);
                        chunk = glyph;
                    }
                    else
                    {
                        chunk += glyph;
                    }
                }
                current = chunk;
            }
            lines.Add(current);
        }

        return lines;
    }

    private void DrawFallbackWrappedText(string text, Rectangle bounds, Color color, float fontScale)
    {
        if (_startupSpriteBatch is null || _font is null || string.IsNullOrEmpty(text))
            return;

        var lines = WrapFallbackTextLines(text, bounds.Width, fontScale);
        var lineHeight = Math.Max(12f, UnicodeTextRenderer.MeasureString(_font, "Ag").Y * fontScale);
        float y = bounds.Y;
        foreach (var line in lines)
        {
            if (y + lineHeight > bounds.Bottom)
                break;
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, line,
                new Vector2(bounds.X, y), color, 0f, Vector2.Zero, fontScale,
                SpriteEffects.None, 0f);
            y += lineHeight;
        }
    }

    private void HandleEditorPreviewVideoExportRequested()
    {
        if (_playfield?.Chart is null || !_chartEditorMode)
            return;

        try
        {
            var songName = string.IsNullOrWhiteSpace(_playfield.Chart.Name) ? "song" : _playfield.Chart.Name;
            var invalid = Path.GetInvalidFileNameChars();
            var safeStem = new string(songName!.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();
            if (string.IsNullOrWhiteSpace(safeStem))
                safeStem = "song";

            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Filter = "MP4 video (*.mp4)|*.mp4|All files (*.*)|*.*",
                DefaultExt = "mp4",
                AddExtension = true,
                OverwritePrompt = true,
                RestoreDirectory = true,
                FileName = safeStem + "-preview.mp4",
                Title = "Export Song Preview Video"
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
                return;

            var outputPath = Path.ChangeExtension(dialog.FileName, ".mp4");
            StartEditorExport(
                "EXPORTING PREVIEW VIDEO",
                Path.GetFileName(outputPath),
                $"Exported preview video: {outputPath}",
                "Could not export preview video",
                "Preview Video Export",
                playfield => playfield.ExportEditorPreviewVideo(outputPath));
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not export preview video: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
            ShowNativeMessageBox(_errorMessage, "Preview Video Export", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }
    }

    private void HandleEditorPreviewSaveRequested(double startSeconds, double endSeconds)
    {
        var playfield = _playfield;
        if (playfield?.Chart is null || !_chartEditorMode)
            return;

        // Resolve the source directory on the main thread before the worker starts.
        // The background operation only performs audio conversion and file I/O;
        // editor metadata is committed by the completion callback on the game thread.
        var targetDirectory = playfield.GetEditorPreviewAssetDirectoryForExport();
        byte[]? bakedBytes = null;
        string? assetWriteWarning = null;
        StartEditorExport("SAVING MUSIC PREVIEW", "preview.opus",
            "Music preview saved.", "Could not save music preview", "Preview Audio",
            exportPlayfield =>
            {
                var generatedBytes = exportPlayfield.CreateBakedEditorPreviewBytesForExport(startSeconds, endSeconds);
                bakedBytes = generatedBytes;
                if (!string.IsNullOrWhiteSpace(targetDirectory))
                {
                    try
                    {
                        Directory.CreateDirectory(targetDirectory);
                        File.WriteAllBytes(Path.Combine(targetDirectory, "preview.opus"), generatedBytes);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        assetWriteWarning = ex.Message;
                    }
                }
            },
            onSuccess: exportPlayfield =>
            {
                if (bakedBytes is null)
                    throw new InvalidDataException("Preview audio generation completed without output data.");
                exportPlayfield.CompleteEditorPreviewSave(startSeconds, endSeconds, bakedBytes, targetDirectory, assetWriteWarning);
            },
            onFailure: (exportPlayfield, exception) => exportPlayfield.FailEditorPreviewSave(exception));
    }

    private void HandleEditorMediaPickRequested(string field)
    {
        if (_playfield?.Chart is null || !_chartEditorMode)
            return;
        if (string.Equals(field, "music", StringComparison.OrdinalIgnoreCase))
        {
            HandleImportEditorSongRequested();
            return;
        }
        if (string.Equals(field, "video", StringComparison.OrdinalIgnoreCase))
        {
            HandleImportEditorBackgroundVideoRequested();
            return;
        }
        if (string.Equals(field, "video_import_confirm", StringComparison.OrdinalIgnoreCase))
        {
            HandleConfirmEditorBackgroundVideoImportRequested();
            return;
        }

        var template = _playfield.CurrentEditorBundleTemplate;
        var isBold = template == ChartBundleTemplate.Bold;
        var isAlbumBig = string.Equals(field, "album_big", StringComparison.OrdinalIgnoreCase);
        if (isAlbumBig && template == ChartBundleTemplate.Tsts)
            return;

        try
        {
            using var dialog = new System.Windows.Forms.OpenFileDialog
            {
                Filter = isBold
                    ? "Album asset bundles|*.*|All files (*.*)|*.*"
                    : "Image files|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif|All files (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false,
                RestoreDirectory = true,
                Title = isAlbumBig ? "Choose Album Big Asset" : "Choose Album Asset"
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
                return;

            var bytes = File.ReadAllBytes(dialog.FileName);
            if (!isBold)
            {
                using var source = System.Drawing.Image.FromFile(dialog.FileName);
                if (!isAlbumBig && source.Width > 0 && source.Height > 0 &&
                    (source.Width > 1000 || source.Height > 1000))
                {
                    // Only resize the small album cover. Keep the source encoding:
                    // converting a photographic JPEG to PNG can make it several
                    // times larger even after reducing its pixel dimensions.
                    var scale = Math.Min(1000.0 / source.Width, 1000.0 / source.Height);
                    var targetWidth = Math.Clamp((int)Math.Round(source.Width * scale), 1, 1000);
                    var targetHeight = Math.Clamp((int)Math.Round(source.Height * scale), 1, 1000);
                    using var bitmap = new System.Drawing.Bitmap(targetWidth, targetHeight,
                        System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                    using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
                    {
                        graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                        graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        graphics.DrawImage(source,
                            new System.Drawing.Rectangle(0, 0, targetWidth, targetHeight),
                            new System.Drawing.Rectangle(0, 0, source.Width, source.Height),
                            System.Drawing.GraphicsUnit.Pixel);
                    }

                    using var stream = new MemoryStream();
                    if (source.RawFormat.Guid == System.Drawing.Imaging.ImageFormat.Jpeg.Guid)
                    {
                        // Start at high quality, lowering it only if the resized
                        // JPEG would still be larger than the original source file.
                        var jpegEncoder = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders()
                            .FirstOrDefault(codec => codec.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid);
                        if (jpegEncoder is null)
                        {
                            bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Jpeg);
                        }
                        else
                        {
                            foreach (var quality in new long[] { 90, 85, 80, 75, 70, 65 })
                            {
                                stream.SetLength(0);
                                stream.Position = 0;
                                using var encoderParameters = new System.Drawing.Imaging.EncoderParameters(1);
                                encoderParameters.Param[0] = new System.Drawing.Imaging.EncoderParameter(
                                    System.Drawing.Imaging.Encoder.Quality, quality);
                                bitmap.Save(stream, jpegEncoder, encoderParameters);
                                if (stream.Length < bytes.Length || quality == 65)
                                    break;
                            }
                        }
                    }
                    else
                    {
                        // PNG keeps alpha. Other large source formats are normalized
                        // to PNG after resizing; small images are left byte-for-byte
                        // untouched below.
                        bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                    }
                    bytes = stream.ToArray();
                }
                else if (isAlbumBig)
                {
                    // Album Big retains its existing PNG conversion and full size.
                    using var bitmap = new System.Drawing.Bitmap(source);
                    using var stream = new MemoryStream();
                    bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                    bytes = stream.ToArray();
                }
                // A small regular album image is already within the limit. Keep its
                // original bytes and encoding instead of needlessly re-encoding it.
            }
            _playfield.SetEditorAlbumArt(field, bytes, dialog.FileName);
            _errorMessage = null;
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not set {field.Replace('_', ' ')}: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
            ShowNativeMessageBox(_errorMessage, "Album Asset", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }
    }

    private void HandleImportEditorBackgroundVideoRequested()
    {
        if (_playfield?.Chart is null || !_chartEditorMode || _editorExportActive)
            return;

        try
        {
            using var dialog = new System.Windows.Forms.OpenFileDialog
            {
                Filter = "Video files|*.mp4;*.m4v;*.mov;*.mkv;*.webm;*.avi;*.wmv;*.flv;*.mpg;*.mpeg;*.m2v;*.3gp;*.ts;*.ogv|All files (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false,
                RestoreDirectory = true,
                Title = "Import Background Video"
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
                return;

            var inputPath = dialog.FileName;
            // The optional dependency prompt owns a native window, so resolve it
            // before opening the quality popup. No conversion starts until the
            // user confirms the selected quality in the skin UI.
            var ffmpeg = FindFfmpegExecutable();
            if (ffmpeg is null)
                throw ExternalDependencyPrompts.CreateFfmpegNotFoundException(
                    "prepare the selected background video for import");

            // The FFmpeg Essentials archive contains both tools, but older TSC
            // installers extracted only ffmpeg.exe. Repair that installation when
            // the companion probe is missing so source FPS detection works without
            // making users manually replace their existing FFmpeg installation.
            if (FindFfprobeExecutable(ffmpeg) is null && OperatingSystem.IsWindows())
            {
                Program.LogRuntime($"VIDEO_IMPORT_FFPROBE_MISSING ffmpeg={ffmpeg} action=offer_companion_install");
                var installResult = ShowFfmpegPrompt(
                    "detect the source video's frame rate", ffprobeRequired: true);
                if (!installResult.Installed)
                    Program.LogRuntime($"VIDEO_IMPORT_FFPROBE_INSTALL_SKIPPED installed=false error={SanitizeVideoProbeLog(installResult.ErrorMessage ?? string.Empty)} fallback=60");
            }

            // Probe the stream before opening the settings modal so the default
            // output rate can preserve the source rate when it is below 60 FPS.
            _ = TryProbeVideoInfo(inputPath, ffmpeg, out _, out var sourceFrameRate,
                out var sourceWidth, out var sourceHeight);
            _playfield.OpenEditorBackgroundVideoImportSettings(inputPath, sourceFrameRate, sourceWidth, sourceHeight);
            _errorMessage = null;
        }
        catch (FfmpegNotFoundException ex)
        {
            // The dependency prompt has already been shown on the game thread.
            _errorMessage = $"Could not import background video: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not import background video: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
            ShowNativeMessageBox(_errorMessage, "Import Background Video", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }
    }

    private void HandleConfirmEditorBackgroundVideoImportRequested()
    {
        var playfield = _playfield;
        if (playfield?.Chart is null || !_chartEditorMode || _editorExportActive ||
            !playfield.TryGetEditorBackgroundVideoImportRequest(out var inputPath, out var quality,
                out var outputFormat, out var outputFrameRate, out var outputWidth, out var outputHeight))
            return;

        try
        {
            var ffmpeg = FindFfmpegExecutable();
            if (ffmpeg is null)
                throw ExternalDependencyPrompts.CreateFfmpegNotFoundException(
                    $"import the selected background video and convert it to {outputFormat.ToUpperInvariant()}");

            if (!File.Exists(inputPath))
                throw new FileNotFoundException("The selected background video could not be found.", inputPath);

            var inputName = Path.GetFileName(inputPath);
            playfield.SaveEditorBackgroundVideoImportQuality();
            playfield.CloseEditorBackgroundVideoImportSettings();
            byte[]? videoBytes = null;
            var outputExtension = outputFormat == "mp4" ? ".mp4" : ".webm";
            StartEditorExport(
                "IMPORTING BACKGROUND VIDEO",
                inputName,
                "Background video imported.",
                "Could not import background video",
                "Background Video Import",
                exportPlayfield =>
                {
                    ReportEditorExportProgress(0.08, "ANALYZING SOURCE VIDEO", inputName);
                    var progressOutputWidth = outputWidth;
                    var progressOutputHeight = outputHeight;
                    videoBytes = ConvertBackgroundVideo(inputPath, quality, outputFormat, outputFrameRate,
                        outputWidth, outputHeight, ffmpeg, fraction =>
                    {
                        var progress = 0.08 + 0.84 * Math.Clamp(fraction, 0.0, 1.0);
                        ReportEditorExportProgress(progress,
                            $"CONVERTING TO {outputFormat.ToUpperInvariant()} · {progressOutputWidth}x{progressOutputHeight} · {outputFrameRate.ToString("0.###", CultureInfo.InvariantCulture)} FPS",
                            inputName);
                    }, (actualWidth, actualHeight) =>
                    {
                        progressOutputWidth = actualWidth;
                        progressOutputHeight = actualHeight;
                    });
                    ReportEditorExportProgress(0.94, $"VALIDATING {outputFormat.ToUpperInvariant()}", inputName);
                },
                onSuccess: exportPlayfield =>
                {
                    if (videoBytes is null || videoBytes.Length == 0)
                        throw new InvalidDataException($"Video conversion completed without {outputFormat.ToUpperInvariant()} output data.");
                    exportPlayfield.SetEditorSongVideo(videoBytes, inputPath, outputExtension);
                });
            _errorMessage = null;
        }
        catch (FfmpegNotFoundException ex)
        {
            _errorMessage = $"Could not import background video: {ex.Message}";
            playfield.SetStatusMessage(_errorMessage);
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not import background video: {ex.Message}";
            playfield.SetStatusMessage(_errorMessage);
            ShowNativeMessageBox(_errorMessage, "Import Background Video", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }
    }

    private static (int Width, int Height) GetBackgroundVideoOutputResolution(
        int sourceWidth, int sourceHeight, int maxWidth, int maxHeight)
    {
        if (sourceWidth < 2 || sourceHeight < 2)
            return (maxWidth, maxHeight);

        var scale = Math.Min(1.0, Math.Min(maxWidth / (double)sourceWidth, maxHeight / (double)sourceHeight));
        // FFmpeg rounds scaled dimensions to the nearest even value when it is
        // shrinking, but does not enlarge an odd-sized source just to reach even.
        var width = Math.Max(2, scale >= 1.0
            ? (int)Math.Floor(sourceWidth * scale / 2.0) * 2
            : (int)Math.Round(sourceWidth * scale / 2.0, MidpointRounding.AwayFromZero) * 2);
        var height = Math.Max(2, scale >= 1.0
            ? (int)Math.Floor(sourceHeight * scale / 2.0) * 2
            : (int)Math.Round(sourceHeight * scale / 2.0, MidpointRounding.AwayFromZero) * 2);
        return (Math.Min(maxWidth, width), Math.Min(maxHeight, height));
    }

    private static byte[] ConvertBackgroundVideo(
        string inputPath, int requestedQuality, string outputFormat, double requestedFrameRate,
        int requestedWidth, int requestedHeight, string ffmpeg, Action<double>? reportProgress = null,
        Action<int, int>? reportOutputResolution = null)
    {
        var quality = GameConfig.NormalizeBackgroundVideoQuality(requestedQuality);
        var frameRate = double.IsFinite(requestedFrameRate)
            ? Math.Clamp(requestedFrameRate, 1.0, 60.0)
            : 60.0;
        var frameRateText = frameRate.ToString("0.######", CultureInfo.InvariantCulture);
        var outputMaxWidth = Math.Clamp(requestedWidth, 2, 1920) & ~1;
        var outputMaxHeight = Math.Clamp(requestedHeight, 2, 1080) & ~1;
        var isMp4 = string.Equals(outputFormat, "mp4", StringComparison.OrdinalIgnoreCase);
        var extension = isMp4 ? ".mp4" : ".webm";
        // Keep the TSC-1206 quality-to-bitrate range, but scale the per-second
        // budget relative to the SOURCE frame rate rather than a fixed 60 FPS.
        // This distinction is important: a native 30 FPS source imported at 30 FPS
        // must receive the full 30 FPS budget, not half of it. Lowering that same
        // source to 15 FPS halves the per-second budget while preserving roughly
        // the same bits per retained frame. The CRF target remains unchanged.
        // When source FPS is genuinely unknown, preserve the existing 60 FPS
        // fallback behavior for the budget calculation as well.
        var crf = isMp4
            ? (int)Math.Round(30.0 - quality * 0.10, MidpointRounding.AwayFromZero)
            : (int)Math.Round(40.0 - quality * 0.14, MidpointRounding.AwayFromZero);
        var threadCount = Math.Clamp(Environment.ProcessorCount - 1, 2, 8);
        var outputPath = Path.Combine(Path.GetTempPath(), $"tsc_background_video_{Guid.NewGuid():N}{extension}");
        try
        {
            var probedFrameCount = TryProbeVideoInfo(inputPath, ffmpeg,
                out var durationSeconds, out var probedSourceFrameRate, out var sourceWidth, out var sourceHeight);
            var (displayOutputWidth, displayOutputHeight) = GetBackgroundVideoOutputResolution(
                sourceWidth, sourceHeight, outputMaxWidth, outputMaxHeight);
            reportOutputResolution?.Invoke(displayOutputWidth, displayOutputHeight);
            var sourceFrameRateForBudget = double.IsFinite(probedSourceFrameRate) &&
                probedSourceFrameRate >= 1.0
                ? probedSourceFrameRate
                : 60.0;
            var frameRateScale = Math.Clamp(frameRate / sourceFrameRateForBudget, 0.01, 1.0);
            var bitrateKbps = Math.Max(64, (int)Math.Round((400 + quality * 14) * frameRateScale,
                MidpointRounding.AwayFromZero));
            var maxRateKbps = Math.Max(bitrateKbps,
                (int)Math.Ceiling(bitrateKbps * 1.25 / 50.0) * 50);
            var bufferKbps = Math.Max(128, maxRateKbps * 2);
            Program.LogRuntime(
                $"VIDEO_IMPORT_ENCODER_CONFIG format={(isMp4 ? "mp4" : "webm")} " +
                $"source_fps={FormatProbeRate(probedSourceFrameRate)} budget_source_fps={sourceFrameRateForBudget.ToString("0.######", CultureInfo.InvariantCulture)} " +
                $"output_fps={frameRateText} fps_budget_scale={frameRateScale.ToString("0.####", CultureInfo.InvariantCulture)} " +
                $"source_resolution={(sourceWidth > 0 && sourceHeight > 0 ? $"{sourceWidth}x{sourceHeight}" : "unknown")} " +
                $"output_max_resolution={outputMaxWidth}x{outputMaxHeight} " +
                $"quality={quality} crf={crf} bitrate_budget_kbps={bitrateKbps} " +
                $"maxrate_kbps={maxRateKbps} bufsize_kbits={bufferKbps} " +
                "rate_control=source_relative_constrained_crf");
            // The fps filter creates evenly spaced output timestamps. Keep those
            // timestamps intact at the muxer instead of performing a second
            // drop/duplicate pass that can make WebM cadence uneven.
            var totalFrames = durationSeconds > 0
                ? (long)Math.Ceiling(durationSeconds * frameRate - 1e-6)
                : probedFrameCount;
            long durationMicroseconds = durationSeconds > 0
                ? (long)Math.Round(durationSeconds * 1_000_000.0)
                : 0;
            var start = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            var encoderArguments = new List<string>
            {
                "-hide_banner", "-loglevel", "info", "-y", "-i", inputPath,
                "-map", "0:v:0", "-an", "-sn", "-dn",
                "-vf", $"scale=w='min({outputMaxWidth},iw)':h='min({outputMaxHeight},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2,fps=fps={frameRateText}:round=near"
            };
            if (isMp4)
            {
                encoderArguments.AddRange(new[]
                {
                    "-c:v", "libx264", "-preset", "veryfast",
                    "-crf", crf.ToString(CultureInfo.InvariantCulture),
                    "-maxrate", $"{maxRateKbps}k", "-bufsize", $"{bufferKbps}k",
                    "-threads", threadCount.ToString(CultureInfo.InvariantCulture),
                    "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-f", "mp4"
                });
            }
            else
            {
                encoderArguments.AddRange(new[]
                {
                    "-c:v", "libvpx-vp9", "-deadline", "realtime", "-cpu-used", "8",
                    "-crf", crf.ToString(CultureInfo.InvariantCulture),
                    "-b:v", $"{bitrateKbps}k", "-maxrate", $"{maxRateKbps}k", "-bufsize", $"{bufferKbps}k",
                    // VP9 constrained-quality mode combines CRF with a bitrate
                    // budget. Scale that budget relative to source FPS so lowering
                    // FPS reduces size without cutting bits per retained frame.
                    // Tiled VP9 frames can be decoded in parallel. Disable lookahead
                    // and alt-ref frames for a simple, deterministic playback cadence.
                    "-tile-columns", "2", "-frame-parallel", "1",
                    "-lag-in-frames", "0", "-auto-alt-ref", "0",
                    "-row-mt", "1", "-threads", threadCount.ToString(CultureInfo.InvariantCulture),
                    "-pix_fmt", "yuv420p", "-f", "webm"
                });
            }
            encoderArguments.AddRange(new[]
            {
                "-fps_mode", "passthrough",
                "-progress", "pipe:1", "-stats_period", "0.25", "-nostats", outputPath
            });
            foreach (var argument in encoderArguments)
                start.ArgumentList.Add(argument);

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start FFmpeg.");
            var stderrBuilder = new StringBuilder();
            var stderrTask = Task.Run(() =>
            {
                string? line;
                while ((line = process.StandardError.ReadLine()) is not null)
                {
                    if (stderrBuilder.Length < 8000)
                        stderrBuilder.AppendLine(line);

                    if (durationMicroseconds <= 0)
                    {
                        var durationMatch = Regex.Match(line,
                            @"Duration:\s*(?<duration>\d{2}:\d{2}:\d{2}(?:\.\d+)?)",
                            RegexOptions.CultureInvariant);
                        if (durationMatch.Success && TimeSpan.TryParse(durationMatch.Groups["duration"].Value,
                                CultureInfo.InvariantCulture, out var parsedDuration) && parsedDuration.TotalSeconds > 0)
                        {
                            Interlocked.CompareExchange(ref durationMicroseconds,
                                (long)Math.Round(parsedDuration.TotalSeconds * 1_000_000.0), 0);
                        }
                    }
                }
            });
            var progressTask = Task.Run(() =>
            {
                string? line;
                while ((line = process.StandardOutput.ReadLine()) is not null)
                {
                    if (line.StartsWith("out_time=", StringComparison.Ordinal) &&
                        TimeSpan.TryParse(line[9..], CultureInfo.InvariantCulture, out var outTime))
                    {
                        var total = Interlocked.Read(ref durationMicroseconds);
                        if (total > 0)
                            reportProgress?.Invoke(Math.Clamp(outTime.TotalSeconds * 1_000_000.0 / total, 0.0, 1.0));
                    }
                    else if (line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                             long.TryParse(line[12..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var outMicroseconds))
                    {
                        var total = Interlocked.Read(ref durationMicroseconds);
                        if (total > 0)
                            reportProgress?.Invoke(Math.Clamp(outMicroseconds / (double)total, 0.0, 1.0));
                    }
                    else if (line.StartsWith("frame=", StringComparison.Ordinal) &&
                             long.TryParse(line[6..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var encodedFrames))
                    {
                        var total = Interlocked.Read(ref totalFrames);
                        if (total > 0)
                            reportProgress?.Invoke(Math.Clamp(encodedFrames / (double)total, 0.0, 1.0));
                    }
                    else if (string.Equals(line, "progress=end", StringComparison.Ordinal))
                    {
                        reportProgress?.Invoke(1.0);
                    }
                }
            });
            process.WaitForExit();
            Task.WaitAll(stderrTask, progressTask);
            var stderr = stderrBuilder.ToString();
            if (process.ExitCode != 0 || !File.Exists(outputPath) || new FileInfo(outputPath).Length <= 4)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? $"FFmpeg did not produce an {outputFormat.ToUpperInvariant()} video." : stderr.Trim();
                if (detail.Length > 1200) detail = detail[..1200];
                throw new InvalidDataException($"Video conversion failed: {detail}");
            }

            var outputFrameCount = TryProbeVideoInfo(outputPath, ffmpeg,
                out var outputDurationSeconds, out var actualOutputFrameRate,
                out var actualOutputWidth, out var actualOutputHeight);
            var outputResolutionValid = actualOutputWidth > 0 && actualOutputHeight > 0 &&
                actualOutputWidth <= outputMaxWidth && actualOutputHeight <= outputMaxHeight;
            Program.LogRuntime(
                $"VIDEO_IMPORT_OUTPUT_RESOLUTION_VALIDATION format={outputFormat} " +
                $"requested_max={outputMaxWidth}x{outputMaxHeight} " +
                $"actual={(actualOutputWidth > 0 && actualOutputHeight > 0 ? $"{actualOutputWidth}x{actualOutputHeight}" : "unknown")} " +
                $"passed={outputResolutionValid.ToString().ToLowerInvariant()}");
            if (actualOutputWidth > 0 && actualOutputHeight > 0 && !outputResolutionValid)
                throw new InvalidDataException(
                    $"The converted video is {actualOutputWidth}x{actualOutputHeight}, " +
                    $"which exceeds the selected maximum of {outputMaxWidth}x{outputMaxHeight}.");
            if (actualOutputFrameRate > 0.0)
            {
                var frameRateTolerance = Math.Max(0.1, frameRate * 0.01);
                var frameRateMatches = Math.Abs(actualOutputFrameRate - frameRate) <= frameRateTolerance;
                Program.LogRuntime(
                    $"VIDEO_IMPORT_OUTPUT_FPS_VALIDATION format={outputFormat} " +
                    $"requested={frameRateText} actual={FormatProbeRate(actualOutputFrameRate)} " +
                    $"duration={outputDurationSeconds.ToString("0.###", CultureInfo.InvariantCulture)} " +
                    $"frames={outputFrameCount} passed={frameRateMatches.ToString().ToLowerInvariant()}");
                if (!frameRateMatches)
                {
                    throw new InvalidDataException(
                        $"The converted video reports {actualOutputFrameRate.ToString("0.###", CultureInfo.InvariantCulture)} FPS, " +
                        $"but {frameRateText} FPS was requested.");
                }
            }
            else
            {
                Program.LogRuntime(
                    $"VIDEO_IMPORT_OUTPUT_FPS_VALIDATION format={outputFormat} " +
                    $"requested={frameRateText} actual=unknown frames={outputFrameCount} passed=unverified");
            }

            var bytes = File.ReadAllBytes(outputPath);
            var validContainer = isMp4
                ? bytes.Length >= 12 && Encoding.ASCII.GetString(bytes, 4, 4) == "ftyp"
                : bytes.Length >= 4 && bytes.AsSpan(0, 4).SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 });
            if (!validContainer)
                throw new InvalidDataException($"FFmpeg output did not have a valid {outputFormat.ToUpperInvariant()} container signature.");
            reportProgress?.Invoke(1.0);
            return bytes;
        }
        finally
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { /* best-effort temporary cleanup */ }
        }
    }

    private static long TryProbeVideoInfo(
        string inputPath, string ffmpeg, out double durationSeconds, out double sourceFrameRate,
        out int sourceWidth, out int sourceHeight)
    {
        durationSeconds = 0.0;
        sourceFrameRate = 0.0;
        sourceWidth = 0;
        sourceHeight = 0;
        var ffprobe = FindFfprobeExecutable(ffmpeg);
        if (ffprobe is null)
        {
            Program.LogRuntime($"VIDEO_IMPORT_FPS_PROBE_UNAVAILABLE ffmpeg={ffmpeg} fallback=60");
            return 0;
        }

        try
        {
            Program.LogRuntime($"VIDEO_IMPORT_FPS_PROBE_STARTED probe={ffprobe} input={inputPath}");
            var start = new ProcessStartInfo
            {
                FileName = ffprobe,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            foreach (var argument in new[]
            {
                "-v", "error", "-select_streams", "v:0",
                "-show_entries", "format=duration:stream=duration,nb_frames,avg_frame_rate,r_frame_rate,width,height",
                "-of", "default=noprint_wrappers=1", inputPath
            })
                start.ArgumentList.Add(argument);

            using var process = Process.Start(start);
            if (process is null)
                return 0;
            // Drain both redirected streams concurrently so an FFprobe warning
            // cannot fill stderr and block stdout while the import dialog is opening.
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            var output = outputTask.GetAwaiter().GetResult();
            var error = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
            {
                Program.LogRuntime($"VIDEO_IMPORT_FPS_PROBE_FAILED probe={ffprobe} exitCode={process.ExitCode} stderr={SanitizeVideoProbeLog(error)} output={SanitizeVideoProbeLog(output)}");
                return 0;
            }

            long frameCount = 0;
            double averageFrameRate = 0.0;
            double nominalFrameRate = 0.0;
            foreach (var line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var separator = line.IndexOf('=');
                if (separator <= 0 || separator >= line.Length - 1)
                    continue;
                var key = line[..separator];
                var value = line[(separator + 1)..];
                if (string.Equals(key, "duration", StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedDuration) &&
                    double.IsFinite(parsedDuration) && parsedDuration > durationSeconds)
                    durationSeconds = parsedDuration;
                else if (string.Equals(key, "nb_frames", StringComparison.OrdinalIgnoreCase) &&
                         long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedFrames) &&
                         parsedFrames > frameCount)
                    frameCount = parsedFrames;
                else if (string.Equals(key, "avg_frame_rate", StringComparison.OrdinalIgnoreCase))
                {
                    averageFrameRate = ParseProbeFrameRate(value);
                }
                else if (string.Equals(key, "r_frame_rate", StringComparison.OrdinalIgnoreCase))
                {
                    nominalFrameRate = ParseProbeFrameRate(value);
                }
                else if (string.Equals(key, "width", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedWidth) &&
                         parsedWidth > 0)
                {
                    sourceWidth = parsedWidth;
                }
                else if (string.Equals(key, "height", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedHeight) &&
                         parsedHeight > 0)
                {
                    sourceHeight = parsedHeight;
                }
            }

            // avg_frame_rate reflects the stream's actual average cadence and is
            // preferred for VFR inputs. r_frame_rate is a fallback for files
            // whose average rate is absent or reported as 0/0.
            sourceFrameRate = averageFrameRate > 0.0 ? averageFrameRate : nominalFrameRate;
            if (durationSeconds <= 0 && frameCount > 0 && sourceFrameRate > 0.0)
                durationSeconds = frameCount / sourceFrameRate;
            Program.LogRuntime(
                $"VIDEO_IMPORT_FPS_PROBE_RESULT probe={ffprobe} avg={FormatProbeRate(averageFrameRate)} nominal={FormatProbeRate(nominalFrameRate)} selected={FormatProbeRate(sourceFrameRate)} " +
                $"resolution={(sourceWidth > 0 && sourceHeight > 0 ? $"{sourceWidth}x{sourceHeight}" : "unknown")} " +
                $"duration={durationSeconds.ToString("0.###", CultureInfo.InvariantCulture)} frames={frameCount}");
            return frameCount;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
                                   System.ComponentModel.Win32Exception or ArgumentException)
        {
            Program.LogRuntime($"VIDEO_IMPORT_FPS_PROBE_EXCEPTION probe={ffprobe} error={ex.GetType().Name}:{SanitizeVideoProbeLog(ex.Message)} fallback=60");
            durationSeconds = 0.0;
            sourceFrameRate = 0.0;
            sourceWidth = 0;
            sourceHeight = 0;
            return 0;
        }
    }

    private static string FormatProbeRate(double value)
        => value > 0.0 && double.IsFinite(value)
            ? value.ToString("0.######", CultureInfo.InvariantCulture)
            : "unknown";

    private static string SanitizeVideoProbeLog(string value)
    {
        var sanitized = Regex.Replace(value ?? string.Empty, @"[\r\n\t]+", " ").Trim();
        return sanitized.Length <= 400 ? sanitized : sanitized[..400];
    }

    private static string? FindFfprobeExecutable(string ffmpeg)
    {
        var executableName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var candidates = new List<string>();
        var configured = Environment.GetEnvironmentVariable("FFPROBE_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (File.Exists(configured))
                candidates.Add(configured);
            else if (Directory.Exists(configured))
                candidates.Add(Path.Combine(configured, executableName));
        }

        // Prefer the probe binary that belongs to the exact FFmpeg build selected
        // for conversion. Some installs put ffmpeg.exe in the project root while
        // ffprobe.exe lives under tools\ffmpeg\<build>\bin, so also search
        // the known tools trees rather than silently treating the source rate as
        // unknown and forcing the normal 60 FPS fallback.
        try
        {
            var ffmpegDirectory = Path.GetDirectoryName(Path.GetFullPath(ffmpeg));
            if (!string.IsNullOrWhiteSpace(ffmpegDirectory))
                candidates.Add(Path.Combine(ffmpegDirectory, executableName));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Program.LogRuntime($"VIDEO_IMPORT_FPS_PROBE_FFMPEG_PATH_INVALID error={ex.GetType().Name}");
        }

        var toolRoots = new[]
        {
            Path.Combine(UserDataPaths.GameRootDirectory, "tools"),
            Path.Combine(UserDataPaths.GameRootDirectory, "Tools"),
            Path.Combine(AppContext.BaseDirectory, "tools"),
            Path.Combine(AppContext.BaseDirectory, "Tools")
        };
        foreach (var root in toolRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root))
                continue;

            candidates.Add(Path.Combine(root, executableName));
            try
            {
                // The project's common FFmpeg archive layout is
                // tools/ffmpeg/<build>/bin/{ffmpeg,ffprobe}.exe.
                foreach (var ffmpegRoot in Directory.EnumerateDirectories(root, "ffmpeg*", SearchOption.TopDirectoryOnly))
                {
                    candidates.Add(Path.Combine(ffmpegRoot, executableName));
                    candidates.Add(Path.Combine(ffmpegRoot, "bin", executableName));
                    try
                    {
                        foreach (var buildDirectory in Directory.EnumerateDirectories(ffmpegRoot, "*", SearchOption.TopDirectoryOnly))
                        {
                            candidates.Add(Path.Combine(buildDirectory, executableName));
                            candidates.Add(Path.Combine(buildDirectory, "bin", executableName));
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Program.LogRuntime($"VIDEO_IMPORT_FPS_PROBE_SEARCH_WARNING root={ffmpegRoot} error={ex.GetType().Name}");
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Program.LogRuntime($"VIDEO_IMPORT_FPS_PROBE_SEARCH_WARNING root={root} error={ex.GetType().Name}");
            }
        }

        // Search PATH last: prefer the FFprobe bundled beside the project FFmpeg
        // tools over an unrelated system installation that may be a different build.
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            candidates.Add(Path.Combine(directory, executableName));

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        foreach (var candidate in candidates.Distinct(comparer))
        {
            try
            {
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // Keep trying the remaining candidate locations.
            }
        }
        return null;
    }

    private static double ParseProbeFrameRate(string value)
    {
        var parts = value.Split('/', 2);
        double rate;
        if (parts.Length == 2 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) &&
            double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var denominator) &&
            numerator > 0.0 && denominator > 0.0)
        {
            rate = numerator / denominator;
        }
        else if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out rate))
        {
            return 0.0;
        }
        return double.IsFinite(rate) && rate > 0.0 && rate <= 1000.0 ? rate : 0.0;
    }

    private void HandleImportEditorSongRequested()
    {
        if (_playfield?.Chart is null || !_chartEditorMode)
            return;

        try
        {
            using var dialog = new System.Windows.Forms.OpenFileDialog
            {
                Filter = "Audio files|*.opus;*.ogg;*.mp3;*.wav;*.flac;*.m4a;*.aac;*.wma;*.aiff;*.aif;*.mp4|All files (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false,
                RestoreDirectory = true,
                Title = "Import Song Audio (convert to Opus)"
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
                return;

            // Retain the original selected file bytes for the whole editor session.
            // Volume changes are re-rendered from these bytes instead of repeatedly
            // processing the previously baked Opus output.
            var originalAudioBytes = File.ReadAllBytes(dialog.FileName);
            var opusBytes = string.Equals(Path.GetExtension(dialog.FileName), ".opus", StringComparison.OrdinalIgnoreCase)
                ? originalAudioBytes.ToArray()
                : ConvertAudioFileToOpus(dialog.FileName);
            _playfield.SetEditorSongAudio(opusBytes, dialog.FileName, originalAudioBytes);
            _errorMessage = null;
        }
        catch (FfmpegNotFoundException ex)
        {
            // The dependency prompt has already been shown. Keep the detail in the
            // status line without opening a second, redundant dialog.
            _errorMessage = $"Could not import song audio: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not import song audio: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
            ShowNativeMessageBox(_errorMessage, "Import Song", System.Windows.Forms.MessageBoxButtons.OK,
                System.Windows.Forms.MessageBoxIcon.Error);
        }
    }

    private static byte[] ConvertAudioFileToOpus(string inputPath)
    {
        var ffmpeg = FindFfmpegExecutable();
        if (ffmpeg is null)
            throw ExternalDependencyPrompts.CreateFfmpegNotFoundException("import the selected audio and convert it to Opus");

        var outputPath = Path.Combine(Path.GetTempPath(), $"tsc_import_{Guid.NewGuid():N}.opus");
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            start.ArgumentList.Add("-hide_banner");
            start.ArgumentList.Add("-loglevel");
            start.ArgumentList.Add("error");
            start.ArgumentList.Add("-y");
            start.ArgumentList.Add("-i");
            start.ArgumentList.Add(inputPath);
            start.ArgumentList.Add("-map");
            start.ArgumentList.Add("0:a:0");
            start.ArgumentList.Add("-vn");
            start.ArgumentList.Add("-ac");
            start.ArgumentList.Add("2");
            start.ArgumentList.Add("-ar");
            start.ArgumentList.Add("48000");
            start.ArgumentList.Add("-c:a");
            start.ArgumentList.Add("libopus");
            start.ArgumentList.Add("-b:a");
            start.ArgumentList.Add("160k");
            start.ArgumentList.Add("-application");
            start.ArgumentList.Add("audio");
            start.ArgumentList.Add("-vbr");
            start.ArgumentList.Add("on");
            start.ArgumentList.Add("-f");
            start.ArgumentList.Add("opus");
            start.ArgumentList.Add(outputPath);

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start FFmpeg.");
            var stderr = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0 || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? "FFmpeg did not produce an Opus file." : stderr.Trim();
                if (detail.Length > 1200)
                    detail = detail[..1200];
                throw new InvalidDataException($"Audio conversion failed: {detail}");
            }
            return File.ReadAllBytes(outputPath);
        }
        finally
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { /* best-effort temp cleanup */ }
        }
    }

    private static string? FindFfmpegExecutable()
        => FfmpegExecutableResolver.FindExecutable();

    private static string GetTscDifficultyFileName(string difficultyCode)
        => string.Equals(difficultyCode, "xt", StringComparison.OrdinalIgnoreCase)
            ? "sc.tsc"
            : $"{difficultyCode}.tsc";

    private string? ResolveDifficultyOutputPath(string selectedPath, string requiredFileName, string formatLabel)
    {
        var selectedFullPath = Path.GetFullPath(selectedPath);
        var directory = Path.GetDirectoryName(selectedFullPath) ?? Directory.GetCurrentDirectory();
        var requiredPath = Path.GetFullPath(Path.Combine(directory, requiredFileName));
        if (string.Equals(selectedFullPath, requiredPath, StringComparison.OrdinalIgnoreCase))
            return requiredPath;

        if (File.Exists(requiredPath))
        {
            var result = ShowNativeMessageBox(
                $"Difficulty-based naming uses '{requiredFileName}'. Replace the existing file?\n\n{requiredPath}",
                $"Replace {formatLabel}",
                System.Windows.Forms.MessageBoxButtons.YesNo,
                System.Windows.Forms.MessageBoxIcon.Warning);
            if (result != System.Windows.Forms.DialogResult.Yes)
                return null;
        }
        return requiredPath;
    }

    private void HandleSaveTscOnlyRequested()
    {
        if (_playfield?.Chart is null)
            return;
        try
        {
            var defaultFileName = GetTscDifficultyFileName(_playfield.CurrentEditorDifficultyCode);
            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Filter = "TSC chart files (*.tsc)|*.tsc|All files (*.*)|*.*",
                DefaultExt = "tsc", AddExtension = true, OverwritePrompt = true,
                RestoreDirectory = true, FileName = defaultFileName,
                Title = "Export Chart as TSC Only"
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
                return;
            var outputPath = ResolveDifficultyOutputPath(dialog.FileName, defaultFileName, "TSC chart");
            if (outputPath is null)
                return;
            StartEditorExport("EXPORTING TSC CHART", Path.GetFileName(outputPath),
                $"Exported TSC only: {outputPath}", "Could not export TSC only", "Chart Export",
                playfield => playfield.SaveEditorChartAsTsc(outputPath, writeSongJsonSidecar: false));
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not export TSC only: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
        }
    }

    private void HandleSaveJsonRequested()
    {
        if (_playfield?.Chart is null)
            return;
        try
        {
            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Filter = "JSON files (*.json)|*.json|All files (*.*)|*.*",
                DefaultExt = "json", AddExtension = true, OverwritePrompt = true,
                RestoreDirectory = true, FileName = "song.json",
                Title = "Export Song Metadata as JSON"
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
                return;
            var output = Path.ChangeExtension(dialog.FileName, ".json");
            StartEditorExport("EXPORTING SONG JSON", Path.GetFileName(output),
                $"Exported JSON: {output}", "Could not export JSON", "Chart Export",
                playfield => playfield.SaveEditorSongJson(output));
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not export JSON: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
        }
    }

    private void HandleSaveTscZipRequested()
    {
        if (_playfield?.Chart is null)
            return;
        try
        {
            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Filter = "TSC bundles (*.zip)|*.zip|All files (*.*)|*.*",
                DefaultExt = "zip", AddExtension = true, OverwritePrompt = true,
                RestoreDirectory = true, FileName = _playfield.SuggestedTscZipFileName,
                Title = "Export TSC Bundle as ZIP"
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
                return;
            var output = Path.ChangeExtension(dialog.FileName, ".zip");
            StartEditorExport("PACKAGING TSC ZIP", Path.GetFileName(output),
                $"Exported TSC ZIP: {output}", "Could not export TSC ZIP", "Chart Export",
                playfield => playfield.SaveEditorChartAsTscZip(output));
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not export TSC ZIP: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
        }
    }

    private void HandleSaveAresRequested()
    {
        if (_playfield?.Chart is null)
            return;

        try
        {
            var aresDefaultName = _playfield.CurrentEditorBundleTemplate == ChartBundleTemplate.Tsts
                ? (_playfield.CurrentEditorDifficultyCode switch { "ez" => "easy.ares", "nm" => "normal.ares", "hd" => "hard.ares", "ex" => "expert.ares", "xt" => "sc.ares", _ => "expert.ares" })
                : $"pattern_{_playfield.CurrentEditorDifficultyCode}.ares";
            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Filter = "ARES chart files (*.ares)|*.ares|All files (*.*)|*.*",
                DefaultExt = "ares",
                AddExtension = true,
                OverwritePrompt = true,
                RestoreDirectory = true,
                FileName = aresDefaultName,
                Title = "Export Chart as ARES"
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
                return;
            var outputPath = ResolveDifficultyOutputPath(dialog.FileName, aresDefaultName, "ARES chart");
            if (outputPath is null)
                return;
            StartEditorExport("EXPORTING ARES CHART", Path.GetFileName(outputPath),
                $"Exported ARES: {outputPath}", "Could not export ARES", "Chart Export",
                playfield => playfield.SaveEditorChartAsAres(outputPath));
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not export ARES: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
        }
    }

    private void HandleSaveTstsRequested()
    {
        if (_playfield?.Chart is null) return;
        try
        {
            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Filter = "TSTS bundles (*.tsts)|*.tsts|All files (*.*)|*.*",
                DefaultExt = "tsts", AddExtension = true, OverwritePrompt = true,
                RestoreDirectory = true, FileName = _playfield.SuggestedTstsFileName,
                Title = "Export Chart as TSTS Bundle"
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName)) return;
            var output = Path.ChangeExtension(dialog.FileName, ".tsts");
            StartEditorExport("PACKAGING TSTS BUNDLE", Path.GetFileName(output),
                $"Exported TSTS bundle: {output}", "Could not export TSTS bundle", "Chart Export",
                playfield => playfield.SaveEditorChartAsTsts(output));
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not export TSTS bundle: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
        }
    }

    private static bool FolderContainsSongData(string folder)
    {
        if (!Directory.Exists(folder)) return false;
        if (File.Exists(Path.Combine(folder, "song.json"))) return true;
        string[] extensions = { ".tsc", ".ares", ".fpk", ".tsts" };
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Any(file => extensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) ||
                         Path.GetFileName(file).Equals("music.opus", StringComparison.OrdinalIgnoreCase));
    }

    private void HandleQuickSaveRequested()
    {
        if (_playfield?.Chart is null) return;
        try
        {
            var bundlePath = _playfield.CurrentBundlePath;
            if (!string.IsNullOrWhiteSpace(bundlePath))
            {
                if (string.Equals(Path.GetExtension(bundlePath), ".tsts", StringComparison.OrdinalIgnoreCase))
                {
                    StartEditorExport("QUICK SAVING TSTS BUNDLE", Path.GetFileName(bundlePath),
                        $"Quick-saved bundle: {bundlePath}", "Quick Save failed", "Chart Export",
                        playfield => playfield.SaveEditorChartAsTsts(bundlePath, adoptOutputAsSource: true),
                        showTransition: false);
                    return;
                }
#if TSC_PUBLISH
                throw new InvalidOperationException("Quick Save cannot write an FPK bundle in this publish build. Use Export ARES or TSC ZIP instead.");
#else
                StartEditorExport("QUICK SAVING FPK BUNDLE", Path.GetFileName(bundlePath),
                    $"Quick-saved bundle: {bundlePath}", "Quick Save failed", "Chart Export",
                    playfield => playfield.SaveEditorChartAsFpk(bundlePath, adoptOutputAsSource: true),
                    showTransition: false);
                return;
#endif
            }

            var source = _playfield.CurrentEditorSourcePath;
            var logicalSource = !string.IsNullOrWhiteSpace(source) &&
                                source.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase)
                ? source[..^9]
                : source;
            var sourceExtension = string.IsNullOrWhiteSpace(logicalSource) ? string.Empty : Path.GetExtension(logicalSource);
            var sourceDirectory = string.IsNullOrWhiteSpace(logicalSource) ? null : Path.GetDirectoryName(logicalSource);
            var canSaveToDifficultyPath = !string.IsNullOrWhiteSpace(source) &&
                (File.Exists(source) ||
                 (sourceExtension.Equals(".tsc", StringComparison.OrdinalIgnoreCase) ||
                  sourceExtension.Equals(".ares", StringComparison.OrdinalIgnoreCase)) &&
                 !string.IsNullOrWhiteSpace(sourceDirectory) && Directory.Exists(sourceDirectory) &&
                 FolderContainsSongData(sourceDirectory));
            if (canSaveToDifficultyPath && !source!.Contains("TSC-TSTS-", StringComparison.OrdinalIgnoreCase))
            {
                var ext = sourceExtension;
                if (ext.Equals(".tsc", StringComparison.OrdinalIgnoreCase))
                {
                    StartEditorExport("QUICK SAVING TSC CHART", Path.GetFileName(source),
                        $"Quick-saved: {source}", "Quick Save failed", "Chart Export",
                        playfield => playfield.SaveEditorChartAsTsc(source!, adoptOutputAsSource: true),
                        showTransition: false);
                    return;
                }
                if (ext.Equals(".ares", StringComparison.OrdinalIgnoreCase))
                {
                    StartEditorExport("QUICK SAVING ARES CHART", Path.GetFileName(source),
                        $"Quick-saved: {source}", "Quick Save failed", "Chart Export",
                        playfield => playfield.SaveEditorChartAsAres(source!, adoptOutputAsSource: true),
                        showTransition: false);
                    return;
                }
                throw new InvalidOperationException("Quick Save does not support this source file type.");
            }

            using var dialog = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "Choose an empty folder for this song",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath)) return;
            var destinationFolder = dialog.SelectedPath;
            StartEditorExport("QUICK SAVING SONG FOLDER", Path.GetFileName(destinationFolder),
                $"Quick-saved song to folder: {destinationFolder}", "Quick Save failed", "Chart Export",
                playfield =>
                {
                    if (FolderContainsSongData(destinationFolder))
                        throw new InvalidOperationException("That folder already contains song/chart data. Choose a different folder so another song cannot be overwritten.");
                    playfield.SaveEditorQuickToFolder(destinationFolder);
                },
                showTransition: false);
        }
        catch (Exception ex)
        {
            _errorMessage = $"Quick Save failed: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
        }
    }

#if !TSC_PUBLISH
    private void HandleSaveFpkRequested()
    {
        if (_playfield?.Chart is null)
            return;

        try
        {
            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Filter = "FPK bundles (*.fpk)|*.fpk|All files (*.*)|*.*",
                DefaultExt = "fpk",
                AddExtension = true,
                OverwritePrompt = true,
                RestoreDirectory = true,
                FileName = _playfield.SuggestedFpkExportFileName,
                Title = "Export Chart as FPK"
            };
            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK || string.IsNullOrWhiteSpace(dialog.FileName))
                return;
            var outputPath = dialog.FileName;
            StartEditorExport("PACKAGING FPK BUNDLE", Path.GetFileName(outputPath),
                $"Exported FPK: {outputPath}", "Could not export FPK", "Chart Export",
                playfield => playfield.SaveEditorChartAsFpk(outputPath));
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not export FPK: {ex.Message}";
            _playfield?.SetStatusMessage(_errorMessage);
        }
    }

#endif

    private void UpdateChartPicker(KeyboardState keyboard)
    {
        if (!IsWindowInputActive())
            return;

        if (_chartNames.Count == 0)
        {
            CancelPicker();
            return;
        }

        if (KeybindSettings.IsPressed("menu_up"))
            _chartIndex = Math.Max(0, _chartIndex - 1);
        else if (KeybindSettings.IsPressed("menu_down"))
            _chartIndex = Math.Min(_chartNames.Count - 1, _chartIndex + 1);
        else if (KeybindSettings.IsPressed("menu_confirm"))
        {
            SelectChart(_chartNames[_chartIndex]);
            return;
        }

        if (_chartEditorMode)
        {
            var items = _chartNames.Select(name => (Label: name, Description: string.Empty)).ToList();
            if (TryUpdateEditorMenuUi(
                    "chart_picker",
                    _chartPickerTitle ?? (_chartPickerIsTscFolder ? "Select TSC Chart" : "Select FPK Chart"),
                    "Click to select, click again or press Enter to open  |  Esc to cancel",
                    _chartIndex, items, 40, 4, keyboard, out var action))
            {
                if (TryGetMenuItemIndex(action, out var selected) && selected < _chartNames.Count)
                {
                    if (_chartIndex == selected)
                        SelectChart(_chartNames[selected]);
                    else
                        _chartIndex = selected;
                }
                return;
            }
        }

        var mouse = GlobalInput.Mouse;
        var leftPressed = IsWindowInputActive() && mouse.LeftButton == Microsoft.Xna.Framework.Input.ButtonState.Pressed && GlobalInput.PreviousMouse.LeftButton != Microsoft.Xna.Framework.Input.ButtonState.Pressed;
        if (leftPressed)
        {
            var row = ChartRowAt(mouse.Position);
            if (row >= 0 && row < _chartNames.Count)
            {
                if (_chartIndex == row)
                    SelectChart(_chartNames[row]);
                else
                    _chartIndex = row;
            }
        }
    }

    private void LoadPlayfieldForPendingFpk()
    {
        if (string.IsNullOrWhiteSpace(_pendingFpkPath) &&
            string.IsNullOrWhiteSpace(_pendingTscPath) &&
            string.IsNullOrWhiteSpace(_pendingAresPath))
        {
            FailLoad("No chart source selected.");
            return;
        }

        try
        {
            _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
            _playfield?.Dispose();
            _playfield = new Playfield(GraphicsDevice, _font!, _skin, _laneLineEffect!, _skinSparklesEffect, _skinQuad3DEffect);
            _playfield.ConfigureMenuPlayMode(_pendingPlayMode);
            _playfield.ConfigureChartEditor(_chartEditorMode);
            _playfield.SaveTscOnlyRequested += HandleSaveTscOnlyRequested;
            _playfield.SaveJsonRequested += HandleSaveJsonRequested;
            _playfield.SaveTscZipRequested += HandleSaveTscZipRequested;
            _playfield.SaveAresRequested += HandleSaveAresRequested;
#if !TSC_PUBLISH
            _playfield.SaveFpkRequested += HandleSaveFpkRequested;
#endif
            _playfield.SaveTstsRequested += HandleSaveTstsRequested;
            _playfield.QuickSaveRequested += HandleQuickSaveRequested;
            _playfield.OpenFpkRequested += HandlePlayfieldOpenFpk;
            _playfield.OpenAresRequested += HandlePlayfieldOpenAres;
            _playfield.ImportEditorSongRequested += HandleImportEditorSongRequested;
            _playfield.EditorMediaPickRequested += HandleEditorMediaPickRequested;
            _playfield.EditorPreviewVideoExportRequested += HandleEditorPreviewVideoExportRequested;
            _playfield.EditorPreviewSaveRequested += HandleEditorPreviewSaveRequested;
            _playfield.EditorExitRequested += HandleEditorExitRequested;
            _playfield.EditorSettingsRequested += HandleEditorSettingsRequested;
            if (!string.IsNullOrWhiteSpace(_pendingFpkPath))
            {
                _startupScreen = StartupScreen.LoadingFpk;
            }
            else if (!string.IsNullOrWhiteSpace(_pendingTscPath))
            {
                var path = _pendingTscPath;
                _playfield.LoadTsc(path);
                FinishSimpleChartLoad(path);
            }
            else if (!string.IsNullOrWhiteSpace(_pendingAresPath))
            {
                var path = _pendingAresPath;
                _playfield.LoadChart(path);
                FinishSimpleChartLoad(path);
            }
        }
        catch (Exception ex)
        {
            FailLoad($"Chart/editor load failed: {ex.Message}");
        }
    }

    private void PreparePendingFpk()
    {
        if (_playfield is null || string.IsNullOrWhiteSpace(_pendingFpkPath))
        {
            FailLoad("No FPK selected.");
            return;
        }

        try
        {
            if (_pendingChartName is null)
            {
                _chartPickerIsTscFolder = false;
                _chartPickerTitle = null;
                _chartPickerPaths.Clear();
                _chartNames.Clear();
                _chartNames.AddRange(_playfield.GetFpkChartNames(_pendingFpkPath));
                if (_chartNames.Count == 0)
                    throw new InvalidDataException("The FPK contains no .ares charts.");

                if (_chartNames.Count == 1)
                {
                    _pendingChartName = _chartNames[0];
                }
                else
                {
                    _chartIndex = 0;
                    _startupScreen = StartupScreen.ChartPicker;
                    return;
                }
            }

            _preparedFpk = _playfield.PrepareFpk(_pendingFpkPath, _pendingChartName!);
            _startupScreen = StartupScreen.LoadingAudio;
        }
        catch (Exception ex)
        {
            FailLoad($"FPK load failed: {ex.Message}");
        }
    }

    private void LoadPreparedFpk()
    {
        if (_playfield is null || _preparedFpk is null)
        {
            FailLoad("Prepared FPK data is missing.");
            return;
        }

        try
        {
            _playfield.LoadPreparedFpk(_preparedFpk);
            _playfield.ReloadSkinForCurrentViewport();
            _playfield.ConfigureChartEditor(_chartEditorMode);
            Window.Title = _chartEditorMode
                ? "TSC | Chart Editor"
                : "TSC | GAMEPLAY";
            _preparedFpk = null;
            _pendingFpkPath = null;
            _pendingTscPath = null;
            _pendingAresPath = null;
            _pendingChartName = null;
            _errorMessage = null;
            _startupScreen = StartupScreen.Gameplay;
        }
        catch (Exception ex)
        {
            FailLoad($"Chart/audio preload failed: {ex.Message}");
        }
    }

    // Uses the Windows file picker.
    private void OpenFilePicker(bool returnToGameplay)
    {
        try
        {
            using var dialog = new System.Windows.Forms.OpenFileDialog
            {
                Filter = "FPK files (*.fpk)|*.fpk|All files (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false,
                RestoreDirectory = true,
                Title = "Open FPK Bundle"
            };

            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK ||
                string.IsNullOrWhiteSpace(dialog.FileName))
                return;

            _returnToGameplayAfterLoad = returnToGameplay;
            BeginFpkLoad(dialog.FileName);
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not open FPK picker: {ex.Message}";
        }
    }

    private void OpenAresFilePicker(bool returnToGameplay)
    {
        try
        {
            using var dialog = new System.Windows.Forms.OpenFileDialog
            {
                Filter = "Supported chart files (*.tsc;*.ares;*.tsts;*.zip)|*.tsc;*.ares;*.tsts;*.zip|ZIP chart bundles (*.zip)|*.zip|TSC/ARES charts (*.tsc;*.ares)|*.tsc;*.ares|TSC charts (*.tsc)|*.tsc|ARES files (*.ares)|*.ares|All files (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false,
                RestoreDirectory = true,
                Title = "Open Chart"
            };

            if (ShowNativeDialog(dialog) != System.Windows.Forms.DialogResult.OK ||
                string.IsNullOrWhiteSpace(dialog.FileName))
                return;

            _returnToGameplayAfterLoad = returnToGameplay;
            if (string.Equals(Path.GetExtension(dialog.FileName), ".zip", StringComparison.OrdinalIgnoreCase))
            {
                OpenZipChartBundle(dialog.FileName, loadIntoExistingPlayfield: true);
                return;
            }

            if (_chartEditorMode)
            {
                BeginSimpleChartLoad(
                    dialog.FileName,
                    isTsc: string.Equals(Path.GetExtension(dialog.FileName), ".tsc", StringComparison.OrdinalIgnoreCase));
                return;
            }

            LoadAres(dialog.FileName);
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not open ARES picker: {ex.Message}";
        }
    }

    private void BeginFpkLoad(string path)
    {
        _pendingFpkPath = path;
        _pendingTscPath = null;
        _pendingAresPath = null;
        _pendingChartName = null;
        _chartNames.Clear();
        _chartPickerPaths.Clear();
        _chartPickerIsTscFolder = false;
        _chartPickerLoadsIntoExistingPlayfield = false;
        _chartPickerTitle = null;
        _chartIndex = 0;
        _errorMessage = null;

        if (_chartEditorMode)
        {
            _pendingTscPath = null;
            _pendingAresPath = null;
            _chartEditorLoadKind = ChartEditorLoadKind.FpkPicker;
            _chartEditorLoadSourcePath = path;
            BeginChartEditorLoadingTransition(StartupScreen.Gameplay, path);
            return;
        }

        if (_playfield is not null)
            _playfield.ConfigureMenuPlayMode(_pendingPlayMode);

        if (_playfield is null)
        {
            _startupScreen = StartupScreen.LoadingTextures;
        }
        else
        {
            _startupScreen = StartupScreen.LoadingFpk;
        }
    }

    private void LoadAres(string path)
    {
        if (_chartEditorMode)
        {
            BeginSimpleChartLoad(path, isTsc: false);
            return;
        }

        if (_playfield is null)
        {
            _errorMessage = "Playfield is not loaded.";
            return;
        }

        try
        {
            _playfield.LoadChart(path);
            _errorMessage = null;
            _startupScreen = StartupScreen.Gameplay;
            Window.Title = "TSC | GAMEPLAY";
        }
        catch (Exception ex)
        {
            _errorMessage = $"Chart load failed: {ex.Message}";
        }
    }

    private void SelectChart(string chartName)
    {
        if (_chartPickerIsTscFolder)
        {
            if (_chartIndex < 0 || _chartIndex >= _chartPickerPaths.Count)
                return;
            var path = _chartPickerPaths[_chartIndex];
            if (_chartEditorMode)
            {
                BeginSimpleChartLoad(path,
                    isTsc: string.Equals(Path.GetExtension(path), ".tsc", StringComparison.OrdinalIgnoreCase));
            }
            else if (_chartPickerLoadsIntoExistingPlayfield)
            {
                LoadPickedChartIntoExistingPlayfield(path);
            }
            else
            {
                BeginSimpleChartLoad(path,
                    isTsc: string.Equals(Path.GetExtension(path), ".tsc", StringComparison.OrdinalIgnoreCase));
            }
            return;
        }

        _pendingChartName = chartName;
        if (_chartEditorMode)
        {
            _chartEditorLoadKind = ChartEditorLoadKind.FpkChart;
            _chartEditorLoadSourcePath = _pendingFpkPath;
            BeginChartEditorLoadingTransition(StartupScreen.Gameplay, Path.GetFileName(_pendingFpkPath ?? chartName));
            return;
        }
        _startupScreen = StartupScreen.LoadingFpk;
    }

    private void CancelPicker()
    {
        _errorMessage = null;
        if (_chartEditorLoadKind is ChartEditorLoadKind.FpkPicker or ChartEditorLoadKind.ZipPicker)
        {
            _chartEditorLoadPlayfield?.Dispose();
            _chartEditorLoadPlayfield = null;
            _preparedFpk = null;
            _chartEditorLoadKind = ChartEditorLoadKind.None;
            _chartEditorLoadSourcePath = null;
        }
        _chartNames.Clear();
        _chartPickerPaths.Clear();
        _chartPickerIsTscFolder = false;
        _chartPickerLoadsIntoExistingPlayfield = false;
        _chartPickerTitle = null;
        _pendingChartName = null;
        _pendingFpkPath = null;
        _pendingTscPath = null;
        _pendingAresPath = null;
        if (_returnToGameplayAfterLoad && _playfield is not null)
        {
            _startupScreen = StartupScreen.Gameplay;
        }
        else
        {
            _startupScreen = _chartEditorMode ? StartupScreen.ChartEditorSource : StartupScreen.Menu;
        }
        _returnToGameplayAfterLoad = false;
    }

    private void FailLoad(string message)
    {
        _errorMessage = message;
        _preparedFpk = null;
        _pendingChartName = null;
        _pendingFpkPath = null;
        _pendingTscPath = null;
        _pendingAresPath = null;
        if (_returnToGameplayAfterLoad && _playfield is not null)
            _startupScreen = StartupScreen.Gameplay;
        else
            _startupScreen = _chartEditorMode ? StartupScreen.ChartEditorSource : StartupScreen.Menu;
        _returnToGameplayAfterLoad = false;
    }

    private void HandlePlayfieldOpenFpk()
    {
        if (_startupScreen != StartupScreen.Gameplay)
            return;
        OpenFilePicker(returnToGameplay: true);
    }

    private void HandlePlayfieldOpenAres()
    {
        if (_startupScreen != StartupScreen.Gameplay)
            return;
        OpenAresFilePicker(returnToGameplay: true);
    }

    private int ChartRowAt(Microsoft.Xna.Framework.Point point)
    {
        var top = 230;
        var row = (point.Y - top) / 42;
        if (point.Y < top || row < 0 || row >= _chartNames.Count)
            return -1;
        var left = 180;
        var right = GraphicsDevice.Viewport.Width - 180;
        return point.X >= left && point.X <= right ? row : -1;
    }

    private void DrawMenu()
    {
        if (_font is null || _startupPixel is null)
            return;

        var width = GraphicsDevice.Viewport.Width;
        var height = GraphicsDevice.Viewport.Height;

        if (EnsureMainMenuRuntime() && _mainMenuRuntime!.IsLoaded)
        {
            try
            {
                _mainMenuRuntime.UpdateMainMenuState(_errorMessage, _mainMenuSelectedIndex);
                _mainMenuRuntime.RenderDrawCommands(_startupSpriteBatch!, _startupPixel!, _font!, width, height);
                return;
            }
            catch (Exception ex)
            {
                Program.LogFatal("MAIN_MENU_SKIN_DRAW", ex);
            }
        }

        // Fallback for a missing/broken mainMenu.lua. Keep its layout consistent
        // with the Lua menu so the navigation still feels the same during recovery.
        var viewport = GraphicsDevice.Viewport;
        _startupSpriteBatch!.Begin(samplerState: SamplerState.LinearClamp, blendState: BlendState.NonPremultiplied);
        const string title = "TSC";
        var titleSize = UnicodeTextRenderer.MeasureString(_font, title);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, title,
            new Vector2((viewport.Width - titleSize.X) * 0.5f, viewport.Height * 0.5f - titleSize.Y * 0.5f), Color.White);

        var mouse = GlobalInput.Mouse;
        DrawFallbackMainMenuButton(PlayButtonBounds(), "PLAY", 0, mouse.Position);
#if !TSC_ANDROID
        DrawFallbackMainMenuButton(ChartEditorButtonBounds(), "CHART EDITOR", 1, mouse.Position);
#endif
        DrawFallbackMainMenuButton(SettingsButtonBounds(), "SETTINGS", MainMenuSettingsIndex, mouse.Position);
        DrawFallbackMainMenuButton(InfoButtonBounds(), "INFO", MainMenuInfoIndex, mouse.Position);
        DrawFallbackMainMenuButton(ExitButtonBounds(), "EXIT", MainMenuExitIndex, mouse.Position);

        if (!string.IsNullOrWhiteSpace(_errorMessage))
        {
            var size = UnicodeTextRenderer.MeasureString(_font, _errorMessage);
            var pos = new Vector2((viewport.Width - size.X) * 0.5f, viewport.Height - size.Y - 18f);
            UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, _errorMessage, pos, new Color(255, 150, 150));
        }
        var versionText = $"v{GameVersion.Current}";
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font, versionText,
            new Vector2(18, viewport.Height - UnicodeTextRenderer.MeasureString(_font, versionText).Y - 12),
            new Color(125, 136, 153));
        _startupSpriteBatch.End();
    }

    private void DrawFallbackMainMenuButton(Rectangle bounds, string label, int index, Microsoft.Xna.Framework.Point mouse)
    {
        var selected = index == _mainMenuSelectedIndex;
        var hovered = bounds.Contains(mouse);
        var fill = selected || hovered ? new Color(58, 58, 58) : new Color(37, 37, 37);
        _startupSpriteBatch!.Draw(_startupPixel!, bounds, fill);
        if (selected || hovered)
            _startupSpriteBatch.Draw(_startupPixel!, new Rectangle(bounds.X, bounds.Y, 4, bounds.Height), new Color(244, 197, 27));
        var size = UnicodeTextRenderer.MeasureString(_font!, label);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch, _font!, label,
            new Vector2(bounds.Center.X - size.X * 0.5f, bounds.Center.Y - size.Y * 0.5f), Color.White);
    }

    private void DrawChartPicker()
    {
        if (_font is null || _startupPixel is null)
            return;

        var viewport = GraphicsDevice.Viewport;
        var title = _chartPickerTitle ?? "Select Chart";
        var size = UnicodeTextRenderer.MeasureString(_font, title);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch!, _font, title,
            new Vector2((viewport.Width - size.X) * 0.5f, 70), Color.White);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch!, _font, "Up/Down: select   Enter: open   Esc: cancel",
            new Vector2(180, 155), new Color(150, 160, 175));

        for (var i = 0; i < _chartNames.Count; i++)
        {
            var y = 230 + i * 42;
            if (i == _chartIndex)
                _startupSpriteBatch!.Draw(_startupPixel, new Rectangle(170, y - 4, viewport.Width - 340, 36), new Color(38, 50, 67));
            UnicodeTextRenderer.DrawString(_startupSpriteBatch!, _font, _chartNames[i], new Vector2(190, y), Color.White);
        }
    }

    private void DrawLoading()
    {
        if (_font is null)
            return;

        var viewport = GraphicsDevice.Viewport;
        const string title = "Loading";
        var titleSize = UnicodeTextRenderer.MeasureString(_font, title);
        UnicodeTextRenderer.DrawString(_startupSpriteBatch!, _font, title,
            new Vector2((viewport.Width - titleSize.X) * 0.5f, viewport.Height * 0.26f), Color.White);

        var lines = _startupScreen switch
        {
            StartupScreen.LoadingTextures => new[] { "[loading] textures", "[waiting] FPK chart", "[waiting] audio" },
            StartupScreen.LoadingFpk => new[] { "[done] textures", "[loading] FPK chart", "[waiting] audio" },
            StartupScreen.LoadingAudio => new[] { "[done] textures", "[done] FPK chart", "[loading] audio" },
            _ => new[] { "[waiting] textures", "[waiting] FPK chart", "[waiting] audio" }
        };

        var startY = viewport.Height * 0.40f;
        for (var i = 0; i < lines.Length; i++)
            UnicodeTextRenderer.DrawString(_startupSpriteBatch!, _font, lines[i], new Vector2(viewport.Width * 0.5f - 120f, startY + i * 34f), Color.White);
    }

    private bool Pressed(KeyboardState keyboard, Keys key)
        => (keyboard.IsKeyDown(key) && !_previousKeyboard.IsKeyDown(key)) ||
           (key == Keys.Enter && PhysicalKeyboard.IsPressed(PhysicalKeyboard.NumpadEnterScancode));

    private Rectangle MainMenuButtonBounds(int index)
    {
        var viewport = GraphicsDevice.Viewport;
        const int requestedButtonWidth = 280;
        const int buttonHeight = 76;
        const int gap = 22;
        const int padding = 48;
        const int count = MainMenuItemCount;
        var buttonWidth = Math.Min(requestedButtonWidth,
            Math.Max(1, (viewport.Width - padding * 2 - gap * (count - 1)) / count));
        var rowWidth = buttonWidth * count + gap * (count - 1);
        var rowX = (viewport.Width - rowWidth) / 2;
        var y = (int)Math.Round(viewport.Height * 0.78f - buttonHeight * 0.5f);
        return new Rectangle(rowX + index * (buttonWidth + gap), y, buttonWidth, buttonHeight);
    }

    private Rectangle PlayButtonBounds() => MainMenuButtonBounds(0);

    private Rectangle ChartEditorButtonBounds() => MainMenuButtonBounds(1);

    private Rectangle SettingsButtonBounds() => MainMenuButtonBounds(MainMenuSettingsIndex);

    private Rectangle InfoButtonBounds() => MainMenuButtonBounds(MainMenuInfoIndex);

    private Rectangle ExitButtonBounds() => MainMenuButtonBounds(MainMenuExitIndex);

    private void ToggleWindowMode()
    {
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        var currentMode = GameConfig.NormalizeDisplayMode(_appliedDisplayMode.Length > 0
            ? _appliedDisplayMode
            : _skin.GameConfig.DisplayMode);
        var nextMode = currentMode == "windowed" ? "borderless" : "windowed";
        ApplyDisplayMode(nextMode, persistConfiguration: true);
    }

    private void ApplyDisplayMode(string requestedMode, bool persistConfiguration)
    {
#if TSC_ANDROID
        _ = requestedMode;
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        _appliedDisplayMode = "borderless";
        _skin.GameConfig.DisplayMode = "borderless";
        if (persistConfiguration)
            SkinConfigStore.SaveGameConfig(UserDataPaths.GameConfigPath, _skin.GameConfig);
        return;
#else
        var mode = GameConfig.NormalizeDisplayMode(requestedMode);
        _skin ??= SkinConfigStore.Load(GraphicsDevice.Viewport.Width, GraphicsDevice.Viewport.Height);
        var previousMode = _appliedDisplayMode.Length == 0 ? "" : _appliedDisplayMode;

        if (mode != "borderless")
        {
            _borderlessWindowOversizeActive = false;
            _borderlessLogicalBackBufferWidth = 0;
            _borderlessLogicalBackBufferHeight = 0;
        }

        if (mode == "fullscreen" && previousMode != "fullscreen")
            _returnFromFullscreenDisplayMode = previousMode == "borderless" ? "borderless" : "windowed";
        else if (mode != "fullscreen")
            _returnFromFullscreenDisplayMode = mode;

        if (previousMode == "windowed" && mode != "windowed")
            CaptureWindowedSize();

        if (previousMode == mode && _appliedDisplayMode.Length > 0)
            return;

        InvalidateWindowsWindowHandle();
        try
        {
            var displayBounds = GetCurrentDisplayBounds();
            switch (mode)
            {
                case "windowed":
                {
                    // Let MonoGame leave exclusive fullscreen first. Use the backend-specific
                    // window API only after the graphics device has returned to windowed mode.
                    if (_graphics.IsFullScreen)
                    {
                        _graphics.IsFullScreen = false;
                        _graphics.HardwareModeSwitch = false;
                        _graphics.ApplyChanges();
                    }

                    if (Window.IsBorderless)
                        Window.IsBorderless = false;

                    _graphics.HardwareModeSwitch = false;
                    _graphics.IsFullScreen = false;
                    _graphics.PreferredBackBufferWidth = Math.Max(1, _windowedWidth);
                    _graphics.PreferredBackBufferHeight = Math.Max(1, _windowedHeight);
                    Window.AllowUserResizing = true;
                    _graphics.ApplyChanges();

                    var windowedX = displayBounds.X + Math.Max(0, (displayBounds.Width - _windowedWidth) / 2);
                    var windowedY = displayBounds.Y + Math.Max(0, (displayBounds.Height - _windowedHeight) / 2);
                    ApplyWindowedBounds(windowedX, windowedY, _windowedWidth, _windowedHeight, bordered: true);
                    break;
                }

                case "borderless":
                {
                    // Borderless is still an ordinary window, not an exclusive fullscreen
                    // swapchain. Keep MonoGame's IsBorderless flag false so its focus
                    // handling never tries to re-apply a competing window style.
                    if (_graphics.IsFullScreen)
                    {
                        _graphics.IsFullScreen = false;
                        _graphics.HardwareModeSwitch = false;
                        _graphics.ApplyChanges();
                    }

                    if (Window.IsBorderless)
                        Window.IsBorderless = false;

                    // Keep the logical backbuffer at the full monitor resolution.
                    // On Windows OpenGL/Vulkan, ApplyWindowedBounds makes the native
                    // client area one pixel wider instead. That extra pixel extends
                    // beyond the right edge of the display, avoiding the driver's
                    // exact-monitor-size promotion heuristic without leaving a gap
                    // inside the rendered image. The viewport/backbuffer remains at
                    // borderlessWidth x borderlessHeight.
                    var borderlessWidth = Math.Max(1, displayBounds.Width);
                    var borderlessHeight = Math.Max(1, displayBounds.Height);
                    var borderlessX = displayBounds.X;
                    var borderlessY = displayBounds.Y;
                    _borderlessLogicalBackBufferWidth = borderlessWidth;
                    _borderlessLogicalBackBufferHeight = borderlessHeight;
                    _borderlessWindowOversizeActive =
                        GetNativeWindowClientWidth(borderlessWidth, bordered: false) != borderlessWidth;

                    _graphics.HardwareModeSwitch = false;
                    _graphics.IsFullScreen = false;
                    Window.AllowUserResizing = false;
                    _graphics.PreferredBackBufferWidth = borderlessWidth;
                    _graphics.PreferredBackBufferHeight = borderlessHeight;
                    _graphics.ApplyChanges();

                    // Apply the native window size only after the graphics device has
                    // finished sizing its backbuffer. Do not call ApplyChanges after
                    // this: doing so would reset the oversized native client area.
                    ApplyWindowedBounds(
                        borderlessX, borderlessY,
                        borderlessWidth, borderlessHeight,
                        bordered: false);
                    break;
                }

                case "fullscreen":
                {
                    if (_graphics.IsFullScreen)
                    {
                        _graphics.IsFullScreen = false;
                        _graphics.HardwareModeSwitch = false;
                        _graphics.ApplyChanges();
                    }

                    if (Window.IsBorderless)
                        Window.IsBorderless = false;

                    // Restore ordinary window chrome before asking MonoGame to enter
                    // hardware fullscreen.
                    ApplyWindowedBounds(
                        displayBounds.X + Math.Max(0, (displayBounds.Width - _windowedWidth) / 2),
                        displayBounds.Y + Math.Max(0, (displayBounds.Height - _windowedHeight) / 2),
                        _windowedWidth, _windowedHeight,
                        bordered: true);
                    Window.AllowUserResizing = true;
                    _graphics.PreferredBackBufferWidth = Math.Max(1, displayBounds.Width);
                    _graphics.PreferredBackBufferHeight = Math.Max(1, displayBounds.Height);
                    _graphics.HardwareModeSwitch = true;
                    _graphics.IsFullScreen = true;
                    _graphics.ApplyChanges();
                    break;
                }
            }

            _appliedDisplayMode = mode;
            _skin.GameConfig.DisplayMode = mode;
            ApplyWindowsBorderlessFullscreenSignal(fullscreen: mode == "borderless");
            if (persistConfiguration)
            {
                try
                {
                    SkinConfigStore.SaveGameConfig(UserDataPaths.GameConfigPath, _skin.GameConfig);
                }
                catch (Exception ex)
                {
                    _errorMessage = $"Could not save display settings: {ex.Message}";
                    Program.LogRuntime($"DISPLAY_MODE_SAVE_FAILED {ex}");
                    return;
                }
            }
            _errorMessage = null;
        }
        catch (Exception ex)
        {
            _errorMessage = $"Could not change display mode: {ex.Message}";
            if (mode == "borderless")
            {
                _borderlessWindowOversizeActive = false;
                _borderlessLogicalBackBufferWidth = 0;
                _borderlessLogicalBackBufferHeight = 0;
            }
            Program.LogFatal("DISPLAY_MODE_APPLY", ex);
        }
        finally
        {
            EnsureWindowCloseHook();
        }
#endif
    }

    private void CaptureWindowedSize()
    {
        if (_appliedDisplayMode != "windowed" || _graphics.IsFullScreen)
            return;

        var width = GraphicsDevice.PresentationParameters.BackBufferWidth;
        var height = GraphicsDevice.PresentationParameters.BackBufferHeight;
        if (width > 0 && height > 0)
        {
            _windowedWidth = width;
            _windowedHeight = height;
        }
    }

    private void HandleWindowClientSizeChanged(object? sender, EventArgs e)
    {
        if (!_borderlessWindowOversizeActive || GraphicsDevice is null)
            return;

        var logicalWidth = Math.Max(1, _borderlessLogicalBackBufferWidth);
        var logicalHeight = Math.Max(1, _borderlessLogicalBackBufferHeight);
        var nativeBounds = Window.ClientBounds;
        if (nativeBounds.Width <= 0 || nativeBounds.Height <= 0)
            return;

        var expectedNativeWidth = GetNativeWindowClientWidth(logicalWidth, bordered: false);
        if (nativeBounds.Width != expectedNativeWidth || nativeBounds.Height != logicalHeight)
            return;

        var presentation = GraphicsDevice.PresentationParameters;
        if (presentation.BackBufferWidth == logicalWidth && presentation.BackBufferHeight == logicalHeight)
            return;

        // MonoGame's SDL resize handler copies the physical client size into the
        // presentation parameters and viewport. Keep the extra native pixel out of
        // TSC's logical rendering/input coordinate space, as osu!framework does by
        // overriding its game-facing window size.
        presentation.BackBufferWidth = logicalWidth;
        presentation.BackBufferHeight = logicalHeight;
        GraphicsDevice.Viewport = new Viewport(0, 0, logicalWidth, logicalHeight);
        GraphicsDevice.ScissorRectangle = new Rectangle(0, 0, logicalWidth, logicalHeight);
        Program.LogRuntime(
            $"BORDERLESS_LOGICAL_BACKBUFFER_RESTORED nativeClient={nativeBounds.Width}x{nativeBounds.Height} " +
            $"logical={logicalWidth}x{logicalHeight}");
    }

    private static int GetNativeWindowClientWidth(int logicalWidth, bool bordered)
    {
        var width = Math.Max(1, logicalWidth);
#if TSC_NATIVE_BACKEND && !TSC_DESKTOP_VK
        // WindowsDX12 uses a native Direct3D presentation path and does not need
        // the OpenGL/Vulkan window-width workaround.
        return width;
#else
        // Match osu!framework's Windows borderless workaround: enlarge only the
        // native client width for OpenGL/Vulkan, while TSC keeps its backbuffer and
        // viewport at the unmodified logical display width.
        return !bordered && OperatingSystem.IsWindows() && width < int.MaxValue
            ? width + 1
            : width;
#endif
    }

    private void ApplyWindowedBounds(int x, int y, int width, int height, bool bordered)
    {
#if TSC_NATIVE_BACKEND
        ApplyWin32WindowedBounds(x, y, width, height, bordered);
#else
        var sdlWindow = Window.Handle;
        const uint SdlWindowFullscreen = 0x00000001;

        // GraphicsDeviceManager normally performs this transition for us. Check
        // SDL itself as a safety net before resizing or changing window borders.
        if ((SDL_GetWindowFlags(sdlWindow) & SdlWindowFullscreen) != 0 &&
            SDL_SetWindowFullscreen(sdlWindow, 0) != 0)
        {
            throw new InvalidOperationException("SDL could not leave fullscreen mode before changing window bounds.");
        }

        var nativeClientWidth = GetNativeWindowClientWidth(width, bordered);
        var nativeClientHeight = Math.Max(1, height);
        SDL_SetWindowBordered(sdlWindow, bordered ? 1 : 0);
        SDL_SetWindowSize(sdlWindow, nativeClientWidth, nativeClientHeight);
        SDL_SetWindowPosition(sdlWindow, x, y);

        var flagsAfterChange = SDL_GetWindowFlags(sdlWindow);
        if ((flagsAfterChange & SdlWindowFullscreen) != 0)
            throw new InvalidOperationException("SDL still reports fullscreen flags after applying a windowed display mode.");

        SDL_GetWindowSize(sdlWindow, out var actualWidth, out var actualHeight);
        Program.LogRuntime(
            $"SDL_WINDOW_BOUNDS bordered={bordered} logicalClient={Math.Max(1, width)}x{Math.Max(1, height)} " +
            $"nativeRequested={nativeClientWidth}x{nativeClientHeight}@{x},{y} " +
            $"actual={actualWidth}x{actualHeight} flags=0x{flagsAfterChange:X8}");
#endif
    }

#if TSC_NATIVE_BACKEND
    private void ApplyWin32WindowedBounds(int x, int y, int width, int height, bool bordered)
    {
        const int GwlStyle = -16;
        const int GwlExStyle = -20;
        const int WsPopup = unchecked((int)0x80000000);
        const int WsOverlappedWindow = 0x00CF0000;
        const uint SwpNoZOrder = 0x0004;
        const uint SwpNoActivate = 0x0010;
        const uint SwpFrameChanged = 0x0020;

        var hwnd = GetWindowsNativeHandle(Window.Handle);
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd))
        {
            // The SDL window is still available through MonoGame's GameWindow API.
            // Preserve the requested position and let a later mode change retry the
            // native border/style update once Windows has exposed its HWND.
            Window.Position = new Point(x, y);
            Program.LogRuntime("WIN32_WINDOW_BOUNDS_PARTIAL reason=SDL_window_hwnd_not_ready position_applied=true");
            return;
        }

        var style = GetWindowLong(hwnd, GwlStyle);
        var exStyle = GetWindowLong(hwnd, GwlExStyle);
        var nextStyle = bordered
            ? (style & ~WsPopup) | WsOverlappedWindow
            : (style & ~WsOverlappedWindow) | WsPopup;

        if (nextStyle != style)
        {
            // Clear the last-error slot first: SetWindowLong may legitimately
            // return zero if the previous style value was zero.
            Marshal.SetLastPInvokeError(0);
            var previousStyle = SetWindowLong(hwnd, GwlStyle, nextStyle);
            if (previousStyle == 0 && Marshal.GetLastPInvokeError() != 0)
                throw new InvalidOperationException($"Could not change the native window style (Win32 {Marshal.GetLastPInvokeError()}).");
        }

        // Win32 SetWindowPos expects the outer window size. Convert the native
        // client dimensions (including the optional extra borderless pixel) to an
        // outer size after applying the requested bordered/borderless style.
        var nativeClientWidth = GetNativeWindowClientWidth(width, bordered);
        var nativeClientHeight = Math.Max(1, height);
        var outerBounds = new Win32Rect
        {
            Left = 0,
            Top = 0,
            Right = nativeClientWidth,
            Bottom = nativeClientHeight
        };
        if (!AdjustWindowRectEx(ref outerBounds, nextStyle, false, exStyle))
            throw new InvalidOperationException($"AdjustWindowRectEx failed (Win32 {Marshal.GetLastWin32Error()}).");

        var outerWidth = Math.Max(1, outerBounds.Right - outerBounds.Left);
        var outerHeight = Math.Max(1, outerBounds.Bottom - outerBounds.Top);
        if (!SetWindowPos(hwnd, IntPtr.Zero, x, y, outerWidth, outerHeight,
                SwpNoZOrder | SwpNoActivate | SwpFrameChanged))
        {
            throw new InvalidOperationException($"SetWindowPos failed while applying the display mode (Win32 {Marshal.GetLastWin32Error()}).");
        }

        if (!GetClientRect(hwnd, out var actualClientBounds))
            throw new InvalidOperationException($"GetClientRect failed after applying the display mode (Win32 {Marshal.GetLastWin32Error()}).");

        var actualWidth = Math.Max(0, actualClientBounds.Right - actualClientBounds.Left);
        var actualHeight = Math.Max(0, actualClientBounds.Bottom - actualClientBounds.Top);
        Program.LogRuntime(
            $"WIN32_WINDOW_BOUNDS bordered={bordered} logicalClient={Math.Max(1, width)}x{Math.Max(1, height)} " +
            $"nativeRequested={nativeClientWidth}x{nativeClientHeight}@{x},{y} " +
            $"actual={actualWidth}x{actualHeight} style=0x{nextStyle:X8}");
    }
#endif

    private DisplayBoundsRect GetCurrentDisplayBounds()
    {
#if TSC_NATIVE_BACKEND
        // Native backends use SDL2 for window management, so resolve its SDL_Window*
        // to the process-owned HWND before querying the nearest monitor. This keeps
        // multi-monitor layouts and negative monitor coordinates working.
        try
        {
            var hwnd = GetWindowsNativeHandle(Window.Handle);
            var monitor = hwnd != IntPtr.Zero && IsWindow(hwnd)
                ? MonitorFromWindow(hwnd, MonitorDefaultToNearest)
                : IntPtr.Zero;
            var info = new Win32MonitorInfo { Size = Marshal.SizeOf<Win32MonitorInfo>() };
            if (monitor != IntPtr.Zero && GetMonitorInfo(monitor, ref info) &&
                info.Monitor.Right > info.Monitor.Left && info.Monitor.Bottom > info.Monitor.Top)
            {
                return new DisplayBoundsRect
                {
                    X = info.Monitor.Left,
                    Y = info.Monitor.Top,
                    Width = info.Monitor.Right - info.Monitor.Left,
                    Height = info.Monitor.Bottom - info.Monitor.Top
                };
            }
        }
        catch (Exception ex)
        {
            Program.LogRuntime($"WIN32_DISPLAY_BOUNDS_FAILED {ex.Message}");
        }
#else
        try
        {
            var displayIndex = SDL_GetWindowDisplayIndex(Window.Handle);
            if (displayIndex >= 0 && SDL_GetDisplayBounds(displayIndex, out var bounds) == 0 &&
                bounds.Width > 0 && bounds.Height > 0)
                return bounds;
        }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
#endif

        var displayMode = GraphicsAdapter.DefaultAdapter.CurrentDisplayMode;
        return new DisplayBoundsRect
        {
            X = 0,
            Y = 0,
            Width = Math.Max(1, displayMode.Width),
            Height = Math.Max(1, displayMode.Height)
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DisplayBoundsRect
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
    }

#if !TSC_NATIVE_BACKEND
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetWindowDisplayIndex")]
    private static extern int SDL_GetWindowDisplayIndex(IntPtr window);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetDisplayBounds")]
    private static extern int SDL_GetDisplayBounds(int displayIndex, out DisplayBoundsRect rect);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_SetWindowFullscreen")]
    private static extern int SDL_SetWindowFullscreen(IntPtr window, uint flags);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_SetWindowBordered")]
    private static extern void SDL_SetWindowBordered(IntPtr window, int bordered);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_SetWindowSize")]
    private static extern void SDL_SetWindowSize(IntPtr window, int width, int height);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_SetWindowPosition")]
    private static extern void SDL_SetWindowPosition(IntPtr window, int x, int y);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetWindowSize")]
    private static extern void SDL_GetWindowSize(IntPtr window, out int width, out int height);

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl, EntryPoint = "SDL_GetWindowFlags")]
    private static extern uint SDL_GetWindowFlags(IntPtr window);
#endif

}
