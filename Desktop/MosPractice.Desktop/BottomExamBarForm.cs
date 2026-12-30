using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using ExamEngine;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;
using Timer = System.Windows.Forms.Timer;

namespace MosPractice.Desktop;

/// <summary>
/// Phase 2 Spike: Bottom-docked horizontal exam bar for Windows Desktop (Excel / Word / PowerPoint).
/// Fixes old right-pane flaws:
/// - Slim 34px subject-colored title bar ONLY (no large color blocks)
/// - Training mode shows elapsed time (NEVER countdown)
/// - Mode locked at launch (no mid-exam Training/Testing switcher)
/// - "Đổi đề" moved into "..." menu
/// - Compact desktop-sized buttons (32-34px), tab strip (Tổng quan + Câu 1..N with flag & tick), zero wasted whitespace
/// - Resizable height (160-260px), collapsible to 34px, supports SHAppBarMessage (ABE_BOTTOM) and SetWindowPos
/// </summary>
public sealed class BottomExamBarForm : Form, IDockBridgeHost
{
    private const int HotkeyIdResetScreen = DockWindowController.HotkeyIdResetScreen;

    private readonly OfficeComHost _office = new();
    private readonly AppBarHelper _appBar = new();
    private readonly Timer _clock = new() { Interval = 1000 };
    private readonly HashSet<string> _skippedTasks = new();
    private readonly DockWebViewBridge _dockBridge;
    private readonly Timer _dockDebounce = new() { Interval = 200 };
    private readonly ToolTip _tip = new();
    private NotifyIcon? _tray;
    private ToolStripMenuItem? _miModeFloat;
    private ToolStripMenuItem? _miModeAppBar;
    private ToolStripMenuItem? _miModeOff;
    private string _pendingDockReason = "debounce";
    private readonly string _workRoot;
    private readonly string? _lockedHost;
    private string _mode; // locked at exam start: training | testing
    private string _dockMethod; // float (safe default) | appbar | off
    private readonly bool _forceAppBar;
    private readonly Size? _simViewport;
    private readonly float _dpiScale;
    private readonly string? _launchUri;
    private readonly string? _simulateUpdateVersion;
    private readonly string? _postUpdateVerifyVersion;
    private bool _updatePromptShownThisSession;

    private SavedAuthSession _auth;
    private string _activeAttemptId = "";
    private UpdateManifestInfo? _availableUpdate;
    private Exam? _exam;
    private string _examBaseDir = "";
    private string _appKind = "excel";
    private bool _isDark;
    private bool _collapsed;
    private int _expandedHeight = 204;
    private float _contentFontPt = 10.5f;
    private int _projIdx;
    private int _activeTab = 1; // 0 = Tổng quan, 1..N = Câu 1..N
    private int _remainingSec = 50 * 60;
    private int _elapsedSec;
    private bool _hintOpen;

    private readonly Dictionary<string, string> _projectWorkFiles = new();
    private readonly Dictionary<string, string> _submittedProjectSnapshots = new();
    private readonly HashSet<string> _viewedTasks = new();
    private readonly HashSet<string> _flaggedTasks = new();
    private readonly HashSet<string> _doneTasks = new();
    private readonly Dictionary<string, TaskResult> _lastResults = new();
    private readonly string _prefsPath;
    private readonly string _sessionPath;
    private string _currentExamPath = "";
    private bool _officeLostNotified;

    // Panels
    private Panel _resizeGrip = null!;
    private Panel _titleBar = null!;
    private Panel _tabBar = null!;
    private FlowLayoutPanel _tabFlow = null!;
    private Panel _contentPanel = null!;
    private Panel _hintPanel = null!;
    private Panel _actionBar = null!;

    public bool ReturnToHomeRequested { get; private set; }
    internal bool SuppressOfficeLaunchForSelfTest { get; set; }
    internal bool SuppressReportDialogForSelfTest { get; set; }
    internal Action? OnReportDialogAttemptedForTest { get; set; }
    internal ApiClient? ApiClientOverrideForTest { get; set; }
    internal Action? BeforeFinalEvalFaultForTest { get; set; }
    internal bool IsSubmitEnabledForTest => _btnSubmitProject.Enabled;
    private int _finalSubmitInFlight;
    private bool _examSubmitted;
    internal bool IsExamSubmittedForTest => _examSubmitted;
    private CancellationTokenSource? _submitCts;
    private bool _closingOrDisposed;
    internal Exam? CurrentExamForTest => _exam;
    internal int CurrentProjIdxForTest => _projIdx;
    internal int RemainingSecForTest => _remainingSec;
    internal string WorkRootForTest => _workRoot;
    internal IReadOnlyDictionary<string, string> ProjectWorkFilesForTest => _projectWorkFiles;
    private readonly SnapshotHashCache _hashCache = new();
    private readonly AutoSnapshotManager _snapshotMgr = new();
    private readonly Dictionary<string, SubmittedProjectSnapshot> _persistedSubmittedProjects = new();
    private string _cachedPackageFileName = "";
    private bool _recoveredAfterCrash;
    private int _recoveryCount;
    private bool _autoGradeEnabled;
    private ToolStripMenuItem? _miAutoGrade;
    private Button _btnHome = null!;
    private Button _btnSwitchX = null!;
    private Button _btnSwitchW = null!;
    private Button _btnSwitchP = null!;
    private Button _btnMyItems = null!;
    private Button _btnChangeExam = null!;
    private Button _btnThemeToggle = null!;
    private Button _btnResetScreenBar = null!;
    private Button _btnSettings = null!;
    private Button _btnHelp = null!;
    private ContextMenuStrip _settingsMenu = null!;
    private Button _btnOpenProjectFolderInline = null!;

    // Title bar controls
    private Label _lblSubject = null!;
    private Label _lblProject = null!;
    private Label _lblMode = null!;
    private Label _lblClock = null!;
    private Button _btnFontDec = null!;
    private Button _btnFontReset = null!;
    private Button _btnFontInc = null!;
    private Button _btnSummaryBar = null!;
    private Button _btnResetProject = null!;
    private Button _btnSubmitProject = null!;
    private Button _btnAccount = null!;
    private Button _btnUpdate = null!;
    private Button _btnCollapse = null!;
    private Button _btnMenu = null!;
    private Button _btnCloseDock = null!;
    private ContextMenuStrip _moreMenu = null!;
    private Form? _restorePill;
    private string _dockModeBeforeHide = "float";
    private int _webFontPx = 13;

    // Content controls
    private Label _lblObjective = null!;
    private RichTextBox _lblBodyText = null!;
    private Label _lblHintText = null!;

    // Bottom action controls
    private Button _btnPrev = null!;
    private Button _btnFlag = null!;
    private Button _btnDone = null!;
    private Button _btnCheck = null!;
    private Button _btnHint = null!;
    private Button _btnSolution = null!;
    private Label _lblInlineFeedback = null!;
    private Button _btnNext = null!;

    // Resize drag state
    private bool _draggingResize;
    private int _dragStartY;
    private int _dragStartH;

    public BottomExamBarForm(
        string? initialExamPath,
        string initialMode,
        string? lockedHost = null,
        bool? forceDark = null,
        string dockMethod = "float",
        Size? simViewport = null,
        int simDpiPercent = 100,
        string? launchUri = null,
        string? simulateUpdateVersion = null,
        bool forceAppBar = false,
        string? postUpdateVerifyVersion = null,
        bool skipAutoBundledLoad = false)
    {
        _mode = initialMode is "testing" or "assignment" ? initialMode : "training";
        _lockedHost = string.IsNullOrWhiteSpace(lockedHost) ? null : SubjectTheme.NormalizeApp(lockedHost);
        _appKind = _lockedHost ?? SubjectTheme.DetectRunningOfficeHost() ?? "excel";
        _isDark = forceDark ?? SubjectTheme.DetectOfficeDarkTheme();
        _dockMethod = NormalizeDockMode(dockMethod);
        _forceAppBar = forceAppBar;
        _simViewport = simViewport;
        float realDpiScale = DeviceDpi > 0 ? DeviceDpi / 96f : 1.0f;
        _dpiScale = simViewport.HasValue
            ? Math.Clamp(simDpiPercent / 100f, 1.0f, 2.0f)
            : Math.Clamp(realDpiScale, 1.0f, 2.0f);
        _launchUri = launchUri;
        _simulateUpdateVersion = simulateUpdateVersion;
        _postUpdateVerifyVersion = postUpdateVerifyVersion;
        _auth = SecureAuthStore.Load();
        _expandedHeight = Math.Clamp((int)Math.Round(196 * _dpiScale), 170, 300);
        _contentFontPt = 10.5f * (_dpiScale > 1.2f ? 1.15f : 1.0f);

        _workRoot = Path.Combine(Path.GetTempPath(), "MosPracticeDesktop", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_workRoot);
        var appDataDir = AppBrand.DataDir;
        Directory.CreateDirectory(appDataDir);
        _prefsPath = Path.Combine(appDataDir, "desktop-prefs.json");
        _sessionPath = Path.Combine(appDataDir, "saved-session.json");
        LoadSavedHeightPreference();

        Text = $"{AppBrand.Name} v{UpdateService.CurrentVersion} — Bảng thi MOS";
        try { if (!string.IsNullOrEmpty(Environment.ProcessPath)) Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = true;
        TopMost = true;
        KeyPreview = true;
        Font = new Font("Segoe UI", 9f * (_dpiScale > 1.2f ? 1.1f : 1f));
        StartPosition = FormStartPosition.Manual;

        _dockBridge = new DockWebViewBridge(this);
        BuildLayout();
        InitTrayAndEmergencyControls();
        ApplyTheme();

        _dockDebounce.Tick += (_, _) =>
        {
            _dockDebounce.Stop();
            ApplyBottomDock(_pendingDockReason);
        };
        _appBar.FallbackToFloatRequested += reason =>
        {
            _dockMethod = "float";
            UpdateDockMenuChecks();
            if (IsHandleCreated && !IsDisposed)
            {
                BeginInvoke(() =>
                {
                    _lblInlineFeedback.Text = "⚠ Đã tự chuyển sang Thanh nổi an toàn & khôi phục màn hình";
                    _tray?.ShowBalloonTip(3500, "CertiLab — Bảo vệ màn hình", reason, ToolTipIcon.Info);
                });
            }
            _ = ReportAnonymousDockTelemetryAsync("loop_breaker_tripped");
        };

        _clock.Tick += (_, _) => OnClockTick();
        KeyDown += OnKeyShortcut;
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        DpiChanged += (_, _) => ScheduleDebouncedDock("dpi_change");
        Shown += (_, _) =>
        {
            if (!_simViewport.HasValue && !File.Exists(_prefsPath))
            {
                float shownScale = Math.Clamp(DeviceDpi > 0 ? DeviceDpi / 96f : _dpiScale, 1.0f, 2.0f);
                _expandedHeight = Math.Clamp((int)Math.Round(196 * shownScale), 170, 300);
            }
            DockWindowController.RegisterEmergencyHotkey(Handle);
            ApplyBottomDock("init");
            if (DockStabilitySelfTest.IsRunning) return;
            _ = _dockBridge.InitAsync(this);
            VerifyPostUpdateIfRequested();
            _ = CheckRemoteClientConfigAndUpdatesAsync();
            if (!string.IsNullOrWhiteSpace(_launchUri))
                BeginInvoke(async () => await HandleLaunchUriAsync(_launchUri));
            else if (!string.IsNullOrWhiteSpace(initialExamPath) && File.Exists(initialExamPath))
                BeginInvoke(() => LoadExam(initialExamPath));
            else if (!skipAutoBundledLoad)
            {
                var bundled = FindBundledSampleForApp(_appKind);
                if (!string.IsNullOrWhiteSpace(bundled))
                    BeginInvoke(() => LoadExam(bundled));
            }
        };
        EventHandler onProcessExit = (_, _) => EmergencyReleaseDock();
        FormClosing += (_, _) => HandleFormClosingCleanup(onProcessExit);
        AppDomain.CurrentDomain.ProcessExit += onProcessExit;
    }

    internal void SimulateFormClosingForTest() => HandleFormClosingCleanup(null);

    private void HandleFormClosingCleanup(EventHandler? onProcessExit)
    {
        _closingOrDisposed = true;
        try { _submitCts?.Cancel(); } catch { }
        _clock.Stop();
        _dockBridge.StopSync();
        _dockDebounce.Stop();
        SaveSessionProgress(includeWorkBackup: true);
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        if (onProcessExit != null)
            AppDomain.CurrentDomain.ProcessExit -= onProcessExit;
        EmergencyReleaseDock();
        _dockBridge.Dispose();
        if (_restorePill != null) { try { _restorePill.Close(); _restorePill.Dispose(); } catch { } _restorePill = null; }
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        _office.Dispose();
    }

    public void SetLegacyWinFormsChromeVisible(bool visible)
    {
        if (_resizeGrip != null) _resizeGrip.Visible = visible;
        if (_titleBar != null) _titleBar.Visible = visible;
        if (_tabBar != null) _tabBar.Visible = visible && !_collapsed;
        if (_contentPanel != null) _contentPanel.Visible = visible && !_collapsed;
        if (_actionBar != null) _actionBar.Visible = visible && !_collapsed;
        if (_hintPanel != null && !visible) _hintPanel.Visible = false;
    }

    public object BuildDockStatePayload() => ExamSessionController.BuildDockStatePayload(
        _appKind, _isDark, _mode, _lblClock.Text, _lblInlineFeedback.Text, _hintOpen,
        _exam, _projIdx, _activeTab, _doneTasks, _flaggedTasks, _skippedTasks, _viewedTasks,
        isSubmitting: Volatile.Read(ref _finalSubmitInFlight) != 0,
        fontPx: _webFontPx,
        collapsed: _collapsed);

    private void PushDockStateToWebView() => _dockBridge.PushState();

    public void OnDockBridgeAction(string act, JsonElement r)
    {
        switch (act)
        {
            case "toggleLang":
                DesktopStrings.IsEnglish = !DesktopStrings.IsEnglish;
                BuildTabs();
                RefreshContent();
                PushDockStateToWebView();
                break;
            case "home":
                if (!_examSubmitted)
                {
                    SaveSessionProgress(includeWorkBackup: true);
                    TryAutoSnapshot("home");
                }
                ReturnToHomeRequested = true;
                Close();
                break;
            case "summary":
                if (_examSubmitted) break;
                OpenExamSummaryDialog();
                PushDockStateToWebView();
                break;
            case "reset":
                if (_examSubmitted) break;
                ResetCurrentProject();
                PushDockStateToWebView();
                break;
            case "nextProject":
                if (_examSubmitted) break;
                AdvanceToNextProjectInteractive();
                PushDockStateToWebView();
                break;
            case "finishExam":
            case "submit":
                if (_examSubmitted) break;
                FinishWholeExamInteractive();
                PushDockStateToWebView();
                break;
            case "pickTab":
                if (_examSubmitted) break;
                if (r.TryGetProperty("index", out var idxEl))
                {
                    _activeTab = idxEl.GetInt32();
                    _hintOpen = false;
                    MarkCurrentTaskViewedIfActive();
                    BuildTabs();
                    RefreshContent();
                    SaveSessionProgress();
                    PushDockStateToWebView();
                }
                break;
            case "prev":
                if (_examSubmitted) break;
                MoveTask(-1);
                PushDockStateToWebView();
                break;
            case "next":
                if (_examSubmitted) break;
                MoveTask(1);
                PushDockStateToWebView();
                break;
            case "flag":
                if (_examSubmitted) break;
                ToggleFlag();
                PushDockStateToWebView();
                break;
            case "done":
                if (_examSubmitted) break;
                ToggleDone();
                PushDockStateToWebView();
                break;
            case "skip":
                if (_examSubmitted) break;
                if (_exam != null && _activeTab > 0)
                {
                    var key = ExamProgressTracker.MakeTaskKey(_exam, _projIdx, _activeTab - 1);
                    if (!string.IsNullOrEmpty(key))
                    {
                        _viewedTasks.Add(key);
                        if (!_skippedTasks.Add(key)) _skippedTasks.Remove(key);
                    }
                    MoveTask(1);
                    PushDockStateToWebView();
                }
                break;
            case "toggleHint":
                if (_mode != "testing" && _activeTab > 0)
                {
                    _hintOpen = !_hintOpen;
                    RefreshContent();
                    PushDockStateToWebView();
                }
                break;
            case "closeHint":
                _hintOpen = false;
                RefreshContent();
                PushDockStateToWebView();
                break;
            case "fontDelta":
                int d = r.TryGetProperty("delta", out var dEl) ? dEl.GetInt32() : 0;
                if (d == 0)
                {
                    _webFontPx = 13;
                    _contentFontPt = 10.5f * (_dpiScale > 1.2f ? 1.15f : 1.0f);
                    RefreshContent();
                }
                else
                {
                    _webFontPx = Math.Clamp(_webFontPx + d, 11, 18);
                    AdjustFont(d > 0 ? 1f : -1f);
                }
                PushDockStateToWebView();
                break;
            case "toggleCollapse":
                ToggleCollapse();
                PushDockStateToWebView();
                break;
            case "closeDock":
                CloseDockSafely();
                break;
            case "openMoreMenu":
                OpenUnifiedMoreMenu();
                break;
            case "check":
                GradeCurrentTask();
                PushDockStateToWebView();
                break;
            case "solution":
                ShowSolutionDialog();
                break;
            case "changeExam":
                PromptOpenExam();
                PushDockStateToWebView();
                break;
            case "myItems":
                OpenLoginOrMyItems();
                PushDockStateToWebView();
                break;
            case "toggleTheme":
                _isDark = !_isDark;
                ApplyTheme();
                PushDockStateToWebView();
                break;
            case "settings":
                OpenAboutDiagnostics();
                break;
            case "help":
                using (var g = new PerAppGuideDialog(_appKind)) g.ShowDialog(this);
                break;
        }
    }

    private static string NormalizeDockMode(string? mode) => DockWindowController.NormalizeDockMode(mode);

    public void EmergencyReleaseDock() => DockWindowController.EmergencyRelease(this, _appBar);

    public void ReceiveForwardedArgsFromPipe(string[] args)
    {
        if (!IsHandleCreated || IsDisposed) return;
        BeginInvoke(async () =>
        {
            if (_dockMethod == "off") SetDockMode("float");
            Visible = true;
            Activate();
            for (int i = 0; i < args.Length; i++)
            {
                var a = args[i];
                if (AppBrand.IsDeepLink(a))
                {
                    await HandleLaunchUriAsync(a);
                    return;
                }
                if (a == "--uri" && i + 1 < args.Length)
                {
                    await HandleLaunchUriAsync(args[++i]);
                    return;
                }
                if (a == "--exam" && i + 1 < args.Length && File.Exists(args[i + 1]))
                {
                    LoadExam(args[++i]);
                    return;
                }
                if (!a.StartsWith("--") && File.Exists(a))
                {
                    LoadExam(a);
                    return;
                }
            }
        });
    }

    private void OnDisplayChanged(object? sender, EventArgs e)
    {
        ScheduleDebouncedDock("display_change");
    }

    private void ScheduleDebouncedDock(string reason)
    {
        if (!IsHandleCreated || IsDisposed || _dockMethod == "off") return;
        _pendingDockReason = reason;
        _dockDebounce.Stop();
        _dockDebounce.Start();
    }

    private void LoadSavedHeightPreference() =>
        _expandedHeight = DockWindowController.LoadHeightPreference(_prefsPath, _expandedHeight, _simViewport.HasValue);

    private void SaveHeightPreference() =>
        DockWindowController.SaveHeightPreference(_prefsPath, _expandedHeight, _simViewport.HasValue);

    private string GetSessionWorkBackupDir()
    {
        var safeId = ExamLibrary.Sanitize(_exam?.Id ?? "current");
        return Path.Combine(AppBrand.DataDir, "SavedSessionWork", safeId);
    }

    private string PersistCurrentProjectWorkState()
    {
        if (_exam == null) return "";
        var backupDir = GetSessionWorkBackupDir();
        try
        {
            Directory.CreateDirectory(backupDir);
            if (_projIdx >= 0 && _projIdx < _exam.Projects.Count)
            {
                var curProj = _exam.Projects[_projIdx];
                if (_projectWorkFiles.TryGetValue(curProj.Id, out var curWork) && !string.IsNullOrWhiteSpace(curWork))
                {
                    if (_office.IsOpen)
                    {
                        var tmpSnap = curWork + ".snap";
                        try
                        {
                            _office.SaveSnapshot(tmpSnap);
                            if (File.Exists(tmpSnap) && new FileInfo(tmpSnap).Length > 0)
                            {
                                var backupCopy = Path.Combine(backupDir, Path.GetFileName(curWork));
                                File.Copy(tmpSnap, backupCopy, overwrite: true);
                                try { File.Copy(tmpSnap, curWork, overwrite: true); } catch { }
                            }
                        }
                        finally
                        {
                            try { if (File.Exists(tmpSnap)) File.Delete(tmpSnap); } catch { }
                        }
                    }
                }
            }
            foreach (var kv in _projectWorkFiles)
            {
                if (!File.Exists(kv.Value)) continue;
                var dst = Path.Combine(backupDir, Path.GetFileName(kv.Value));
                try
                {
                    if (!File.Exists(dst) || File.GetLastWriteTimeUtc(kv.Value) >= File.GetLastWriteTimeUtc(dst))
                        File.Copy(kv.Value, dst, overwrite: true);
                }
                catch { }
            }
        }
        catch { }
        return backupDir;
    }

    private void SaveSessionProgress(bool includeWorkBackup = false)
    {
        var backupDir = includeWorkBackup ? PersistCurrentProjectWorkState() : GetSessionWorkBackupDir();
        ExamSessionController.SaveSessionProgress(
            _sessionPath, _exam, _currentExamPath, _mode, _projIdx, _activeTab,
            _elapsedSec, _remainingSec, _flaggedTasks, _doneTasks, _viewedTasks, _skippedTasks,
            _appKind, Directory.Exists(backupDir) ? backupDir : "");
    }

    private int S(int px) => (int)Math.Round(px * _dpiScale);

    private void BuildLayout()
    {
        // 1. Top resize grip (4px)
        _resizeGrip = new Panel { Dock = DockStyle.Top, Height = 4, Cursor = Cursors.SizeNS };
        _resizeGrip.MouseDown += (_, e) => { _draggingResize = true; _dragStartY = Cursor.Position.Y; _dragStartH = Height; };
        _resizeGrip.MouseMove += (_, _) =>
        {
            if (!_draggingResize) return;
            int delta = _dragStartY - Cursor.Position.Y;
            _expandedHeight = Math.Clamp(_dragStartH + delta, 150, 300);
            _collapsed = false;
            ApplyBottomDock("user_resize");
        };
        _resizeGrip.MouseUp += (_, _) => { _draggingResize = false; SaveHeightPreference(); };

        // 2. Slim Title Bar (34px, subject color ONLY here — Vấn đề 4: un-hidden visible controls)
        _titleBar = new Panel { Dock = DockStyle.Top, Height = S(34), Padding = new Padding(6, 0, 6, 0) };

        var titleLeft = new FlowLayoutPanel
        {
            Dock = DockStyle.Left, AutoSize = true, WrapContents = false,
            BackColor = Color.Transparent, Padding = new Padding(0, S(4), 0, 0)
        };
        _btnHome = MakeHeaderBtn("🏠", S(28), (_, _) => { ReturnToHomeRequested = true; Close(); });
        _tip.SetToolTip(_btnHome, "Về màn hình chính CertiLab (chọn đề, chế độ, chấm hàng loạt)");
        _btnSwitchX = MakeSubjectSwitchBtn("X", "excel", Color.FromArgb(0x10, 0x7C, 0x41));
        _btnSwitchW = MakeSubjectSwitchBtn("W", "word", Color.FromArgb(0x18, 0x5A, 0xBD));
        _btnSwitchP = MakeSubjectSwitchBtn("P", "powerpoint", Color.FromArgb(0xC4, 0x3E, 0x1C));

        _lblSubject = new Label { Text = "EXCEL · MO-210", AutoSize = true, ForeColor = Color.White, Font = new Font("Segoe UI", 8.8f, FontStyle.Bold), Margin = new Padding(4, 4, 8, 0) };
        _lblProject = new Label { Text = "Dự án 1/7", AutoSize = true, ForeColor = Color.White, Font = new Font("Segoe UI Semibold", 8.8f), Margin = new Padding(0, 4, 8, 0) };
        _lblMode = new Label { Text = _mode == "testing" ? "Testing" : _mode == "assignment" ? "Bài tập" : "Training", AutoSize = true, ForeColor = Color.FromArgb(230, 245, 235), Font = new Font("Segoe UI", 8.2f), Margin = new Padding(0, 4, 8, 0) };
        _lblClock = new Label { Text = _mode == "testing" ? "50:00" : "00:00", AutoSize = true, ForeColor = Color.White, Font = new Font("Consolas", 9.2f, FontStyle.Bold), Margin = new Padding(0, 3, 8, 0) };
        _tip.SetToolTip(_lblClock, _mode == "testing" ? "Thời gian còn lại (Testing Mode)" : "Thời gian đã dùng (Training không giới hạn)");

        _btnFontDec = MakeHeaderBtn("A-", S(26), (_, _) => AdjustFont(-1f));
        _btnFontReset = MakeHeaderBtn("A", S(22), (_, _) => { _contentFontPt = 10.5f; RefreshContent(); });
        _btnFontInc = MakeHeaderBtn("A+", S(28), (_, _) => AdjustFont(1f));
        _tip.SetToolTip(_btnFontDec, "Thu nhỏ chữ");
        _tip.SetToolTip(_btnFontInc, "Phóng to chữ");

        titleLeft.Controls.AddRange(new Control[] { _btnHome, _btnSwitchX, _btnSwitchW, _btnSwitchP, _lblSubject, _lblProject, _lblMode, _lblClock, _btnFontDec, _btnFontReset, _btnFontInc });

        var titleRight = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, AutoSize = true, WrapContents = false,
            BackColor = Color.Transparent, Padding = new Padding(0, S(4), 0, 0)
        };
        _btnMyItems = MakeHeaderBtn("Bài của tôi", S(80), (_, _) => OpenLoginOrMyItems());
        _tip.SetToolTip(_btnMyItems, "Mở danh sách Study Guide, Saved Tests, Bài tập lớp");
        _btnChangeExam = MakeHeaderBtn("Đổi đề", S(50), (_, _) => PromptOpenExam());
        _tip.SetToolTip(_btnChangeExam, "Mở tệp đề thi khác (.certilab / .mospractice / .json / .expractice)");
        _btnUpdate = MakeHeaderBtn($"v{UpdateService.CurrentVersion}", S(54), (_, _) => OnUpdateButtonClick());
        _tip.SetToolTip(_btnUpdate, $"Phiên bản hiện tại v{UpdateService.CurrentVersion} — bấm để kiểm tra và cập nhật tự động");
        _btnThemeToggle = MakeHeaderBtn(_isDark ? "☀" : "🌙", S(24), (_, _) => { _isDark = !_isDark; _btnThemeToggle.Text = _isDark ? "☀" : "🌙"; ApplyTheme(); });
        _tip.SetToolTip(_btnThemeToggle, "Chuyển giao diện Sáng / Tối");
        _btnResetScreenBar = MakeHeaderBtn("Khôi phục", S(64), (_, _) => ResetScreenAndSwitchToFloat());
        _btnResetScreenBar.Visible = _dockMethod == "appbar";
        _tip.SetToolTip(_btnResetScreenBar, "Gỡ dính đáy và khôi phục màn hình ngay (Ctrl+Alt+Shift+M)");

        _settingsMenu = new ContextMenuStrip();
        var dockSub = new ToolStripMenuItem("Chế độ hiển thị bảng thi");
        _miModeFloat = new ToolStripMenuItem("Thanh nổi ở đáy (An toàn · Mặc định)", null, (_, _) => SetDockMode("float"));
        _miModeAppBar = new ToolStripMenuItem("Dính đáy màn hình (AppBar)", null, (_, _) => SetDockMode("appbar"));
        _miModeOff = new ToolStripMenuItem("Ẩn xuống khay hệ thống (Tắt thanh)", null, (_, _) => SetDockMode("off"));
        dockSub.DropDownItems.AddRange(new ToolStripItem[] { _miModeFloat, _miModeAppBar, _miModeOff });
        _settingsMenu.Items.Add(dockSub);
        _miAutoGrade = new ToolStripMenuItem("Tự động chấm nền (chỉ Training, mặc định tắt)", null, (_, _) =>
        {
            _autoGradeEnabled = !_autoGradeEnabled;
            if (_miAutoGrade != null) _miAutoGrade.Checked = _autoGradeEnabled;
        });
        _settingsMenu.Items.Add(_miAutoGrade);
        _settingsMenu.Items.Add("Khôi phục màn hình ngay (Ctrl+Alt+Shift+M)", null, (_, _) => ResetScreenAndSwitchToFloat());

        _btnSettings = MakeHeaderBtn("⚙", S(24), (_, _) => _settingsMenu.Show(_btnSettings, new Point(0, _btnSettings.Height)));
        _tip.SetToolTip(_btnSettings, "Cài đặt hiển thị bảng thi & chấm tự động");

        _btnHelp = MakeHeaderBtn("?", S(24), (_, _) => { using var g = new PerAppGuideDialog(_appKind); g.ShowDialog(this); });
        _tip.SetToolTip(_btnHelp, "Hướng dẫn sử dụng Excel / Word / PowerPoint & xử lý sự cố");

        _btnAccount = MakeHeaderBtn(GetAccountButtonLabel(), S(72), (_, _) => OpenLoginOrMyItems());
        _tip.SetToolTip(_btnAccount, "Tài khoản CertiLab & Bài của tôi");
        _btnSummaryBar = MakeHeaderBtn(DesktopStrings.IsEnglish ? "Summary" : "Tổng quan", S(74), (_, _) => OpenExamSummaryDialog());
        _tip.SetToolTip(_btnSummaryBar, DesktopStrings.T("Xem bảng Tổng quan tiến độ toàn bài (Summary)", "View whole-exam Summary"));
        _btnResetProject = MakeHeaderBtn(DesktopStrings.IsEnglish ? "Restart" : "Làm lại", S(52), (_, _) => ResetCurrentProject());
        _tip.SetToolTip(_btnResetProject, DesktopStrings.T("Khôi phục file của project hiện tại về trạng thái ban đầu", "Restart current project from scratch"));
        _btnSubmitProject = MakeHeaderBtn(DesktopStrings.IsEnglish ? "Finish Exam" : "Kết thúc bài", S(84), (_, _) => FinishWholeExamInteractive());
        _btnSubmitProject.Font = new Font("Segoe UI", 8.3f, FontStyle.Bold);
        _btnCollapse = MakeHeaderBtn("▾", S(26), (_, _) => ToggleCollapse());
        _tip.SetToolTip(_btnCollapse, "Thu gọn / Mở rộng thanh thi (Alt+M)");
        _btnMenu = MakeHeaderBtn("⋯", S(26), (_, _) => OpenUnifiedMoreMenu());
        _tip.SetToolTip(_btnMenu, "Tùy chọn nâng cao (Cỡ chữ, Đổi đề, Bài của tôi, Giao diện, Chẩn đoán)");
        _btnCloseDock = MakeHeaderBtn("✕", S(26), (_, _) => CloseDockSafely());
        _tip.SetToolTip(_btnCloseDock, "Đóng / ẩn khung đề (tự lưu tiến độ, mở lại ngay từ nút nổi CertiLab hoặc khay hệ thống)");

        _moreMenu = new ContextMenuStrip();
        _moreMenu.Items.Add("Giới thiệu & Chẩn đoán...", null, (_, _) => OpenAboutDiagnostics());
        _moreMenu.Items.Add("Phím tắt: Alt+←/→ câu · Alt+M thu gọn · Ctrl+Alt+Shift+M khôi phục", null, null).Enabled = false;
        _moreMenu.Items.Add(new ToolStripSeparator());
        _moreMenu.Items.Add("Thoát và khôi phục màn hình", null, (_, _) => { ResetScreenAndSwitchToFloat(); Close(); });
        UpdateDockMenuChecks();

        titleRight.Controls.AddRange(new Control[]
        {
            _btnMyItems, _btnChangeExam, _btnUpdate, _btnThemeToggle, _btnResetScreenBar,
            _btnSettings, _btnHelp, _btnAccount, _btnSummaryBar, _btnResetProject, _btnSubmitProject, _btnCollapse, _btnMenu, _btnCloseDock
        });
        _titleBar.Controls.Add(titleRight);
        _titleBar.Controls.Add(titleLeft);

        // 3. Tab Row (30px: Tổng quan + Câu 1..N)
        _tabBar = new Panel { Dock = DockStyle.Top, Height = S(30), Padding = new Padding(6, 2, 6, 0) };
        _tabFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true,
            BackColor = Color.Transparent, Margin = new Padding(0)
        };
        _tabBar.Controls.Add(_tabFlow);

        // 4. Bottom Action Bar (38px, compact & zero clipping even at 1366x768 @ 150% DPI)
        _actionBar = new Panel { Dock = DockStyle.Bottom, Height = S(38), Padding = new Padding(8, S(4), 8, S(4)) };

        var actLeft = new FlowLayoutPanel { Dock = DockStyle.Left, AutoSize = true, WrapContents = false, BackColor = Color.Transparent };
        _btnPrev = MakeActionBtn("← Trước", S(76), (_, _) => MoveTask(-1));
        _tip.SetToolTip(_btnPrev, "Câu trước (Alt+Left)");
        actLeft.Controls.Add(_btnPrev);

        var actRight = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false, BackColor = Color.Transparent };
        _btnNext = MakeActionBtn("Sau →", S(76), (_, _) => MoveTask(1));
        _tip.SetToolTip(_btnNext, "Câu sau (Alt+Right)");
        actRight.Controls.Add(_btnNext);

        var actCenter = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, BackColor = Color.Transparent, Padding = new Padding(8, 0, 8, 0) };
        _btnFlag = MakeActionBtn("⚑ Xem lại", S(84), (_, _) => ToggleFlag());
        _tip.SetToolTip(_btnFlag, "Đánh dấu xem lại (Alt+F)");
        _btnDone = MakeActionBtn("✓ Xong", S(74), (_, _) => ToggleDone());
        _tip.SetToolTip(_btnDone, "Đánh dấu hoàn thành (Alt+D)");
        _btnCheck = MakeActionBtn("Kiểm tra", S(86), (_, _) => GradeCurrentTask());
        _btnHint = MakeActionBtn("Gợi ý", S(62), (_, _) => { _hintOpen = !_hintOpen; RefreshContent(); });
        _btnSolution = MakeActionBtn("Cách làm", S(76), (_, _) => ShowSolutionDialog());
        _lblInlineFeedback = new Label { AutoSize = true, Font = new Font("Segoe UI Semibold", 8.5f), Margin = new Padding(8, 7, 0, 0), Text = "", UseMnemonic = false };

        bool isTraining = _mode == "training";
        _btnCheck.Visible = isTraining;
        _btnHint.Visible = isTraining;
        _btnSolution.Visible = isTraining;

        // Gom các nút phụ vào menu "Khác" để không bao giờ bị cắt nút ở màn 1366x768 / DPI 150%
        var actMoreMenu = new ContextMenuStrip();
        actMoreMenu.Items.Add("⚑ Đánh dấu xem lại (Alt+F)", null, (_, _) => ToggleFlag());
        actMoreMenu.Items.Add("✓ Đánh dấu hoàn thành (Alt+D)", null, (_, _) => ToggleDone());
        if (isTraining)
            actMoreMenu.Items.Add("Xem cách làm chi tiết", null, (_, _) => ShowSolutionDialog());
        var btnActMore = MakeActionBtn("⋯", S(34), (_, _) => { });
        btnActMore.Click += (_, _) => actMoreMenu.Show(btnActMore, new Point(0, -actMoreMenu.PreferredSize.Height));
        _tip.SetToolTip(btnActMore, "Thao tác khác: Đánh dấu xem lại, Đánh dấu hoàn thành, Xem cách làm");
        _btnFlag.Visible = false;
        _btnDone.Visible = false;
        _btnSolution.Visible = false;

        actCenter.Controls.AddRange(new Control[] { _btnCheck, _btnHint, btnActMore, _lblInlineFeedback });
        _actionBar.Controls.Add(actCenter);
        _actionBar.Controls.Add(actRight);
        _actionBar.Controls.Add(actLeft);

        // 5. Content Area (fills remaining height, high contrast, zero wasted space)
        _contentPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 6, 12, 4), AutoScroll = true };
        _lblObjective = new Label
        {
            Dock = DockStyle.Top, Height = S(20), TextAlign = ContentAlignment.MiddleRight,
            Font = new Font("Segoe UI Semibold", 8.5f), Text = "", UseMnemonic = false
        };
        _lblBodyText = new RichTextBox
        {
            Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None,
            ScrollBars = RichTextBoxScrollBars.Vertical, WordWrap = true, DetectUrls = true,
            Font = new Font("Segoe UI", _contentFontPt), Text = "Chưa mở đề thi. Bấm nút Đổi đề để bắt đầu..."
        };
        _hintPanel = new Panel { Dock = DockStyle.Top, AutoSize = true, Visible = false, Padding = new Padding(8, 4, 8, 4), Margin = new Padding(0, 4, 0, 0) };
        _lblHintText = new Label { AutoSize = true, Font = new Font("Segoe UI", 9f), Text = "" };
        _hintPanel.Controls.Add(_lblHintText);

        _btnOpenProjectFolderInline = new Button
        {
            Text = "📂 Mở thư mục file dự án",
            AutoSize = true,
            Height = S(28),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(0xEE, 0xF4, 0xFB),
            ForeColor = Color.FromArgb(0x0F, 0x6C, 0xBD),
            Font = new Font("Segoe UI Semibold", 8.8f),
            Margin = new Padding(0, 6, 0, 0),
            Visible = false,
            Dock = DockStyle.Top
        };
        _btnOpenProjectFolderInline.FlatAppearance.BorderColor = Color.FromArgb(0x0F, 0x6C, 0xBD);
        _btnOpenProjectFolderInline.Click += (_, _) => OpenProjectFolder();

        _contentPanel.Controls.Add(_lblBodyText);
        _contentPanel.Controls.Add(_btnOpenProjectFolderInline);
        _contentPanel.Controls.Add(_hintPanel);
        _contentPanel.Controls.Add(_lblObjective);

        Controls.Add(_contentPanel);
        Controls.Add(_actionBar);
        Controls.Add(_tabBar);
        Controls.Add(_titleBar);
        Controls.Add(_resizeGrip);
    }

    private Button MakeSubjectSwitchBtn(string letter, string appKey, Color color)
    {
        bool installed = OfficeComHost.IsOfficeInstalled(appKey);
        var b = new Button
        {
            Text = letter,
            Size = new Size(S(24), S(24)),
            FlatStyle = FlatStyle.Flat,
            BackColor = installed ? Color.FromArgb(60, 255, 255, 255) : Color.FromArgb(20, 255, 255, 255),
            ForeColor = installed ? Color.White : Color.FromArgb(170, 255, 255, 255),
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Margin = new Padding(1, 0, 1, 0),
            Tag = (appKey, color, installed),
            Cursor = installed ? Cursors.Hand : Cursors.Default
        };
        b.FlatAppearance.BorderSize = 0;
        var subj = SubjectTheme.GetSubject(appKey);
        _tip.SetToolTip(b, installed ? $"Chuyển sang {subj.Name} ({subj.ExamCode})" : $"{subj.Name} chưa được cài trên máy");
        b.Click += (_, _) =>
        {
            if (!installed)
            {
                MessageBox.Show(this, $"{subj.Name} chưa được cài đặt trên máy này.", "Chưa có Office", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (_appKind == appKey) return;
            var sample = FindBundledSampleForApp(appKey);
            if (!string.IsNullOrWhiteSpace(sample)) LoadExam(sample);
        };
        return b;
    }

    private Button MakeHeaderBtn(string text, int width, EventHandler onClick)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(Math.Max(26, width), S(24)), Height = S(24),
            Padding = new Padding(6, 0, 6, 0), FlatStyle = FlatStyle.Flat,
            ForeColor = Color.White, BackColor = Color.FromArgb(44, 255, 255, 255),
            Font = new Font("Segoe UI", 8.2f), Margin = new Padding(2, 0, 2, 0), TabStop = true
        };
        b.FlatAppearance.BorderSize = 0;
        b.Click += onClick;
        return b;
    }

    private Button MakeActionBtn(string text, int width, EventHandler onClick)
    {
        var b = new Button
        {
            Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(Math.Max(56, width), S(26)), Height = S(26),
            Padding = new Padding(8, 0, 8, 0), FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 8.5f), Margin = new Padding(2, 0, 2, 0), TabStop = true
        };
        b.FlatAppearance.BorderSize = 1;
        b.Click += onClick;
        return b;
    }

    private void InitTrayAndEmergencyControls()
    {
        if (DockStabilitySelfTest.IsRunning) return;
        try
        {
            var trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("Hiện bảng thi CertiLab", null, (_, _) =>
            {
                if (_dockMethod == "off") SetDockMode("float");
                Visible = true;
                Activate();
            });
            trayMenu.Items.Add("Chế độ Thanh nổi (An toàn · Mặc định)", null, (_, _) => SetDockMode("float"));
            trayMenu.Items.Add("Chế độ Dính đáy (AppBar)", null, (_, _) => SetDockMode("appbar"));
            trayMenu.Items.Add(new ToolStripSeparator());
            trayMenu.Items.Add("Khôi phục màn hình ngay (Ctrl+Alt+Shift+M)", null, (_, _) => ResetScreenAndSwitchToFloat());
            trayMenu.Items.Add("Thoát và khôi phục màn hình", null, (_, _) =>
            {
                ResetScreenAndSwitchToFloat();
                Close();
            });

            _tray = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = "CertiLab — Nền tảng luyện thi và mô phỏng chứng chỉ MOS",
                ContextMenuStrip = trayMenu,
                Visible = !_simViewport.HasValue
            };
            _tray.DoubleClick += (_, _) =>
            {
                if (_dockMethod == "off") SetDockMode("float");
                Visible = true;
                Activate();
            };
        }
        catch { }
    }

    private void UpdateDockMenuChecks()
    {
        if (_miModeFloat != null) _miModeFloat.Checked = _dockMethod == "float";
        if (_btnResetScreenBar != null) _btnResetScreenBar.Visible = _dockMethod == "appbar";
        if (_miModeAppBar != null) _miModeAppBar.Checked = _dockMethod == "appbar";
        if (_miModeOff != null) _miModeOff.Checked = _dockMethod == "off";
    }

    public void SetDockMode(string newMode)
    {
        var norm = NormalizeDockMode(newMode);
        if (_dockMethod == norm && Visible == (norm != "off")) return;
        DockDiagLogger.Log("SET_DOCK_MODE", $"{_dockMethod} -> {norm}", Handle, "user");
        if (_dockMethod == "appbar" && norm != "appbar")
            _appBar.Unregister();

        _dockMethod = norm;
        UpdateDockMenuChecks();

        if (_dockMethod == "off")
        {
            Visible = false;
            _tray?.ShowBalloonTip(2500, "CertiLab đang chạy dưới khay hệ thống", "Nhấp đúp biểu tượng CertiLab ở khay hệ thống để mở lại bảng thi.", ToolTipIcon.Info);
            return;
        }

        Visible = true;
        ApplyBottomDock("mode_switch");
    }

    public void ResetScreenAndSwitchToFloat()
    {
        DockDiagLogger.Log("EMERGENCY_RESET_SCREEN", "Detaching AppBar and restoring WorkArea", Handle, "hotkey");
        _appBar.Unregister();
        ScreenRecovery.RestoreAllMonitorsWorkArea();
        _dockMethod = "float";
        UpdateDockMenuChecks();
        Visible = true;
        ApplyBottomDock("mode_switch");
        _lblInlineFeedback.Text = "✓ Đã khôi phục vùng làm việc màn hình & chuyển sang Thanh nổi an toàn";
    }

    private void ApplyBottomDock(string reason = "manual")
    {
        if (_dockMethod == "off")
        {
            _appBar.Unregister();
            Visible = false;
            return;
        }

        float effScale = Math.Max(_dpiScale, DeviceDpi > 0 ? DeviceDpi / 96f : 1f);
        int targetH = _collapsed ? Math.Clamp((int)Math.Round(36 * effScale), 36, 64) : _expandedHeight;
        if (!_dockBridge.IsActive)
        {
            _tabBar.Visible = !_collapsed;
            _contentPanel.Visible = !_collapsed;
            _actionBar.Visible = !_collapsed;
        }
        _btnCollapse.Text = _collapsed ? "▴" : "▾";

        DockWindowController.ApplyPosition(this, _appBar, _dockMethod, _simViewport, targetH, _collapsed, reason);

        _lblBodyText.MaximumSize = new Size(Math.Max(400, Width - 36), 0);
        try
        {
            if (!SuppressOfficeLaunchForSelfTest && _office.IsOpen)
            {
                var (_, _, cleanWa, _, _) = AppBarHelper.ComputeTargetBottomRect(Handle, targetH, _collapsed);
                _office.RefitOfficeAboveBottomBar(_simViewport, _dockMethod == "appbar" ? 0 : targetH, cleanWa.ToRectangle());
            }
        }
        catch { }
    }

    public void CloseDockSafely()
    {
        SaveSessionProgress(includeWorkBackup: true);
        TryAutoSnapshot("close_dock");
        if (_dockMethod != "off")
            _dockModeBeforeHide = _dockMethod;
        SetDockMode("off");
        try
        {
            if (!SuppressOfficeLaunchForSelfTest && _office.IsOpen)
                _office.RefitOfficeAboveBottomBar(_simViewport, 0);
        }
        catch { }
        if (!_simViewport.HasValue && !_closingOrDisposed)
            ShowRestorePill();
    }

    public void ReopenDockFromHidden()
    {
        HideRestorePill();
        var restoreMode = string.IsNullOrWhiteSpace(_dockModeBeforeHide) || _dockModeBeforeHide == "off" ? "float" : _dockModeBeforeHide;
        SetDockMode(restoreMode);
        PushDockStateToWebView();
    }

    private void ShowRestorePill()
    {
        try
        {
            HideRestorePill();
            bool en = DesktopStrings.IsEnglish;
            var tok = SubjectTheme.GetTokens(_appKind, _isDark);
            var pill = new Form
            {
                Text = "CertiLab",
                FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false,
                TopMost = true,
                StartPosition = FormStartPosition.Manual,
                BackColor = tok.Accent,
                Padding = new Padding(2)
            };
            float sc = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
            int h = (int)Math.Round(34 * sc);
            var flow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = false,
                BackColor = tok.Accent,
                Padding = new Padding((int)Math.Round(4 * sc), (int)Math.Round(3 * sc), (int)Math.Round(4 * sc), (int)Math.Round(3 * sc))
            };
            var btnShow = new Button
            {
                Text = en ? "▴ Show CertiLab Dock" : "▴ Mở lại khung đề CertiLab",
                AutoSize = true,
                Height = (int)Math.Round(26 * sc),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.White,
                ForeColor = tok.Accent,
                Font = new Font("Segoe UI", 8.8f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                Margin = new Padding(0, 0, (int)Math.Round(4 * sc), 0)
            };
            btnShow.FlatAppearance.BorderSize = 0;
            btnShow.Click += (_, _) => ReopenDockFromHidden();

            var btnHome = new Button
            {
                Text = "🏠",
                Width = (int)Math.Round(28 * sc),
                Height = (int)Math.Round(26 * sc),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(48, 255, 255, 255),
                ForeColor = Color.White,
                Font = new Font("Segoe UI", 8.8f, FontStyle.Bold),
                Cursor = Cursors.Hand,
                Margin = new Padding(0)
            };
            btnHome.FlatAppearance.BorderSize = 0;
            _tip.SetToolTip(btnHome, en ? "Return to CertiLab Home (progress saved)" : "Về trang chủ CertiLab (đã lưu bài làm)");
            btnHome.Click += (_, _) =>
            {
                HideRestorePill();
                SaveSessionProgress(includeWorkBackup: true);
                TryAutoSnapshot("home");
                ReturnToHomeRequested = true;
                Close();
            };

            flow.Controls.Add(btnShow);
            flow.Controls.Add(btnHome);
            pill.Controls.Add(flow);
            pill.CreateControl();
            int w = Math.Max((int)Math.Round(215 * sc), flow.PreferredSize.Width + (int)Math.Round(8 * sc));
            pill.Size = new Size(w, h);
            var wa = Screen.FromControl(this).WorkingArea;
            pill.Location = new Point(Math.Max(wa.Left + 8, wa.Right - w - 16), Math.Max(wa.Top + 8, wa.Bottom - h - 12));
            _restorePill = pill;
            pill.Show();
        }
        catch { }
    }

    private void HideRestorePill()
    {
        if (_restorePill == null) return;
        try { _restorePill.Close(); _restorePill.Dispose(); } catch { }
        _restorePill = null;
    }

    private void OpenUnifiedMoreMenu()
    {
        bool en = DesktopStrings.IsEnglish;
        var menu = new ContextMenuStrip();
        var fontSub = new ToolStripMenuItem(en ? $"Text size ({_webFontPx}px)" : $"Cỡ chữ đề bài ({_webFontPx}px)");
        fontSub.DropDownItems.Add(en ? "Smaller (A-)" : "Thu nhỏ chữ (A-)", null, (_, _) =>
        {
            _webFontPx = Math.Clamp(_webFontPx - 1, 11, 18);
            AdjustFont(-1f);
            PushDockStateToWebView();
        });
        fontSub.DropDownItems.Add(en ? "Default (A)" : "Mặc định (A)", null, (_, _) =>
        {
            _webFontPx = 13;
            _contentFontPt = 10.5f * (_dpiScale > 1.2f ? 1.15f : 1.0f);
            RefreshContent();
            PushDockStateToWebView();
        });
        fontSub.DropDownItems.Add(en ? "Larger (A+)" : "Phóng to chữ (A+)", null, (_, _) =>
        {
            _webFontPx = Math.Clamp(_webFontPx + 1, 11, 18);
            AdjustFont(1f);
            PushDockStateToWebView();
        });
        menu.Items.Add(fontSub);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(en ? "Change exam..." : "Đổi đề...", null, (_, _) => { PromptOpenExam(); PushDockStateToWebView(); });
        menu.Items.Add(en ? "My Items & Account" : "Bài của tôi & Tài khoản", null, (_, _) => { OpenLoginOrMyItems(); PushDockStateToWebView(); });
        menu.Items.Add(en ? "Switch Light / Dark theme" : "Chuyển giao diện Sáng / Tối", null, (_, _) =>
        {
            _isDark = !_isDark;
            ApplyTheme();
            PushDockStateToWebView();
        });
        menu.Items.Add(_collapsed ? (en ? "▴ Expand dock (Alt+M)" : "▴ Mở rộng khung đề (Alt+M)") : (en ? "▾ Collapse dock (Alt+M)" : "▾ Thu gọn khung đề (Alt+M)"),
            null, (_, _) => { ToggleCollapse(); PushDockStateToWebView(); });

        var dockSub = new ToolStripMenuItem(en ? "Dock mode" : "Chế độ gắn khung đề");
        var miFloat = new ToolStripMenuItem(en ? "Floating bottom bar (Safe · Default)" : "Thanh nổi ở đáy (An toàn · Mặc định)", null, (_, _) => SetDockMode("float")) { Checked = _dockMethod == "float" };
        var miAppBar = new ToolStripMenuItem(en ? "Pinned bottom AppBar" : "Dính đáy màn hình (AppBar)", null, (_, _) => SetDockMode("appbar")) { Checked = _dockMethod == "appbar" };
        dockSub.DropDownItems.Add(miFloat);
        dockSub.DropDownItems.Add(miAppBar);
        menu.Items.Add(dockSub);

        menu.Items.Add(en ? "Settings & Diagnostics..." : "Cài đặt & Chẩn đoán...", null, (_, _) => OpenAboutDiagnostics());
        menu.Items.Add(en ? "Help & Guide" : "Trợ giúp & Hướng dẫn", null, (_, _) => { using var g = new PerAppGuideDialog(_appKind); g.ShowDialog(this); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(en ? "Hide dock (keep working in Office)" : "Đóng / ẩn khung đề (giữ nguyên bài đang làm)", null, (_, _) => CloseDockSafely());
        menu.Items.Add(en ? "Save & return to CertiLab Home" : "Lưu & về trang chủ CertiLab", null, (_, _) =>
        {
            SaveSessionProgress(includeWorkBackup: true);
            TryAutoSnapshot("home");
            ReturnToHomeRequested = true;
            Close();
        });

        var cursorPt = Cursor.Position;
        menu.Show(cursorPt.X, Math.Max(12, Top - menu.PreferredSize.Height - 2));
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_QUERYENDSESSION = 0x0011;
        const int WM_ENDSESSION = 0x0016;
        const int WM_WINDOWPOSCHANGING = 0x0046;
        const int WM_WINDOWPOSCHANGED = 0x0047;
        const int WM_DISPLAYCHANGE = 0x007E;
        const int WM_DPICHANGED = 0x02E0;
        const int WM_HOTKEY = 0x0312;

        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HotkeyIdResetScreen)
        {
            ResetScreenAndSwitchToFloat();
            return;
        }
        if (m.Msg == WM_QUERYENDSESSION || m.Msg == WM_ENDSESSION)
        {
            EmergencyReleaseDock();
        }
        else if (m.Msg == WM_WINDOWPOSCHANGING)
        {
            if (_dockMethod == "appbar" && _appBar.IsRegistered && !_draggingResize)
                _appBar.LockWindowPosIfDocked(ref m);
        }
        else if (m.Msg == _appBar.CallbackMessageId)
        {
            int wp = m.WParam.ToInt32();
            if (wp == AppBarHelper.ABN_FULLSCREENAPP)
            {
                _appBar.HandleFullscreenApp(this, m.LParam != IntPtr.Zero);
            }
            else if (wp == AppBarHelper.ABN_POSCHANGED)
            {
                DockDiagLogger.Log("ABN_POSCHANGED", $"lParam={m.LParam} curBounds={Bounds}", Handle, "shell");
                if (_dockMethod == "appbar" && !_appBar.ShouldIgnoreSelfPosChanged())
                    ScheduleDebouncedDock("abn_poschanged");
            }
        }
        else if (m.Msg == WM_WINDOWPOSCHANGED)
        {
            DockDiagLogger.Log("WM_WINDOWPOSCHANGED", $"curBounds={Bounds}", Handle, "win32");
        }
        else if (m.Msg == WM_DPICHANGED)
        {
            DockDiagLogger.Log("WM_DPICHANGED", $"wParam={m.WParam}", Handle, "win32");
            ScheduleDebouncedDock("dpi_change");
        }
        else if (m.Msg == WM_DISPLAYCHANGE)
        {
            DockDiagLogger.Log("WM_DISPLAYCHANGE", $"lParam={m.LParam}", Handle, "win32");
            ScheduleDebouncedDock("display_change");
        }
        base.WndProc(ref m);
    }

    private void ToggleCollapse()
    {
        _collapsed = !_collapsed;
        ApplyBottomDock("user_collapse");
    }

    private void AdjustFont(float delta)
    {
        _contentFontPt = Math.Clamp(_contentFontPt + delta, 8.5f, 16f);
        RefreshContent();
    }

    private void OnKeyShortcut(object? sender, KeyEventArgs e)
    {
        if (!e.Alt) return;
        if (e.KeyCode == Keys.Left) { MoveTask(-1); e.Handled = true; }
        else if (e.KeyCode == Keys.Right) { MoveTask(1); e.Handled = true; }
        else if (e.KeyCode == Keys.F) { ToggleFlag(); e.Handled = true; }
        else if (e.KeyCode == Keys.D) { ToggleDone(); e.Handled = true; }
        else if (e.KeyCode == Keys.M) { ToggleCollapse(); e.Handled = true; }
    }

    private static string? FindBundledSampleForApp(string appKind)
    {
        var fileName = appKind switch
        {
            "word" => "mo110-sample-1.json",
            "powerpoint" => "mo310-sample-1.json",
            _ => "mo210-sample-1.json"
        };
        var certiApp = Path.Combine(AppBrand.DataDir, "App");
        var localApp = Path.Combine(AppBrand.LegacyMosPracticeDir, "App");
        var roots = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Exams", "Samples"),
            Path.Combine(AppContext.BaseDirectory, "Samples"),
            Path.Combine(certiApp, "Exams", "Samples"),
            Path.Combine(certiApp, "Samples"),
            Path.Combine(localApp, "Exams", "Samples"),
            Path.Combine(localApp, "Samples"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "AddIn", "Exams", "Samples")),
        };
        foreach (var dir in roots)
        {
            try
            {
                var p = Path.Combine(dir, fileName);
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        return null;
    }

    private string GetAccountButtonLabel()
    {
        if (!_auth.IsSignedIn) return "👤 Đăng nhập";
        var shortName = _auth.DisplayName.Length > 16 ? _auth.DisplayName[..15] + "…" : _auth.DisplayName;
        return $"👤 {shortName}";
    }

    private void OpenLoginOrMyItems()
    {
        using var dlg = new LoginMyItemsDialog(_auth);
        var res = dlg.ShowDialog(this);
        _auth = dlg.Session;
        _btnAccount.Text = GetAccountButtonLabel();
        if (res == DialogResult.OK && dlg.SelectedPackage != null)
            LoadExamPackage(dlg.SelectedPackage);
    }

    private void OpenOfficePicker()
    {
        using var dlg = new OfficePickerDialog("Chuyển môn / Mở ứng dụng Office", "Chọn Word, Excel hoặc PowerPoint để đổi giao diện và mở ứng dụng tương ứng.");
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedApp))
        {
            _appKind = dlg.SelectedApp;
            ApplyTheme();
            RefreshContent();
        }
    }

    private async Task CheckRemoteClientConfigAndUpdatesAsync()
    {
        if (!_forceAppBar && !_simViewport.HasValue && !string.IsNullOrWhiteSpace(_auth.ServerUrl))
        {
            try
            {
                var resp = await ExamEngine.ApiClient.Shared.GetAsync(_auth.ServerUrl, "/api/addin/client-config");
                if (resp.Ok)
                {
                    using var doc = JsonDocument.Parse(resp.Body);
                    var r = doc.RootElement;
                    bool killAppBar = r.TryGetProperty("killAppBar", out var kp) && kp.ValueKind == JsonValueKind.True;
                    string remoteDock = r.TryGetProperty("dockMode", out var dp) ? (dp.GetString() ?? "float") : "float";
                    if (killAppBar && _dockMethod == "appbar")
                    {
                        DockDiagLogger.Log("REMOTE_KILL_SWITCH_ACTIVE", "Server disabled AppBar -> switching to float", Handle, "server");
                        if (IsHandleCreated && !IsDisposed)
                            BeginInvoke(() => SetDockMode("float"));
                    }
                    else if (remoteDock == "off" && _dockMethod != "off")
                    {
                        if (IsHandleCreated && !IsDisposed)
                            BeginInvoke(() => SetDockMode("off"));
                    }
                }
            }
            catch { }
        }
        await CheckForUpdatesBackgroundAsync();
    }

    private async Task ReportAnonymousDockTelemetryAsync(string evt)
    {
        if (string.IsNullOrWhiteSpace(_auth.ServerUrl)) return;
        try
        {
            await ExamEngine.ApiClient.Shared.PostJsonAsync(
                _auth.ServerUrl,
                "/api/addin/dock-telemetry",
                new { @event = evt, version = UpdateService.CurrentVersion });
        }
        catch { }
    }

    private void VerifyPostUpdateIfRequested()
    {
        if (string.IsNullOrWhiteSpace(_postUpdateVerifyVersion)) return;
        var cur = UpdateService.CurrentVersion;
        if (!UpdateService.IsNewer(_postUpdateVerifyVersion, cur))
        {
            DeltaUpdater.MarkUpdateVerified(cur);
            UpdateService.LogUpdate($"Post-update verification PASSED: running v{cur} (expected >= v{_postUpdateVerifyVersion})");
            _lblInlineFeedback.Text = $"✓ Đã cập nhật thành công lên v{cur}!";
            _tray?.ShowBalloonTip(4000, "CertiLab đã cập nhật", $"Bạn đang sử dụng phiên bản mới nhất v{cur}.", ToolTipIcon.Info);
        }
        else
        {
            UpdateService.LogUpdate($"Post-update verification WARNING: running v{cur} < expected v{_postUpdateVerifyVersion} (path={UpdateService.RunningExePath})");
            MessageBox.Show(
                this,
                $"Cảnh báo: Tiến trình đang chạy vẫn là phiên bản v{cur} (chưa phải v{_postUpdateVerifyVersion}).\n\nĐường dẫn đang chạy:\n{UpdateService.RunningExePath}\n\nHãy mở mục 'Giới thiệu & Chẩn đoán' trong menu ⋯ để xem chi tiết.",
                "Xác minh phiên bản sau cập nhật",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void OpenAboutDiagnostics()
    {
        using var dlg = new AboutDiagnosticsDialog(_auth.ServerUrl, _availableUpdate, () => OnUpdateButtonClick());
        dlg.ShowDialog(this);
    }

    private async Task CheckForUpdatesBackgroundAsync()
    {
        try
        {
            UpdateManifestInfo? info = null;
            if (!string.IsNullOrWhiteSpace(_simulateUpdateVersion))
            {
                info = new UpdateManifestInfo(
                    LatestVersion: _simulateUpdateVersion,
                    MinSupportedVersion: "1.0.0",
                    ReleaseDate: DateTime.UtcNow.ToString("yyyy-MM-dd"),
                    ReleaseNotes: new[]
                    {
                        "Thống nhất 1 nguồn phiên bản 4 thành phần (hết vòng lặp cập nhật)",
                        "Màn hình Giới thiệu & Chẩn đoán kèm sao chép 1 bấm",
                        "Trình cập nhật an toàn có sao lưu & rollback khi tệp bị khóa"
                    },
                    SetupExeUrl: $"{_auth.ServerUrl.TrimEnd('/')}/api/addin/download",
                    DownloadUrl: $"{_auth.ServerUrl.TrimEnd('/')}/api/addin/download",
                    Sha256: "",
                    SetupSha256: "",
                    Size: 0,
                    Required: false);
            }
            else
            {
                info = await UpdateService.CheckAsync(_auth.ServerUrl);
            }

            if (info != null && UpdateService.IsNewer(info.LatestVersion, UpdateService.CurrentVersion))
            {
                _availableUpdate = info;
                if (IsHandleCreated && !IsDisposed)
                {
                    BeginInvoke(async () =>
                    {
                        _btnUpdate.Text = $"● Mới v{info.LatestVersion}";
                        _btnUpdate.BackColor = Color.FromArgb(0xDC, 0x26, 0x26); // Brief 1-time highlight pulse
                        _btnUpdate.ForeColor = Color.White;
                        _btnUpdate.Font = new Font("Segoe UI", 8.2f, FontStyle.Bold);
                        _tip.SetToolTip(_btnUpdate, $"Đã có phiên bản mới v{info.LatestVersion} (hiện tại v{UpdateService.CurrentVersion}). Bấm để cập nhật.");
                        await Task.Delay(550);
                        if (!IsDisposed) _btnUpdate.BackColor = Color.FromArgb(0xD9, 0x77, 0x06);

                        // Never interrupt an active exam; show startup dialog only when idle and not snoozed
                        bool canPromptNow = !_updatePromptShownThisSession &&
                                            (_exam == null || info.Required) &&
                                            (info.Required || !UpdateService.IsSnoozed(info.LatestVersion)) &&
                                            !_simViewport.HasValue;
                        if (canPromptNow)
                        {
                            _updatePromptShownThisSession = true;
                            await PromptAndRunUpdateAsync(info);
                        }
                    });
                }
            }
        }
        catch { }
    }

    private async void OnUpdateButtonClick()
    {
        var res = await UpdateService.CheckDetailedAsync(_auth.ServerUrl);
        if (res.Status == UpdateCheckStatus.Failed)
        {
            MessageBox.Show(
                this,
                $"Không kiểm tra được bản cập nhật lúc này:\n{res.ErrorReason}\n\nPhiên bản hiện tại: v{UpdateService.CurrentVersion}.\nBạn có thể thử lại hoặc mở mục 'Giới thiệu & Chẩn đoán' trong menu ⋯ để xem nhật ký.",
                "Không kiểm tra được cập nhật",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            return;
        }
        var info = res.Manifest ?? _availableUpdate;
        if (info == null || res.Status == UpdateCheckStatus.UpToDate || !UpdateService.IsNewer(info.LatestVersion, UpdateService.CurrentVersion))
        {
            MessageBox.Show(
                this,
                $"Đã mới nhất (v{UpdateService.CurrentVersion}).\nKiểm tra lúc {res.CheckedAtLocal:HH:mm:ss}.",
                "Kiểm tra cập nhật",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        _availableUpdate = info;
        await PromptAndRunUpdateAsync(info);
    }

    private async Task PromptAndRunUpdateAsync(UpdateManifestInfo info)
    {
        using var dlg = new UpdatePromptDialog(info, _exam != null);
        var res = dlg.ShowDialog(this);
        if (dlg.Choice == UpdatePromptAction.SnoozeOneDay)
        {
            UpdateService.SnoozeVersionForOneDay(info.LatestVersion);
            return;
        }
        if (res != DialogResult.OK || dlg.Choice != UpdatePromptAction.UpdateNow)
            return;

        SaveSessionProgress();
        var useExe = !string.IsNullOrWhiteSpace(info.SetupExeUrl);
        var url = useExe ? info.SetupExeUrl : info.DownloadUrl;
        var expectedSha = useExe ? info.SetupSha256 : info.Sha256;
        _btnUpdate.Enabled = false;
        _btnUpdate.Text = "Đang tải 0%...";
        try
        {
            var deltaStatus = new Progress<string>(msg =>
            {
                if (IsHandleCreated && !IsDisposed) _btnUpdate.Text = msg;
            });
            if (await DeltaUpdater.TryStartDeltaUpdateAsync(info, deltaStatus))
            {
                BeginInvoke(Close);
                return;
            }
            var prog = new Progress<int>(pct =>
            {
                if (IsHandleCreated && !IsDisposed) _btnUpdate.Text = $"Đang tải {pct}%...";
            });
            var file = await UpdateService.DownloadAndVerifyAsync(url, expectedSha, info.LatestVersion, prog);
            _btnUpdate.Text = $"⬆ Cài v{info.LatestVersion}";
            UpdateService.LaunchUpdaterHelper(file, info.LatestVersion);
            BeginInvoke(Close);
        }
        catch (Exception ex)
        {
            UpdateService.LogUpdate($"Update failed: {ex.Message}");
            MessageBox.Show(this, "Không thể hoàn tất tải bản cập nhật:\n" + ex.Message, "Lỗi cập nhật", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _btnUpdate.Text = $"● Mới v{info.LatestVersion}";
        }
        finally
        {
            _btnUpdate.Enabled = true;
        }
    }

    private async Task HandleLaunchUriAsync(string uriText)
    {
        try
        {
            var uri = new Uri(uriText);
            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            string sessionId = segments.Length > 0 ? segments[^1] : "";
            if (uri.Host.Equals("session", StringComparison.OrdinalIgnoreCase) && segments.Length > 0)
                sessionId = segments[0];

            string code = "";
            string server = _auth.ServerUrl;
            var q = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            foreach (var kv in q)
            {
                var idx = kv.IndexOf('=');
                if (idx <= 0) continue;
                var k = Uri.UnescapeDataString(kv[..idx]);
                var v = Uri.UnescapeDataString(kv[(idx + 1)..]);
                if (k.Equals("code", StringComparison.OrdinalIgnoreCase)) code = v;
                else if (k.Equals("server", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(v)) server = v.TrimEnd('/');
            }

            if (uri.Host.Equals("auth", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(code))
                {
                    using var httpAuth = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                    using var reqAuth = new HttpRequestMessage(HttpMethod.Post, $"{server.TrimEnd('/')}/api/auth/app-exchange")
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { code, codeVerifier = "" }), System.Text.Encoding.UTF8, "application/json")
                    };
                    using var respAuth = await httpAuth.SendAsync(reqAuth);
                    if (respAuth.IsSuccessStatusCode)
                    {
                        var authRaw = await respAuth.Content.ReadAsStringAsync();
                        using var adoc = JsonDocument.Parse(authRaw);
                        var ar = adoc.RootElement;
                        if (ar.TryGetProperty("token", out var at) && ar.TryGetProperty("user", out var au))
                        {
                            _auth = new SavedAuthSession
                            {
                                ServerUrl = server,
                                Token = at.GetString() ?? "",
                                UserId = au.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "",
                                DisplayName = au.TryGetProperty("displayName", out var dnp) ? dnp.GetString() ?? "Học viên" : "Học viên",
                                Role = au.TryGetProperty("role", out var rp) ? rp.GetString() ?? "student" : "student",
                                StudentCode = au.TryGetProperty("studentCode", out var scp) ? scp.GetString() ?? "" : "",
                            };
                            SecureAuthStore.Save(_auth);
                            _btnAccount.Text = GetAccountButtonLabel();
                            _lblInlineFeedback.Text = $"✓ Đã đăng nhập: {_auth.DisplayName}";
                        }
                    }
                }
                return;
            }

            if (string.IsNullOrWhiteSpace(code))
            {
                MessageBox.Show(this, "Liên kết mở bài thiếu mã xác thực phiên. Vui lòng bấm lại nút 'Mở ngay trong CertiLab' trên Web.", "Liên kết không hợp lệ", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _lblBodyText.Text = "Đang xác thực phiên học từ CertiLab Web và tải gói bài...";
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{server.TrimEnd('/')}/api/sessions/exchange-code")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { code }), System.Text.Encoding.UTF8, "application/json")
            };
            using var resp = await http.SendAsync(req);
            var raw = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                MessageBox.Show(this, $"Mã mở bài đã hết hạn hoặc đã được sử dụng.\nVui lòng bấm lại 'Mở ngay trong CertiLab' trên Web.", "Không thể mở phiên học", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.TryGetProperty("token", out var tokProp) && root.TryGetProperty("user", out var uProp))
            {
                _auth = new SavedAuthSession
                {
                    ServerUrl = server,
                    Token = tokProp.GetString() ?? "",
                    UserId = uProp.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "",
                    DisplayName = uProp.TryGetProperty("displayName", out var dnp) ? dnp.GetString() ?? "Học viên" : "Học viên",
                    Role = uProp.TryGetProperty("role", out var rp) ? rp.GetString() ?? "student" : "student",
                    StudentCode = uProp.TryGetProperty("studentCode", out var scp) ? scp.GetString() ?? "" : "",
                };
                SecureAuthStore.Save(_auth);
                _btnAccount.Text = GetAccountButtonLabel();
            }

            var sess = root.GetProperty("session");
            var attemptId = sess.TryGetProperty("id", out var aid) ? aid.GetString() ?? sessionId : sessionId;
            var mode = sess.TryGetProperty("mode", out var mp) ? mp.GetString() ?? "training" : "training";
            int elapsed = sess.TryGetProperty("elapsedSeconds", out var ep) && ep.TryGetInt32(out var eVal) ? eVal : 0;

            var pkgDest = Path.Combine(_workRoot, $"session_{attemptId}.mospractice");
            await SecureAuthStore.DownloadAuthedPackageAsync(_auth, $"/api/sessions/{Uri.EscapeDataString(attemptId)}/package.mospractice", pkgDest);
            var pkg = MosPackageLoader.Load(pkgDest, mode);
            LoadExamPackage(pkg with { AttemptId = attemptId, ServerUrl = server }, elapsed);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Không thể mở phiên học từ liên kết: " + ex.Message, "Lỗi mở phiên học", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void PromptOpenExam()
    {
        using var ofd = new OpenFileDialog
        {
            Filter = "Gói đề CertiLab (*.certilab;*.mospractice;*.expractice;*.json)|*.certilab;*.mospractice;*.expractice;*.json|Tất cả (*.*)|*.*",
            Title = "Chọn gói đề thi CertiLab"
        };
        if (ofd.ShowDialog(this) == DialogResult.OK) LoadExam(ofd.FileName);
    }

    private void OpenProjectFolder()
    {
        try
        {
            var dir = Directory.Exists(_workRoot) ? _workRoot : _examBaseDir;
            if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch { }
    }

    public void LoadExam(string examPath)
    {
        try
        {
            var pkg = MosPackageLoader.Load(examPath, _mode);
            _currentExamPath = Path.GetFullPath(examPath);
            LoadExamPackage(pkg);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Không thể mở tệp đề", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    public void LoadExamPackage(LoadedExamPackage pkg, int initialElapsedSec = 0, bool openInitialProject = true)
    {
        var match = SubjectTheme.CheckHostExamMatch(_lockedHost, pkg.AppKind);
        if (!match.Allowed)
        {
            MessageBox.Show(this, $"{match.Reason}\n\n{match.Hint}", "Không thể mở đề khác môn", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _exam = pkg.Exam;
        _examBaseDir = pkg.BaseDir;
        _appKind = pkg.AppKind;
        _activeAttemptId = pkg.AttemptId;
        _currentExamPath = pkg.SourcePackagePath ?? "";
        _mode = pkg.Mode == "testing" ? "testing" : pkg.Mode == "assignment" ? "assignment" : "training";
        _lblMode.Text = _mode == "testing" ? "Testing" : _mode == "assignment" ? "Bài tập" : "Training";
        bool isTraining = _mode == "training";
        _btnCheck.Visible = isTraining;
        _btnHint.Visible = isTraining;
        _btnSolution.Visible = isTraining;

        _remainingSec = Math.Max(60, _exam.DurationMinutes * 60 - Math.Max(0, initialElapsedSec));
        _elapsedSec = Math.Max(0, initialElapsedSec);
        _projIdx = 0;
        _activeTab = 1;
        _hintOpen = false;
        _officeLostNotified = false;
        _viewedTasks.Clear();
        _flaggedTasks.Clear();
        _doneTasks.Clear();
        _skippedTasks.Clear();
        _lastResults.Clear();
        _projectWorkFiles.Clear();
        _submittedProjectSnapshots.Clear();
        _persistedSubmittedProjects.Clear();
        _cachedPackageFileName = _snapshotMgr.CacheExamPackage(CurrentRecoveryKey(), pkg.SourcePackagePath, pkg.BaseDir);

        MarkCurrentTaskViewedIfActive();
        ApplyTheme();
        BuildTabs();
        RefreshContent();
        _clock.Start();
        if (openInitialProject)
            OpenProjectInOffice(0, resetStarter: true);
    }

    public void ResumeFromSavedSession(string fallbackExamPath)
    {
        var saved = ExamSessionController.LoadSavedSession(_sessionPath);
        var pathToOpen = saved != null && File.Exists(saved.ExamPath) ? saved.ExamPath : fallbackExamPath;
        if (string.IsNullOrWhiteSpace(pathToOpen) || !File.Exists(pathToOpen))
            return;

        var mode = saved != null && !string.IsNullOrWhiteSpace(saved.Mode) ? saved.Mode : _mode;
        var pkg = MosPackageLoader.Load(pathToOpen, mode);
        _currentExamPath = Path.GetFullPath(pathToOpen);
        LoadExamPackage(pkg, saved?.ElapsedSec ?? 0, openInitialProject: false);
        if (_exam == null) return;

        if (saved != null)
        {
            _projIdx = Math.Clamp(saved.ProjIdx, 0, Math.Max(0, _exam.Projects.Count - 1));
            int maxTab = _exam.Projects[_projIdx].Tasks.Count;
            _activeTab = Math.Clamp(saved.ActiveTab, 0, maxTab);
            _elapsedSec = Math.Max(0, saved.ElapsedSec);
            if (_mode == "testing" && saved.RemainingSec >= 0)
            {
                _remainingSec = saved.RemainingSec;
                _lblClock.Text = $"{_remainingSec / 60:00}:{_remainingSec % 60:00}";
            }

            _doneTasks.Clear();
            foreach (var d in ExamProgressTracker.NormalizeKeys(_exam, saved.Done)) _doneTasks.Add(d);
            _flaggedTasks.Clear();
            foreach (var f in ExamProgressTracker.NormalizeKeys(_exam, saved.Flagged)) _flaggedTasks.Add(f);
            _skippedTasks.Clear();
            foreach (var sk in ExamProgressTracker.NormalizeKeys(_exam, saved.Skipped)) _skippedTasks.Add(sk);
            _viewedTasks.Clear();
            foreach (var v in ExamProgressTracker.InferViewedKeys(
                         _exam, saved.Viewed, _doneTasks, _flaggedTasks, null, _projIdx, _activeTab > 0 ? _activeTab - 1 : -1))
            {
                _viewedTasks.Add(v);
            }

            if (!string.IsNullOrWhiteSpace(saved.WorkBackupDir) && Directory.Exists(saved.WorkBackupDir))
            {
                var ext = _appKind == "word" ? ".docx" : _appKind == "powerpoint" ? ".pptx" : ".xlsx";
                foreach (var p in _exam.Projects)
                {
                    var bFile = Path.Combine(saved.WorkBackupDir, $"{p.Id}{ext}");
                    if (File.Exists(bFile))
                    {
                        var wDest = Path.Combine(_workRoot, $"{p.Id}{ext}");
                        try
                        {
                            File.Copy(bFile, wDest, overwrite: true);
                            _projectWorkFiles[p.Id] = wDest;
                        }
                        catch { }
                    }
                }
            }
        }

        OpenProjectInOffice(_projIdx, resetStarter: !_projectWorkFiles.ContainsKey(_exam.Projects[_projIdx].Id));
        MarkCurrentTaskViewedIfActive();
        BuildTabs();
        RefreshContent();
        PushDockStateToWebView();
    }

    private void MarkCurrentTaskViewedIfActive()
    {
        if (_exam == null || _activeTab <= 0 || _projIdx < 0 || _projIdx >= _exam.Projects.Count) return;
        var key = ExamProgressTracker.MakeTaskKey(_exam, _projIdx, _activeTab - 1);
        if (!string.IsNullOrEmpty(key)) _viewedTasks.Add(key);
    }

    internal ExamProgressSummary BuildCurrentProgressSummary()
    {
        bool en = DesktopStrings.IsEnglish;
        var timeLbl = _mode == "testing"
            ? (en ? "Time remaining" : "Thời gian còn lại")
            : (en ? "Time elapsed" : "Thời gian đã làm");
        var timeVal = _mode == "testing"
            ? ExamProgressTracker.FormatHMS(_remainingSec)
            : ExamProgressTracker.FormatHMS(_elapsedSec);
        int curTaskIdx = _activeTab > 0 ? _activeTab - 1 : -1;
        return ExamProgressTracker.BuildSummary(
            _exam!,
            _projIdx,
            curTaskIdx,
            _viewedTasks,
            _doneTasks,
            _flaggedTasks,
            timeLbl,
            timeVal,
            en);
    }

    internal void NavigateToProjectAndTask(int targetProjIdx, int targetTaskIdx)
    {
        if (_exam == null || _exam.Projects.Count == 0) return;
        targetProjIdx = Math.Clamp(targetProjIdx, 0, _exam.Projects.Count - 1);
        if (targetProjIdx != _projIdx)
        {
            PersistCurrentProjectWorkState();
            _projIdx = targetProjIdx;
            var targetProj = _exam.Projects[_projIdx];
            bool hasExistingWork = _projectWorkFiles.TryGetValue(targetProj.Id, out var wf) && File.Exists(wf);
            OpenProjectInOffice(_projIdx, resetStarter: !hasExistingWork);
        }

        int maxTasks = _exam.Projects[_projIdx].Tasks.Count;
        _activeTab = maxTasks > 0 ? Math.Clamp(targetTaskIdx + 1, 1, maxTasks) : 0;
        _hintOpen = false;
        MarkCurrentTaskViewedIfActive();
        BuildTabs();
        RefreshContent();
        SaveSessionProgress(includeWorkBackup: true);
        TryAutoSnapshot("summary_jump");
        PushDockStateToWebView();
    }

    private void OpenExamSummaryDialog()
    {
        if (_exam == null || _exam.Projects.Count == 0) return;
        bool en = DesktopStrings.IsEnglish;
        var summary = BuildCurrentProgressSummary();
        using var dlg = new ExamEngine.Ui.ExamSummaryDialog(
            summary,
            _appKind,
            _isDark,
            en,
            isAssignment: _mode == "assignment",
            onSaveRequested: () =>
            {
                SaveSessionProgress(includeWorkBackup: true);
                TryAutoSnapshot("manual_save");
                return en
                    ? $"✓ Progress saved ({DateTime.Now:HH:mm:ss})"
                    : $"✓ Đã lưu tiến độ ({DateTime.Now:HH:mm:ss})";
            },
            liveTimeProvider: () =>
            {
                var lbl = _mode == "testing"
                    ? (en ? "Time remaining" : "Thời gian còn lại")
                    : (en ? "Time elapsed" : "Thời gian đã làm");
                var val = _mode == "testing"
                    ? ExamProgressTracker.FormatHMS(_remainingSec)
                    : ExamProgressTracker.FormatHMS(_elapsedSec);
                return (lbl, val);
            });

        dlg.ShowDialog(this);
        if (dlg.ActionTaken == ExamEngine.Ui.ExamSummaryAction.NavigateToTask)
        {
            NavigateToProjectAndTask(dlg.SelectedProjectIndex, dlg.SelectedTaskIndex);
        }
        else if (dlg.ActionTaken == ExamEngine.Ui.ExamSummaryAction.FinishExam)
        {
            var curProj = _exam.Projects[_projIdx];
            if (!CaptureProjectFinalSnapshot(curProj, interactiveOnError: true))
                return;
            SaveSessionProgress(includeWorkBackup: true);
            _clock.Stop();
            ShowFinalReport1000();
        }
        // Closed via X or Esc -> remain on exact current project & task
    }

    private void ApplyTheme()
    {
        var t = SubjectTheme.GetTokens(_appKind, _isDark);
        var subj = SubjectTheme.GetSubject(_appKind);

        BackColor = t.Bg;
        _resizeGrip.BackColor = t.Border;
        _titleBar.BackColor = t.HeaderBg;
        _tabBar.BackColor = t.SurfaceAlt;
        _contentPanel.BackColor = t.Surface;
        _actionBar.BackColor = t.SurfaceAlt;
        _hintPanel.BackColor = t.Bg;

        _lblSubject.Text = $"{subj.Name.Replace("Microsoft ", "").ToUpperInvariant()} · {subj.ExamCode}";
        _lblObjective.ForeColor = t.Muted;
        _lblBodyText.BackColor = t.Surface;
        _lblBodyText.ForeColor = t.Text;
        _lblHintText.ForeColor = t.Text;

        foreach (var b in new[] { _btnPrev, _btnNext, _btnFlag, _btnDone, _btnHint, _btnSolution })
        {
            b.BackColor = t.Surface;
            b.ForeColor = t.Text;
            b.FlatAppearance.BorderColor = t.Border;
        }
        _btnCheck.BackColor = t.Accent;
        _btnCheck.ForeColor = Color.White;
        _btnCheck.FlatAppearance.BorderColor = t.Accent;
        BuildTabs();
    }

    private void BuildTabs()
    {
        _tabFlow.Controls.Clear();
        if (_exam == null || _exam.Projects.Count == 0) return;
        var proj = _exam.Projects[_projIdx];
        var t = SubjectTheme.GetTokens(_appKind, _isDark);
        bool en = DesktopStrings.IsEnglish;

        AddTabButton(0, en ? "Overview" : "Giới thiệu", t);
        for (int i = 0; i < proj.Tasks.Count; i++)
        {
            var key = ExamProgressTracker.MakeTaskKey(proj, _projIdx, proj.Tasks[i], i);
            var prefix = "";
            if (_doneTasks.Contains(key)) prefix += "✓ ";
            if (_flaggedTasks.Contains(key)) prefix += "⚑ ";
            AddTabButton(i + 1, $"{prefix}{(en ? "Task" : "Câu")} {i + 1}", t);
        }
    }

    private void AddTabButton(int tabIndex, string text, SurfaceTokens t)
    {
        bool active = tabIndex == _activeTab;
        var b = new Button
        {
            Text = text, AutoSize = true, Height = S(24), FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 8.5f, active ? FontStyle.Bold : FontStyle.Regular),
            BackColor = active ? t.Surface : Color.Transparent,
            ForeColor = active ? t.Accent : t.Muted,
            Padding = new Padding(6, 0, 6, 0), Margin = new Padding(2, 0, 2, 0)
        };
        b.FlatAppearance.BorderSize = active ? 1 : 0;
        b.FlatAppearance.BorderColor = active ? t.Accent : t.Border;
        b.Click += (_, _) => { _activeTab = tabIndex; _hintOpen = false; MarkCurrentTaskViewedIfActive(); BuildTabs(); RefreshContent(); SaveSessionProgress(); };
        _tabFlow.Controls.Add(b);
    }

    private void RefreshContent()
    {
        if (_exam == null || _exam.Projects.Count == 0) return;
        MarkCurrentTaskViewedIfActive();
        var proj = _exam.Projects[_projIdx];
        var prog = BuildCurrentProgressSummary();
        bool en = DesktopStrings.IsEnglish;
        _lblProject.Text = $"{(en ? "Project" : "Dự án")} {_projIdx + 1}/{_exam.Projects.Count} · {ExamProgressTracker.FormatHeaderProgressLabel(prog, en, includeWholeExam: false)}";
        if (_btnSummaryBar != null)
            _btnSummaryBar.Text = en ? $"Summary ({prog.CompletedTasks}/{prog.TotalTasks})" : $"Tổng quan ({prog.CompletedTasks}/{prog.TotalTasks})";
        _lblBodyText.Font = new Font("Segoe UI", _contentFontPt);

        if (_activeTab == 0)
        {
            var projTitle = proj.Title;
            var projOverview = proj.Overview;
            if (DesktopStrings.IsEnglish && proj.I18n != null && proj.I18n.TryGetValue("en", out var pEn))
            {
                if (!string.IsNullOrWhiteSpace(pEn.Title)) projTitle = pEn.Title!;
                if (!string.IsNullOrWhiteSpace(pEn.Overview)) projOverview = pEn.Overview!;
            }
            _lblObjective.Text = DesktopStrings.IsEnglish ? $"Overview · {proj.Tasks.Count} tasks" : $"Giới thiệu dự án · {proj.Tasks.Count} câu";
            _lblBodyText.Text = $"{projTitle}\n{(string.IsNullOrWhiteSpace(projOverview) ? DesktopStrings.T("Hoàn thành các yêu cầu trong từng câu của dự án này.", "Complete all tasks in this project.") : projOverview)}";
            _btnOpenProjectFolderInline.Visible = true;
            _hintPanel.Visible = false;
            _btnFlag.Enabled = false;
            _btnDone.Enabled = false;
            _btnCheck.Enabled = false;
        }
        else
        {
            _btnOpenProjectFolderInline.Visible = false;
            int idx = Math.Clamp(_activeTab - 1, 0, proj.Tasks.Count - 1);
            var task = proj.Tasks[idx];
            var key = ExamProgressTracker.MakeTaskKey(proj, _projIdx, task, idx);
            var taskPrompt = task.Text;
            var taskHints = task.Hints;
            bool missingEn = false;
            if (DesktopStrings.IsEnglish)
            {
                if (task.I18n != null && task.I18n.TryGetValue("en", out var tEn) && !string.IsNullOrWhiteSpace(tEn.Text))
                {
                    taskPrompt = tEn.Text!;
                    if (tEn.Hints is { Count: > 0 }) taskHints = tEn.Hints;
                }
                else missingEn = true;
            }
            var (chipTxt, chipTip) = ObjectiveBadgeHelper.FormatChip(task.Objective, _appKind, DesktopStrings.IsEnglish);
            _lblObjective.Text = chipTxt;
            _tip.SetToolTip(_lblObjective, chipTip);

            var prefix = DesktopStrings.IsEnglish ? $"**Task {idx + 1}:** " : $"**Câu {idx + 1}:** ";
            var langNote = missingEn ? " _(chưa có bản tiếng Anh)_" : "";
            var tok = SubjectTheme.GetTokens(_appKind, _isDark);
            var codeBg = _isDark ? Color.FromArgb(0x2B, 0x35, 0x45) : Color.FromArgb(0xEE, 0xF2, 0xF7);
            var codeFg = _isDark ? Color.FromArgb(0x93, 0xC5, 0xFD) : Color.FromArgb(0x0F, 0x4C, 0x81);
            MarkdownTextRenderer.ApplyToRichTextBox(_lblBodyText, prefix + taskPrompt + langNote, _contentFontPt, tok.Text, tok.Surface, codeBg, codeFg);

            _btnFlag.Enabled = true;
            _btnDone.Enabled = true;
            _btnCheck.Enabled = _mode == "training";
            _btnFlag.Text = _flaggedTasks.Contains(key) ? DesktopStrings.T("⚑ Bỏ đánh dấu", "⚑ Unflag") : DesktopStrings.T("⚑ Đánh dấu xem lại", "⚑ Flag for review");
            _btnDone.Text = _doneTasks.Contains(key) ? DesktopStrings.T("✓ Bỏ hoàn thành", "✓ Unmark done") : DesktopStrings.T("✓ Đánh dấu hoàn thành", "✓ Mark complete");

            if (_mode == "training" && _hintOpen && !_dockBridge.IsActive)
            {
                _lblHintText.Text = taskHints is { Count: > 0 } ? DesktopStrings.T("Gợi ý: ", "Hint: ") + string.Join(" · ", taskHints) : DesktopStrings.T("Câu này chưa có gợi ý.", "No hint available for this task.");
                _hintPanel.Visible = true;
            }
            else
            {
                _hintPanel.Visible = false;
            }

            if (_lastResults.TryGetValue(key, out var lr))
            {
                var t = SubjectTheme.GetTokens(_appKind, _isDark);
                _lblInlineFeedback.Text = ObjectiveBadgeHelper.FormatTaskResultBadge(lr.Earned, lr.Max, lr.FullyCorrect, DesktopStrings.IsEnglish);
                _lblInlineFeedback.ForeColor = lr.FullyCorrect ? t.StatusOk : lr.Earned > 0 ? t.StatusWarn : t.StatusErr;
            }
            else _lblInlineFeedback.Text = "";
        }

        _btnPrev.Enabled = _activeTab > 0;
        _btnNext.Enabled = _activeTab < proj.Tasks.Count;
    }

    private void MoveTask(int delta)
    {
        if (_exam == null) return;
        TryAutoSnapshot("task_switch");
        int maxTab = _exam.Projects[_projIdx].Tasks.Count;
        _activeTab = Math.Clamp(_activeTab + delta, 0, maxTab);
        _hintOpen = false;
        MarkCurrentTaskViewedIfActive();
        BuildTabs();
        RefreshContent();
        SaveSessionProgress();
    }

    private void ToggleFlag()
    {
        if (_exam == null || _activeTab == 0) return;
        var key = ExamProgressTracker.MakeTaskKey(_exam, _projIdx, _activeTab - 1);
        _viewedTasks.Add(key);
        if (!_flaggedTasks.Add(key)) _flaggedTasks.Remove(key);
        BuildTabs();
        RefreshContent();
        SaveSessionProgress();
    }

    private void ToggleDone()
    {
        if (_exam == null || _activeTab == 0) return;
        var key = ExamProgressTracker.MakeTaskKey(_exam, _projIdx, _activeTab - 1);
        _viewedTasks.Add(key);
        if (!_doneTasks.Add(key)) _doneTasks.Remove(key);
        BuildTabs();
        RefreshContent();
        SaveSessionProgress();
    }

    private void ShowSolutionDialog()
    {
        if (_exam == null || _activeTab == 0) return;
        var task = _exam.Projects[_projIdx].Tasks[_activeTab - 1];
        MessageBox.Show(this, string.IsNullOrWhiteSpace(task.Solution) ? "Chưa có hướng dẫn chi tiết." : task.Solution, "Cách làm (Training Mode)", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void OpenProjectInOffice(int index, bool resetStarter)
    {
        if (_exam == null || index < 0 || index >= _exam.Projects.Count) return;
        var proj = _exam.Projects[index];
        var ext = _appKind == "word" ? ".docx" : _appKind == "powerpoint" ? ".pptx" : ".xlsx";
        var dest = Path.Combine(_workRoot, $"{proj.Id}{ext}");
        if (resetStarter || !File.Exists(dest))
        {
            try
            {
                if (proj.Workbook != null && _appKind == "excel") WorkbookBuilder.Build(proj.Workbook, dest, proj.Files);
                else if (!string.IsNullOrWhiteSpace(proj.Template))
                {
                    var srcTpl = Path.Combine(_examBaseDir, proj.Template);
                    if (File.Exists(srcTpl))
                        File.WriteAllBytes(dest, File.ReadAllBytes(srcTpl));
                }
            }
            catch (IOException)
            {
                // File is currently locked by Word/Excel/PowerPoint: write to a fresh unique copy instead of crashing!
                dest = Path.Combine(_workRoot, $"{proj.Id}_{DateTime.UtcNow.Ticks % 100000}{ext}");
                try
                {
                    if (proj.Workbook != null && _appKind == "excel") WorkbookBuilder.Build(proj.Workbook, dest, proj.Files);
                    else if (!string.IsNullOrWhiteSpace(proj.Template))
                    {
                        var srcTpl = Path.Combine(_examBaseDir, proj.Template);
                        if (File.Exists(srcTpl))
                            File.WriteAllBytes(dest, File.ReadAllBytes(srcTpl));
                    }
                }
                catch { }
            }
            catch { }
        }
        _hashCache.Clear();
        _projectWorkFiles[proj.Id] = dest;
        try
        {
            if (!SuppressOfficeLaunchForSelfTest && OfficeComHost.IsOfficeInstalled(_appKind))
            {
                _officeLostNotified = false;
                var (_, _, cleanWa, _, _) = AppBarHelper.ComputeTargetBottomRect(Handle, _expandedHeight, _collapsed);
                _office.OpenDocumentBottomDocked(_appKind, dest, _simViewport, Height, cleanWa.ToRectangle(), $"{_activeAttemptId}:{proj.Id}");
            }
        }
        catch { }
    }

    internal void SetTestSessionContext(string userId, int remainingSec)
    {
        _auth.UserId = userId;
        _remainingSec = remainingSec;
    }

    internal void SetTestAuthForTest(SavedAuthSession auth) => _auth = auth;

    internal Task TriggerFinalSubmitForTestAsync() => ShowFinalReport1000CoreAsync();

    internal bool IsWebDockReadyForTest => _dockBridge.IsReady;

    internal Task<string> ExecWebDockScriptForTestAsync(string js) => _dockBridge.ExecuteScriptForTestAsync(js);

    internal Task CaptureWebDockPreviewForTestAsync(string outputPath) => _dockBridge.CapturePreviewForTestAsync(outputPath);

    internal void ReopenDockFromHiddenForTest() => ReopenDockFromHidden();

    internal void SubmitCurrentProjectHeadlessForTest()
    {
        if (_exam == null) return;
        var proj = _exam.Projects[_projIdx];
        if (!CaptureProjectFinalSnapshot(proj, interactiveOnError: false)) return;
        SaveSessionProgress();
        if (_projIdx + 1 < _exam.Projects.Count)
        {
            _projIdx++;
            _activeTab = 1;
            _hintOpen = false;
            BuildTabs();
            OpenProjectInOffice(_projIdx, resetStarter: true);
            RefreshContent();
            TryAutoSnapshot("project_switch");
        }
    }

    internal void TriggerAutoSnapshotForTest() => TryAutoSnapshot("timer");

    internal FinalExamEvaluation EvaluateAllForTest() =>
        ExamGradingWorkflow.EvaluateAllProjects(
            _exam!, _appKind, _mode, _activeAttemptId, _elapsedSec,
            _submittedProjectSnapshots, _projectWorkFiles, _flaggedTasks, _doneTasks);

    private void ResetCurrentProject()
    {
        if (_exam == null) return;
        if (MessageBox.Show(this, "Khôi phục file của project hiện tại về trạng thái ban đầu?", "Làm lại project", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        OpenProjectInOffice(_projIdx, resetStarter: true);
    }

    private void AdvanceToNextProjectInteractive()
    {
        if (_exam == null || _exam.Projects.Count == 0) return;
        if (_projIdx + 1 >= _exam.Projects.Count)
        {
            FinishWholeExamInteractive();
            return;
        }
        var curProj = _exam.Projects[_projIdx];
        if (!CaptureProjectFinalSnapshot(curProj, interactiveOnError: true))
            return;
        NavigateToProjectAndTask(_projIdx + 1, 0);
    }

    private void FinishWholeExamInteractive()
    {
        if (_exam == null || _exam.Projects.Count == 0) return;
        bool en = DesktopStrings.IsEnglish;
        var summary = BuildCurrentProgressSummary();
        var msg = ExamProgressTracker.BuildFinishConfirmationMessage(summary, _mode == "assignment", en);
        var defBtn = summary.IncompleteTasks > 0 ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1;
        var icon = summary.IncompleteTasks > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Question;
        if (MessageBox.Show(
                this,
                msg,
                en ? "Confirm Finish Exam" : "Xác nhận kết thúc bài",
                MessageBoxButtons.YesNo,
                icon,
                defBtn) != DialogResult.Yes)
        {
            return;
        }

        var curProj = _exam.Projects[_projIdx];
        if (!CaptureProjectFinalSnapshot(curProj, interactiveOnError: true))
            return;
        SaveSessionProgress(includeWorkBackup: true);
        _clock.Stop();
        ShowFinalReport1000();
    }

    private void SubmitProject()
    {
        if (_exam == null) return;
        var proj = _exam.Projects[_projIdx];
        int done = proj.Tasks.Count(t => _doneTasks.Contains($"{proj.Id}:{t.Id}"));
        int flagged = proj.Tasks.Count(t => _flaggedTasks.Contains($"{proj.Id}:{t.Id}"));
        int untouched = proj.Tasks.Count - done;
        string msg = $"Dự án {_projIdx + 1}/{_exam.Projects.Count} ({proj.Title}):\n• Đã đánh dấu hoàn thành: {done}/{proj.Tasks.Count}\n• Chưa hoàn thành: {untouched}\n• Đánh dấu xem lại: {flagged}\n\nXác nhận nộp project này?";
        if (MessageBox.Show(this, msg, "Nộp project", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

        // Snapshot current project file before moving on (never silently drop live Office edits!)
        if (!CaptureProjectFinalSnapshot(proj, interactiveOnError: true))
            return;
        SaveSessionProgress();

        if (_projIdx + 1 < _exam.Projects.Count)
        {
            _projIdx++;
            _activeTab = 1;
            _hintOpen = false;
            BuildTabs();
            OpenProjectInOffice(_projIdx, resetStarter: true);
            RefreshContent();
            TryAutoSnapshot("project_switch");
        }
        else
        {
            _clock.Stop();
            ShowFinalReport1000();
        }
    }

    internal static bool ClearRecoveryIfSafe(AutoSnapshotManager mgr, string recoveryKey, string? activeAttemptId, ApiResponse? syncResp)
    {
        bool canClear = string.IsNullOrWhiteSpace(activeAttemptId)
            || (syncResp != null && (syncResp.Ok || ApiClient.IsDurablyQueued(syncResp.IdempotencyKey)));
        if (!canClear)
            return false;
        mgr.ClearSession(recoveryKey);
        return true;
    }

    private string CurrentRecoveryKey() =>
        !string.IsNullOrWhiteSpace(_activeAttemptId) ? _activeAttemptId : (_exam?.Id ?? "session");

    private bool CaptureProjectFinalSnapshot(ProjectDef proj, bool interactiveOnError)
    {
        if (!_projectWorkFiles.TryGetValue(proj.Id, out var workFile)) return true;
        var ext = Path.GetExtension(workFile);
        var finalSnap = Path.Combine(_workRoot, $"submitted_{proj.Id}{ext}");
        try
        {
            if (_office.IsOpen) _office.SaveSnapshot(finalSnap);
            else if (File.Exists(workFile)) File.Copy(workFile, finalSnap, true);
            _submittedProjectSnapshots[proj.Id] = finalSnap;
            var persisted = _snapshotMgr.SaveSubmittedProject(CurrentRecoveryKey(), proj.Id, finalSnap);
            if (persisted != null) _persistedSubmittedProjects[proj.Id] = persisted;
            return true;
        }
        catch (Exception ex)
        {
            if (!interactiveOnError)
            {
                try
                {
                    if (File.Exists(workFile))
                    {
                        File.Copy(workFile, finalSnap, true);
                        _submittedProjectSnapshots[proj.Id] = finalSnap;
                        var persisted = _snapshotMgr.SaveSubmittedProject(CurrentRecoveryKey(), proj.Id, finalSnap);
                        if (persisted != null) _persistedSubmittedProjects[proj.Id] = persisted;
                    }
                }
                catch { }
                return true;
            }
            var friendly = FriendlyComErrorMapper.ToVietnamese(ex);
            var retry = MessageBox.Show(
                this,
                $"Không thể chụp bài làm trực tiếp từ Office ({friendly}).\n\nHãy nhấn Enter/Esc trong Office để thoát ô đang sửa rồi bấm Retry (Thử lại), hoặc Cancel để quay lại bài làm.",
                "Chưa chụp được bài làm",
                MessageBoxButtons.RetryCancel,
                MessageBoxIcon.Warning);
            if (retry == DialogResult.Retry)
                return CaptureProjectFinalSnapshot(proj, interactiveOnError: true);
            return false;
        }
    }

    private void TryAutoSnapshot(string reason)
    {
        if (_exam == null || _projIdx < 0 || _projIdx >= _exam.Projects.Count) return;
        var proj = _exam.Projects[_projIdx];
        if (!_projectWorkFiles.TryGetValue(proj.Id, out var workFile)) return;
        var manifest = new RecoveryManifest
        {
            UserId = _auth.UserId,
            AttemptId = _activeAttemptId,
            ExamId = _exam.Id,
            ExamTitle = _exam.Title,
            ExamPath = _currentExamPath,
            PackageCacheFileName = _cachedPackageFileName,
            AppKind = _appKind,
            Mode = _mode,
            ProjectId = proj.Id,
            ProjectIndex = _projIdx,
            ActiveTab = _activeTab,
            ElapsedSeconds = _elapsedSec,
            RemainingSeconds = _remainingSec,
            ViewedTasks = _viewedTasks.ToArray(),
            FlaggedTasks = _flaggedTasks.ToArray(),
            DoneTasks = _doneTasks.ToArray(),
            SkippedTasks = _skippedTasks.ToArray(),
            SubmittedProjects = new Dictionary<string, SubmittedProjectSnapshot>(_persistedSubmittedProjects),
            RecoveryCount = _recoveryCount,
            RecoveredAfterCrash = _recoveredAfterCrash
        };
        var res = _snapshotMgr.SaveAtomicSnapshot(
            CurrentRecoveryKey(),
            workFile,
            manifest,
            customWriter: _office.IsOpen ? (tmpPath => _office.SaveSnapshot(tmpPath)) : null);
        if (!res.Ok && !string.IsNullOrWhiteSpace(res.ErrorMessage) && reason == "timer")
        {
            _lblInlineFeedback.Text = $"⚠ {res.ErrorMessage}";
            _lblInlineFeedback.ForeColor = SubjectTheme.GetTokens(_appKind, _isDark).StatusWarn;
        }
    }

    public void RestoreFromRecovery(RecoveryManifest m, string recoveredDocPath)
    {
        var pkgPath = _snapshotMgr.TryResolvePackagePath(m);
        if (!string.IsNullOrWhiteSpace(pkgPath) && File.Exists(pkgPath))
        {
            var pkg = MosPackageLoader.Load(pkgPath, m.Mode);
            LoadExamPackage(pkg with { AttemptId = m.AttemptId, Mode = m.Mode }, m.ElapsedSeconds, openInitialProject: false);
        }
        if (_exam == null) return;

        _activeAttemptId = m.AttemptId;
        _mode = m.Mode == "testing" ? "testing" : m.Mode == "assignment" ? "assignment" : "training";
        _lblMode.Text = _mode == "testing" ? "Testing" : _mode == "assignment" ? "Bài tập" : "Training";
        bool isTraining = _mode == "training";
        _btnCheck.Visible = isTraining;
        _btnHint.Visible = isTraining;
        _btnSolution.Visible = isTraining;

        _projIdx = Math.Clamp(m.ProjectIndex, 0, Math.Max(0, _exam.Projects.Count - 1));
        _activeTab = Math.Max(0, m.ActiveTab);
        _elapsedSec = Math.Max(0, m.ElapsedSeconds);
        // CRITICAL (Prompt 6 / Blocker #3): Never reset Testing countdown clock on crash recovery; keep 0 if RemainingSeconds == 0!
        if (_mode == "testing" && m.RemainingSeconds >= 0)
        {
            _remainingSec = m.RemainingSeconds;
            _lblClock.Text = $"{_remainingSec / 60:00}:{_remainingSec % 60:00}";
        }
        _recoveredAfterCrash = true;
        _recoveryCount = m.RecoveryCount + 1;

        _flaggedTasks.Clear();
        foreach (var f in ExamProgressTracker.NormalizeKeys(_exam, m.FlaggedTasks)) _flaggedTasks.Add(f);
        _doneTasks.Clear();
        foreach (var d in ExamProgressTracker.NormalizeKeys(_exam, m.DoneTasks)) _doneTasks.Add(d);
        _skippedTasks.Clear();
        if (m.SkippedTasks != null)
            foreach (var s in ExamProgressTracker.NormalizeKeys(_exam, m.SkippedTasks)) _skippedTasks.Add(s);
        _viewedTasks.Clear();
        foreach (var v in ExamProgressTracker.InferViewedKeys(
                     _exam, m.ViewedTasks, _doneTasks, _flaggedTasks, null, _projIdx, _activeTab > 0 ? _activeTab - 1 : -1))
        {
            _viewedTasks.Add(v);
        }

        // Restore all previously submitted projects (1..k-1) with SHA-256 integrity verification
        _persistedSubmittedProjects.Clear();
        if (m.SubmittedProjects != null)
            foreach (var kv in m.SubmittedProjects) _persistedSubmittedProjects[kv.Key] = kv.Value;
        foreach (var kv in _snapshotMgr.RestoreSubmittedProjects(m, _workRoot))
            _submittedProjectSnapshots[kv.Key] = kv.Value;

        // Materialize & open the exact active project (_projIdx, even when _projIdx >= 1) directly from recoveredDocPath
        var proj = _exam.Projects[_projIdx];
        var ext = Path.GetExtension(recoveredDocPath);
        if (string.IsNullOrWhiteSpace(ext))
            ext = _appKind == "word" ? ".docx" : _appKind == "powerpoint" ? ".pptx" : ".xlsx";
        var targetWork = Path.Combine(_workRoot, $"{proj.Id}{ext}");
        if (File.Exists(recoveredDocPath))
        {
            try
            {
                _office.CloseDocument();
                File.Copy(recoveredDocPath, targetWork, overwrite: true);
                _projectWorkFiles[proj.Id] = targetWork;
            }
            catch { }
        }
        OpenProjectInOffice(_projIdx, resetStarter: false);

        BuildTabs();
        RefreshContent();
        _lblInlineFeedback.Text = $"✓ Đã khôi phục bài sau sự cố (lần {_recoveryCount})";
        PushDockStateToWebView();
    }

    private void SetSubmitButtonEnabledSafe(bool enabled)
    {
        if (_closingOrDisposed || IsDisposed || Disposing || _btnSubmitProject == null || _btnSubmitProject.IsDisposed)
            return;
        if (IsHandleCreated && InvokeRequired)
        {
            try { BeginInvoke(() => { if (!_closingOrDisposed && !IsDisposed && !_btnSubmitProject.IsDisposed) _btnSubmitProject.Enabled = enabled; }); }
            catch { }
            return;
        }
        _btnSubmitProject.Enabled = enabled;
    }

    private void SetInlineFeedbackSafe(string text)
    {
        if (_closingOrDisposed || IsDisposed || Disposing || _lblInlineFeedback == null || _lblInlineFeedback.IsDisposed)
            return;
        if (IsHandleCreated && InvokeRequired)
        {
            try { BeginInvoke(() => { if (!_closingOrDisposed && !IsDisposed && !_lblInlineFeedback.IsDisposed) _lblInlineFeedback.Text = text; }); }
            catch { }
            return;
        }
        _lblInlineFeedback.Text = text;
    }

    private async void ShowFinalReport1000() => await ShowFinalReport1000CoreAsync();

    private async Task ShowFinalReport1000CoreAsync()
    {
        if (_exam == null || _examSubmitted) return;
        if (Interlocked.CompareExchange(ref _finalSubmitInFlight, 1, 0) != 0)
            return;

        using var localCts = new CancellationTokenSource();
        _submitCts = localCts;
        SetSubmitButtonEnabledSafe(false);
        PushDockStateToWebView();

        try
        {
            BeforeFinalEvalFaultForTest?.Invoke();
            var eval = ExamGradingWorkflow.EvaluateAllProjects(
                _exam, _appKind, _mode, _activeAttemptId, _elapsedSec,
                _submittedProjectSnapshots, _projectWorkFiles, _flaggedTasks, _doneTasks);

            // Lock exam IMMEDIATELY after grading succeeds: stop clock/auto-save, clear saved-session, record submitted ID
            _examSubmitted = true;
            if (IsHandleCreated && InvokeRequired)
                Invoke(() => { _clock.Stop(); _dockDebounce.Stop(); });
            else
            {
                _clock.Stop();
                _dockDebounce.Stop();
            }
            ExamSessionController.ClearSavedSession(_sessionPath);
            RecordSubmittedAttemptMarker(_activeAttemptId, _currentExamPath);

            string syncNote = "Đã lưu kết quả trên máy (chế độ cục bộ).";
            string webReportUrl = "";
            ApiResponse? syncResp = null;
            if (!string.IsNullOrWhiteSpace(_activeAttemptId))
            {
                try
                {
                    syncResp = await SecureAuthStore.SyncResultDetailedAsync(
                        _auth,
                        _activeAttemptId,
                        new
                        {
                            score1000 = eval.Score1000,
                            earnedPoints = eval.Earned,
                            maxPoints = eval.Max,
                            elapsedSeconds = _elapsedSec,
                            recoveredAfterCrash = _recoveredAfterCrash,
                            recoveryCount = _recoveryCount,
                            tasks = eval.TaskPayload
                        },
                        examTitle: _exam.Title,
                        score1000: eval.Score1000,
                        clientOverride: ApiClientOverrideForTest,
                        ct: localCts.Token).ConfigureAwait(false);
                    if (syncResp.Ok)
                    {
                        syncNote = "✓ Đã gửi kết quả lên LMS.";
                        webReportUrl = $"{AppBrand.ResolveWebBaseUrl()}/ket-qua/{Uri.EscapeDataString(_activeAttemptId)}";
                    }
                    else if (syncResp.QueuedOffline)
                    {
                        syncNote = syncResp.StatusCode == 401
                            ? "🔑 Cần đăng nhập lại — bài đã lưu an toàn trong hàng đợi, sẽ xác minh chủ tài khoản trên Trang chủ."
                            : (syncResp.StatusCode >= 400 && syncResp.StatusCode < 500 && syncResp.StatusCode != 408 && syncResp.StatusCode != 429)
                                ? $"⚠ Cần xử lý ({syncResp.Error ?? $"HTTP {syncResp.StatusCode}"}) — bài đã được giữ trong hàng đợi."
                                : "⏳ Chờ gửi — đã lưu an toàn vào hàng đợi trên máy, sẽ tự đồng bộ khi có mạng.";
                    }
                    else
                    {
                        syncNote = $"⚠ Lỗi đồng bộ ({syncResp.Error ?? "không rõ"}) — bản khôi phục vẫn được giữ an toàn.";
                    }
                }
                catch (Exception ex)
                {
                    Program.LogCrash("SyncResultOnSubmit", ex);
                    syncNote = $"⚠ Lỗi đồng bộ ({ex.Message}) — bản khôi phục vẫn được giữ an toàn.";
                }
            }

            // Persist local history.jsonl into unified AppBrand.DataDir so CertiLabWebHomeForm always sees it
            var histPath = Path.Combine(AppBrand.DataDir, "history.jsonl");
            ExamGradingWorkflow.AppendLocalHistory(histPath, _appKind, _exam, _mode, eval.Score1000, eval.Passed, _elapsedSec);
            ClearRecoveryIfSafe(_snapshotMgr, CurrentRecoveryKey(), _activeAttemptId, syncResp);

            // Assignment mode: export submission .zip (snapshot + result.json); errors MUST NOT unlock the submitted exam!
            if (_mode == "assignment")
            {
                try
                {
                    ExamGradingWorkflow.ExportAssignmentZip(_appKind, _exam, eval.Score1000, eval.Passed, _elapsedSec, eval.TaskPayload, _submittedProjectSnapshots);
                }
                catch (Exception expEx)
                {
                    Program.LogCrash("ExportAssignmentZip", expEx);
                    syncNote += $" | ⚠ Xuất file nộp lỗi: {expEx.Message}";
                }
            }

            eval.ReportData.SyncNote = syncNote;
            eval.ReportData.WebReportUrl = webReportUrl;

            // Never attempt to show a modal dialog owned by a closing/disposed form (prevents ObjectDisposedException)
            if (_closingOrDisposed || IsDisposed || Disposing)
                return;

            // Hide dock & restore pill immediately so ONLY the report is on screen
            void HideDockForReport()
            {
                if (_closingOrDisposed || IsDisposed || Disposing) return;
                try { _restorePill?.Hide(); } catch { }
                try { _appBar.Unregister(); } catch { }
                try { Hide(); } catch { }
            }
            if (IsHandleCreated && InvokeRequired)
                Invoke(HideDockForReport);
            else
                HideDockForReport();

            string? reportAction = null;
            OnReportDialogAttemptedForTest?.Invoke();
            if (!SuppressReportDialogForSelfTest)
            {
                void ShowReportDialogOnUi()
                {
                    if (_closingOrDisposed || IsDisposed || Disposing) return;
                    try
                    {
                        using var webDlg = new CertiLabWebReportForm(eval.ReportData, _isDark);
                        if (webDlg.ShowDialog() == DialogResult.OK)
                            reportAction = webDlg.RequestedAction;
                    }
                    catch (Exception repEx)
                    {
                        Program.LogCrash("ShowWebReport", repEx);
                        if (_closingOrDisposed || IsDisposed || Disposing) return;
                        using var dlg = new AttemptReportForm(eval.ReportData, _isDark);
                        if (dlg.ShowDialog() == DialogResult.OK)
                            reportAction = dlg.RequestedAction;
                    }
                }
                if (IsHandleCreated && InvokeRequired)
                    Invoke(ShowReportDialogOnUi);
                else
                    ShowReportDialogOnUi();
            }

            if (_closingOrDisposed || IsDisposed || Disposing)
                return;

            if (reportAction == "retry-all")
            {
                // Explicitly start a NEW attempt if user clicks "Làm lại"
                _examSubmitted = false;
                void ReloadNewAttempt()
                {
                    if (_closingOrDisposed || IsDisposed || Disposing) return;
                    Show();
                    if (!string.IsNullOrWhiteSpace(_currentExamPath) && File.Exists(_currentExamPath))
                        LoadExam(_currentExamPath);
                }
                if (IsHandleCreated && InvokeRequired) Invoke(ReloadNewAttempt);
                else ReloadNewAttempt();
            }
            else
            {
                // Closing report by ANY button (X, Esc, Đóng) MUST return to Home!
                ReturnToHomeRequested = true;
                if (IsHandleCreated && InvokeRequired) BeginInvoke(Close);
                else Close();
            }
        }
        catch (Exception ex)
        {
            Program.LogCrash("ShowFinalReport1000CoreAsync", ex);
            SetInlineFeedbackSafe($"⚠ Lỗi khi nộp bài: {ex.Message} — hãy thử bấm Nộp bài lại.");
        }
        finally
        {
            if (ReferenceEquals(_submitCts, localCts))
                _submitCts = null;
            Interlocked.Exchange(ref _finalSubmitInFlight, 0);
            if (!_examSubmitted)
                SetSubmitButtonEnabledSafe(true);
            PushDockStateToWebView();
        }
    }

    private static string SubmittedMarkersPath => Path.Combine(AppBrand.DataDir, "submitted-sessions.json");

    internal static void RecordSubmittedAttemptMarker(string attemptId, string examPath)
    {
        try
        {
            var list = LoadSubmittedAttemptMarkers();
            if (!string.IsNullOrWhiteSpace(attemptId))
                list.Add($"att:{attemptId.Trim()}");
            if (!string.IsNullOrWhiteSpace(examPath))
                list.Add($"path:{Path.GetFullPath(examPath)}|{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}");
            Directory.CreateDirectory(AppBrand.DataDir);
            File.WriteAllText(SubmittedMarkersPath, JsonSerializer.Serialize(list.ToList()));
        }
        catch { }
    }

    internal static HashSet<string> LoadSubmittedAttemptMarkers()
    {
        try
        {
            if (!File.Exists(SubmittedMarkersPath)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var arr = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(SubmittedMarkersPath));
            return new HashSet<string>(arr ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        }
        catch { return new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
    }

    private void GradeCurrentTask()
    {
        if (_examSubmitted || _exam == null || _activeTab == 0) return;
        var proj = _exam.Projects[_projIdx];
        var task = proj.Tasks[_activeTab - 1];
        var tokens = SubjectTheme.GetTokens(_appKind, _isDark);
        _lblInlineFeedback.Text = "Đang chấm...";
        _lblInlineFeedback.ForeColor = tokens.Muted;
        _lblInlineFeedback.Refresh();

        var outcome = ExamGradingWorkflow.GradeSingleTask(_office, _hashCache, _workRoot, _appKind, proj, task, _projectWorkFiles[proj.Id]);
        if (!outcome.Ok || outcome.Result == null)
        {
            _lblInlineFeedback.Text = outcome.ErrorMessage ?? "Lỗi chấm bài.";
            _lblInlineFeedback.ForeColor = tokens.StatusErr;
            return;
        }

        var res = outcome.Result;
        if (outcome.FromCache)
        {
            _lblInlineFeedback.Text = ObjectiveBadgeHelper.FormatTaskResultBadge(res.Earned, res.Max, res.FullyCorrect, DesktopStrings.IsEnglish)
                + (DesktopStrings.IsEnglish ? " · No changes since last check" : " · Chưa có thay đổi từ lần chấm trước");
            _lblInlineFeedback.ForeColor = res.FullyCorrect ? tokens.StatusOk : res.Earned > 0 ? tokens.StatusWarn : tokens.StatusErr;
            return;
        }

        var hashKey = ExamProgressTracker.MakeTaskKey(proj, _projIdx, task, _activeTab - 1);
        _lastResults[hashKey] = res;
        // NOTE: "Đã xong" (_doneTasks) is strictly user-marked, NEVER auto-set from grading results.
        BuildTabs();
        RefreshContent();
        _lblInlineFeedback.Text = ObjectiveBadgeHelper.FormatTaskResultBadge(res.Earned, res.Max, res.FullyCorrect, DesktopStrings.IsEnglish, outcome.ElapsedMs);
        _lblInlineFeedback.ForeColor = res.FullyCorrect ? tokens.StatusOk : res.Earned > 0 ? tokens.StatusWarn : tokens.StatusErr;
    }

    private void OnClockTick()
    {
        if (_examSubmitted) return;
        _elapsedSec++;
        if (_mode == "testing")
        {
            if (_remainingSec > 0) _remainingSec--;
            _lblClock.Text = $"{_remainingSec / 60:00}:{_remainingSec % 60:00}";
            if (_remainingSec == 0)
            {
                _clock.Stop();
                if (_exam != null && _projIdx >= 0 && _projIdx < _exam.Projects.Count)
                    CaptureProjectFinalSnapshot(_exam.Projects[_projIdx], interactiveOnError: false);
                ShowFinalReport1000();
            }
        }
        else
        {
            _lblClock.Text = $"{_elapsedSec / 60:00}:{_elapsedSec % 60:00}";
        }

        if (_elapsedSec % 15 == 0) SaveSessionProgress();
        if (_elapsedSec % 45 == 0 && _exam != null && _office.IsOpen && _projIdx < _exam.Projects.Count)
        {
            TryAutoSnapshot("timer");
        }
        if (_autoGradeEnabled && _mode == "training" && _elapsedSec % 5 == 0 && _exam != null && _activeTab > 0 && _office.IsOpen)
        {
            GradeCurrentTask();
        }
        if (_elapsedSec % 4 == 0 && _exam != null && !_officeLostNotified && _office.IsOpen && !_office.IsAppResponsive())
        {
            _officeLostNotified = true;
            _lblInlineFeedback.Text = "⚠ Office đã đóng/không phản hồi — bấm Làm lại project để mở lại";
            _lblInlineFeedback.ForeColor = SubjectTheme.GetTokens(_appKind, _isDark).StatusWarn;
        }
    }
}
