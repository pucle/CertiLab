using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using ExamEngine;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MosPractice.Desktop;

/// <summary>
/// Màn hình chính CertiLab mới chạy bằng WebView2 (HTML/CSS/JS) nhúng trong app .NET 8.
/// C# giữ toàn bộ logic dữ liệu, catalog đề, xác thực và mở Office COM.
/// Nếu máy thiếu WebView2 Runtime, Program.cs tự fallback về DesktopHomeForm.
/// </summary>
public sealed class CertiLabWebHomeForm : Form
{
    public string? LaunchExamPath { get; private set; }
    public string LaunchApp { get; private set; } = "excel";
    public string LaunchMode { get; private set; } = "training";
    public string? LaunchUri { get; private set; }
    public LoadedExamPackage? LaunchPackage { get; private set; }
    public (RecoveryManifest Manifest, string DocumentPath)? LaunchRecovery { get; private set; }
    public bool LaunchDark { get; private set; }

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill };
    private readonly AutoSnapshotManager _snapshotMgr = new();
    private readonly string _serverUrl;
    private SavedAuthSession _auth;
    private bool _webReady;
    private bool _isDark;
    private bool _isSyncing;
    private string _syncBannerMsg = "";

    private static string HistoryPath => Path.Combine(AppBrand.DataDir, "history.jsonl");
    private static string SavedSessionPath => Path.Combine(AppBrand.DataDir, "saved-session.json");
    private static string UserExamsDir => Path.Combine(AppBrand.DataDir, "Exams");

    public CertiLabWebHomeForm(bool isDark = false)
    {
        _isDark = isDark;
        LaunchDark = isDark;
        _serverUrl = SecureAuthStore.ResolveDefaultServerUrl();
        _auth = SecureAuthStore.Load();

        Text = $"{AppBrand.Name} v{UpdateService.CurrentVersion} — {AppBrand.TaglineVi}";
        try { if (!string.IsNullOrEmpty(Environment.ProcessPath)) Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(960, 640);
        Size = new Size(1180, 740);
        BackColor = CertiLabTheme.BgLight;

        Controls.Add(_web);

        Shown += async (_, _) =>
        {
            ApiClient.Shared.WakeStatusChanged += OnWakeStatusChanged;
            ApiClient.Shared.PendingQueueChanged += OnPendingQueueChanged;
            await InitWebViewAsync();
        };
        FormClosed += (_, _) =>
        {
            ApiClient.Shared.WakeStatusChanged -= OnWakeStatusChanged;
            ApiClient.Shared.PendingQueueChanged -= OnPendingQueueChanged;
        };
    }

    private async Task InitWebViewAsync()
    {
        var userDataDir = Path.Combine(AppBrand.DataDir, "WebView2Cache");
        Directory.CreateDirectory(userDataDir);
        var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
        await _web.EnsureCoreWebView2Async(env);
        _web.CoreWebView2.Settings.AreDevToolsEnabled = false;
        _web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        _web.CoreWebView2.WebMessageReceived += OnWebMessage;

        var html = AppBrand.LoadUiHtml("index.html");
        _web.CoreWebView2.NavigateToString(html);
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
            var r = doc.RootElement;
            var action = r.TryGetProperty("action", out var a) ? (a.GetString() ?? "") : "";
            switch (action)
            {
                case "ready":
                    _webReady = true;
                    PushState();
                    break;
                case "startExam":
                    LaunchExamPath = r.TryGetProperty("path", out var ep) ? ep.GetString() : null;
                    LaunchApp = r.TryGetProperty("app", out var ap) ? SubjectTheme.NormalizeApp(ap.GetString()) : "excel";
                    LaunchMode = r.TryGetProperty("mode", out var mp) ? (mp.GetString() ?? "training") : "training";
                    LaunchDark = _isDark;
                    DialogResult = DialogResult.OK;
                    Close();
                    break;
                case "resumeExam":
                    if (TryLoadSavedSession(out var sp, out var sa, out var sm))
                    {
                        LaunchExamPath = sp;
                        LaunchApp = sa;
                        LaunchMode = sm;
                        LaunchDark = _isDark;
                        DialogResult = DialogResult.OK;
                        Close();
                    }
                    break;
                case "openLogin":
                    OpenLoginDialog();
                    break;
                case "openLibrary":
                    ImportExamFile();
                    PushState();
                    break;
                case "openResults":
                    OpenWebUrl("/ho-so");
                    break;
                case "openPin":
                    OpenWebUrl("/thi-dau");
                    break;
                case "openSettings":
                    using (var about = new AboutDiagnosticsDialog(_serverUrl, null, () => { }))
                        about.ShowDialog(this);
                    break;
                case "openHelp":
                    using (var g = new PerAppGuideDialog("excel"))
                        g.ShowDialog(this);
                    break;
                case "setTheme":
                    _isDark = r.TryGetProperty("dark", out var dk) && dk.GetBoolean();
                    LaunchDark = _isDark;
                    break;
                case "setLang":
                    DesktopStrings.IsEnglish = r.TryGetProperty("lang", out var lg) && lg.GetString() == "en";
                    break;
                case "useOffline":
                    ApiClient.Shared.OfflineMode = true;
                    SendJson(new { type = "wake", isOffline = true, isAwake = false });
                    break;
                case "retryWake":
                    ApiClient.Shared.OfflineMode = false;
                    ApiClient.Shared.WarmUpInBackground(_serverUrl);
                    break;
                case "syncNow":
                    _ = SyncPendingQueueAsync(forceNow: true);
                    break;
                case "claimUnclaimed":
                    _ = ClaimUnclaimedSyncQueueAsync();
                    break;
                case "recoverCrash":
                    var rec = _snapshotMgr.TryFindLatestValid(_auth.UserId);
                    if (rec.HasValue)
                    {
                        LaunchRecovery = rec.Value;
                        LaunchExamPath = null;
                        LaunchApp = rec.Value.Manifest.AppKind;
                        LaunchMode = rec.Value.Manifest.Mode;
                        LaunchDark = _isDark;
                        DialogResult = DialogResult.OK;
                        Close();
                    }
                    break;
            }
        }
        catch { }
    }

    private void OnPendingQueueChanged()
    {
        if (!_webReady || IsDisposed || !IsHandleCreated) return;
        BeginInvoke(PushState);
    }

    private async Task SyncPendingQueueAsync(bool forceNow)
    {
        if (_isSyncing || !_auth.IsSignedIn)
        {
            if (!_auth.IsSignedIn)
            {
                _syncBannerMsg = "Vui lòng đăng nhập để đồng bộ các bài đang chờ lên LMS.";
                PushState();
            }
            return;
        }
        _isSyncing = true;
        _syncBannerMsg = "Đang gửi bài chờ lên LMS...";
        PushState();
        try
        {
            var res = await ApiClient.Shared.FlushPendingPostsDetailedAsync(_auth.Token, _auth.UserId, forceNow: forceNow);
            if (res.Sent > 0 && res.Remaining == 0)
                _syncBannerMsg = $"✓ Đã đồng bộ thành công {res.Sent} bài lên LMS.";
            else if (res.Sent > 0)
                _syncBannerMsg = $"✓ Đã gửi {res.Sent} bài, còn {res.Remaining} bài chờ gửi.";
            else if (res.Failed > 0)
                _syncBannerMsg = $"⚠ Lỗi đồng bộ: {res.LastError ?? "Kiểm tra kết nối mạng"}";
            else
                _syncBannerMsg = "";
        }
        catch (Exception ex)
        {
            _syncBannerMsg = $"⚠ Lỗi đồng bộ: {ex.Message}";
        }
        finally
        {
            _isSyncing = false;
            if (!IsDisposed && IsHandleCreated) BeginInvoke(PushState);
        }
    }

    private void OnWakeStatusChanged(BackendWakeStatus st)
    {
        if (!_webReady || IsDisposed || !IsHandleCreated) return;
        BeginInvoke(() =>
        {
            SendJson(new
            {
                type = "wake",
                isAwake = st.IsAwake,
                isOffline = st.IsOffline,
                failed = st.Failed,
                message = st.Message
            });
            if (st.IsAwake && _auth.IsSignedIn && ApiClient.GetPendingItems(_auth.UserId).Count > 0)
                _ = SyncPendingQueueAsync(forceNow: false);
        });
    }

    private void SendJson(object obj)
    {
        if (!_webReady || _web.CoreWebView2 == null) return;
        var json = JsonSerializer.Serialize(obj);
        _web.CoreWebView2.ExecuteScriptAsync($"window.certilabReceive && window.certilabReceive({json});");
    }

    private async Task ClaimUnclaimedSyncQueueAsync()
    {
        if (_isSyncing || !_auth.IsSignedIn || string.IsNullOrWhiteSpace(_auth.UserId))
        {
            if (!_auth.IsSignedIn)
            {
                _syncBannerMsg = "Vui lòng đăng nhập lại để xác minh chủ tài khoản và gửi bài lên LMS.";
                PushState();
            }
            return;
        }
        _isSyncing = true;
        _syncBannerMsg = "Đang xác minh chủ tài khoản và đồng bộ bài nộp...";
        PushState();
        try
        {
            var res = await ApiClient.Shared.ClaimUnclaimedSyncResultsAsync(_auth.Token, _auth.UserId);
            if (res.Sent > 0)
                _syncBannerMsg = $"✓ Đã xác minh và đồng bộ thành công {res.Sent} bài lên LMS.";
            else if (res.Failed > 0)
                _syncBannerMsg = $"ℹ {res.LastError ?? "Không có bài nào thuộc tài khoản hiện tại."}";
            else
                _syncBannerMsg = "";
        }
        catch (Exception ex)
        {
            _syncBannerMsg = $"⚠ Lỗi xác minh đồng bộ: {ex.Message}";
        }
        finally
        {
            _isSyncing = false;
            if (!IsDisposed && IsHandleCreated) BeginInvoke(PushState);
        }
    }

    internal static (int Count, string Message) GetHomeUnclaimedSyncBanner(SavedAuthSession auth)
    {
        if (auth == null || !auth.IsSignedIn || string.IsNullOrWhiteSpace(auth.UserId))
            return (0, "");
        int count = ApiClient.GetUnclaimedSyncResultCount(auth.UserId);
        if (count <= 0)
            return (0, "");
        return (count, $"Có {count} bài nộp trước khi đăng nhập lại đang chờ xác minh chủ tài khoản để gửi lên LMS.");
    }

    private void PushState()
    {
        bool hasSaved = TryLoadSavedSession(out var savedPath, out var savedApp, out var savedMode);
        var pending = ApiClient.GetPendingItems(_auth.UserId).Select(p => new
        {
            id = p.Id,
            examTitle = string.IsNullOrWhiteSpace(p.ExamTitle) ? p.AttemptId : p.ExamTitle,
            score1000 = p.Score1000,
            status = _isSyncing && p.Status != "needs_attention" ? "syncing" : p.Status,
            retryCount = p.RetryCount,
            lastError = p.LastError,
            queuedAtUtc = p.QueuedAtUtc
        }).ToList();

        var unclaimed = GetHomeUnclaimedSyncBanner(_auth);

        var rec = _snapshotMgr.TryFindLatestValid(_auth.UserId);
        object? recoveryInfo = rec.HasValue
            ? new
            {
                examTitle = string.IsNullOrWhiteSpace(rec.Value.Manifest.ExamTitle) ? rec.Value.Manifest.ExamId : rec.Value.Manifest.ExamTitle,
                app = rec.Value.Manifest.AppKind,
                mode = rec.Value.Manifest.Mode,
                remainingSec = rec.Value.Manifest.RemainingSeconds,
                elapsedSec = rec.Value.Manifest.ElapsedSeconds,
                projIdx = rec.Value.Manifest.ProjectIndex + 1,
                savedAtUtc = rec.Value.Manifest.SavedAtUtc
            }
            : null;

        var payload = new
        {
            userName = _auth.IsSignedIn ? _auth.DisplayName : "Đăng nhập",
            userSignedIn = _auth.IsSignedIn,
            dark = _isDark,
            hasSavedSession = hasSaved,
            savedSessionLabel = hasSaved ? $"{Path.GetFileNameWithoutExtension(savedPath)} · {savedApp.ToUpperInvariant()} · {savedMode}" : "",
            isSyncing = _isSyncing,
            syncBannerMsg = _syncBannerMsg,
            unclaimedSyncCount = unclaimed.Count,
            unclaimedSyncMsg = unclaimed.Message,
            pendingSync = pending,
            recovery = recoveryInfo,
            exams = LoadCatalog(),
            history = LoadRecentHistory()
        };
        SendJson(new { type = "state", payload });
    }

    private void OpenLoginDialog()
    {
        var prevToken = _auth.Token;
        using var dlg = new LoginMyItemsDialog(_auth);
        if (dlg.ShowDialog(this) == DialogResult.OK && dlg.SelectedPackage != null)
        {
            LaunchPackage = dlg.SelectedPackage;
            LaunchApp = dlg.SelectedPackage.AppKind;
            LaunchMode = dlg.SelectedPackage.Mode;
            LaunchDark = _isDark;
            DialogResult = DialogResult.OK;
            Close();
            return;
        }
        _auth = SecureAuthStore.Load();
        PushState();
        if (_auth.IsSignedIn && !string.Equals(prevToken, _auth.Token, StringComparison.Ordinal)
            && ApiClient.GetPendingItems(_auth.UserId).Count > 0)
        {
            _ = SyncPendingQueueAsync(forceNow: true);
        }
    }

    private void ImportExamFile()
    {
        using var ofd = new OpenFileDialog
        {
            Title = "Nhập đề thi vào CertiLab",
            Filter = "Gói đề CertiLab (*.certilab;*.mospractice;*.expractice;*.json)|*.certilab;*.mospractice;*.expractice;*.json"
        };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            Directory.CreateDirectory(UserExamsDir);
            var dest = Path.Combine(UserExamsDir, Path.GetFileName(ofd.FileName));
            File.WriteAllBytes(dest, File.ReadAllBytes(ofd.FileName));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Lỗi nhập đề", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static bool TryLoadSavedSession(out string path, out string app, out string mode)
    {
        path = ""; app = "excel"; mode = "training";
        try
        {
            if (!File.Exists(SavedSessionPath)) return false;
            using var d = JsonDocument.Parse(File.ReadAllText(SavedSessionPath));
            var r = d.RootElement;
            path = r.TryGetProperty("examPath", out var p) ? (p.GetString() ?? "") : "";
            mode = r.TryGetProperty("mode", out var m) ? (m.GetString() ?? "training") : "training";
            app = path.Contains("mo110", StringComparison.OrdinalIgnoreCase) ? "word"
                : path.Contains("mo310", StringComparison.OrdinalIgnoreCase) ? "powerpoint" : "excel";
            return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        }
        catch { return false; }
    }

    private static List<object> LoadCatalog()
    {
        var list = new List<object>();
        var dirs = new List<string> { UserExamsDir };
        foreach (var rel in new[] { Path.Combine("Exams", "Samples"), "Samples", "Exams" })
        {
            var d = Path.Combine(AppContext.BaseDirectory, rel);
            if (Directory.Exists(d)) dirs.Add(d);
        }
        var probe = AppContext.BaseDirectory;
        for (int i = 0; i < 6; i++)
        {
            var p = Directory.GetParent(probe);
            if (p == null) break;
            probe = p.FullName;
            var s1 = Path.Combine(probe, "AddIn", "Exams", "Samples");
            if (Directory.Exists(s1)) dirs.Add(s1);
            var s2 = Path.Combine(probe, "AddIn", "Examples");
            if (Directory.Exists(s2)) dirs.Add(s2);
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            var files = Directory.EnumerateFiles(dir, "*.json")
                .Concat(Directory.EnumerateFiles(dir, "*.certilab"))
                .Concat(Directory.EnumerateFiles(dir, "*.mospractice"))
                .Concat(Directory.EnumerateFiles(dir, "*.expractice"));
            foreach (var f in files)
            {
                var full = Path.GetFullPath(f);
                if (!seen.Add(full)) continue;
                try
                {
                    string jsonText;
                    if (full.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                        jsonText = File.ReadAllText(full);
                    else
                    {
                        using var zip = ZipFile.OpenRead(full);
                        var entry = zip.GetEntry("exam.json") ?? zip.Entries.FirstOrDefault(x => x.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
                        if (entry == null) continue;
                        using var sr = new StreamReader(entry.Open());
                        jsonText = sr.ReadToEnd();
                    }
                    using var doc = JsonDocument.Parse(jsonText);
                    var r = doc.RootElement;
                    if (!r.TryGetProperty("projects", out var projs) || projs.ValueKind != JsonValueKind.Array) continue;
                    string app = r.TryGetProperty("app", out var a) ? SubjectTheme.NormalizeApp(a.GetString()) : "excel";
                    string title = r.TryGetProperty("title", out var t) ? (t.GetString() ?? Path.GetFileNameWithoutExtension(full)) : Path.GetFileNameWithoutExtension(full);
                    int dur = r.TryGetProperty("durationMinutes", out var dm) && dm.ValueKind == JsonValueKind.Number
                        ? dm.GetInt32()
                        : (r.TryGetProperty("timeLimitMinutes", out var tl) && tl.ValueKind == JsonValueKind.Number ? tl.GetInt32() : 50);
                    int tasks = 0;
                    foreach (var pr in projs.EnumerateArray())
                        if (pr.TryGetProperty("tasks", out var ts) && ts.ValueKind == JsonValueKind.Array)
                            tasks += ts.GetArrayLength();
                    list.Add(new { path = full, app, title, projects = projs.GetArrayLength(), tasks, durationMinutes = dur });
                }
                catch { }
            }
        }
        return list;
    }

    internal static List<object> LoadRecentHistory()
    {
        var list = new List<object>();
        try
        {
            AppBrand.EnsureDataMigrated();
            if (!File.Exists(HistoryPath)) return list;
            foreach (var line in File.ReadAllLines(HistoryPath).Reverse())
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var d = JsonDocument.Parse(line);
                    var r = d.RootElement;
                    list.Add(new
                    {
                        at = r.TryGetProperty("at", out var a) ? (a.GetString() ?? "") : "",
                        app = r.TryGetProperty("app", out var ap) ? SubjectTheme.NormalizeApp(ap.GetString()) : "excel",
                        title = r.TryGetProperty("title", out var t) ? (t.GetString() ?? "") : "",
                        mode = r.TryGetProperty("mode", out var m) ? (m.GetString() ?? "training") : "training",
                        score1000 = r.TryGetProperty("score1000", out var sc) ? sc.GetInt32() : 0,
                        passed = r.TryGetProperty("passed", out var pa) && pa.GetBoolean()
                    });
                    if (list.Count >= 5) break;
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private void OpenWebUrl(string path)
    {
        var url = AppBrand.ResolveWebBaseUrl() + path;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, $"Không mở được {url}\n{ex.Message}", AppBrand.Name, MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }
}
