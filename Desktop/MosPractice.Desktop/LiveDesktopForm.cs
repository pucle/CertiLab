using System.Text.Json;
using ExamEngine;

namespace MosPractice.Desktop;

/// <summary>
/// Unified Practical Live Game window for Word, PowerPoint, and Excel inside the CertiLab Desktop app.
/// Mirrors the Excel Add-in Live Game experience:
/// - Join room by 6-digit PIN + Nickname (+ MSSV if Official Mode)
/// - Downloads room starter file (.docx / .pptx / .xlsx) & opens it above the bar via OfficeComHost
/// - Non-destructive live RAM snapshot (no Ctrl+S required) via OfficeComHost.SaveSnapshot
/// - Server grading with criteriaPassed / criteriaTotal, real-time WebSocket clock sync & leaderboard
/// </summary>
public sealed class LiveDesktopForm : Form
{
    private readonly OfficeComHost _office = new();
    private LiveWsBridge? _ws;
    private LiveRoomState? _state;
    private string _serverUrl;
    private string _roomId = "";
    private string _pin = "";
    private string _playerId = "";
    private string _playerToken = "";
    private string _docPath = "";
    private string _docApp = "";
    private string _lastSnapshotPath = "";
    private bool _en;
    private bool _busy;

    private readonly System.Windows.Forms.Timer _tickTimer = new() { Interval = 250 };

    // Join view controls
    private readonly Panel _pnlJoin = new() { Dock = DockStyle.Fill, Padding = new Padding(20) };
    private readonly TextBox _txtServer = new();
    private readonly TextBox _txtPin = new();
    private readonly TextBox _txtNick = new();
    private readonly TextBox _txtStudentName = new();
    private readonly TextBox _txtStudentCode = new();
    private readonly Label _lblJoinStatus = new() { AutoSize = false, Height = 36, ForeColor = Color.FromArgb(0xDC, 0x26, 0x26) };
    private readonly Button _btnJoin = new();

    // Active game view controls
    private readonly Panel _pnlGame = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Label _lblRoom = new() { AutoSize = true, Font = new Font("Segoe UI Semibold", 9.5f), ForeColor = Color.White };
    private readonly Label _lblStats = new() { AutoSize = true, Font = new Font("Segoe UI", 9f), ForeColor = Color.FromArgb(230, 240, 255) };
    private readonly Label _lblTimer = new() { AutoSize = true, Font = new Font("Segoe UI", 11f, FontStyle.Bold), ForeColor = Color.FromArgb(255, 235, 130) };
    private readonly Label _lblPrompt = new() { Dock = DockStyle.Fill, Font = new Font("Segoe UI", 10.5f), Padding = new Padding(12, 8, 12, 6), BackColor = Color.White };
    private readonly FlowLayoutPanel _pnlActions = new() { Dock = DockStyle.Bottom, Height = 48, Padding = new Padding(10, 6, 10, 6), BackColor = Color.FromArgb(0xF1, 0xF5, 0xF9), FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
    private readonly Label _lblFeedback = new() { Dock = DockStyle.Bottom, Height = 26, Padding = new Padding(12, 3, 12, 2), Font = new Font("Segoe UI Semibold", 9f), BackColor = Color.FromArgb(0xE2, 0xE8, 0xF0) };
    private readonly ListBox _lstBoard = new() { Dock = DockStyle.Right, Width = 230, Font = new Font("Segoe UI", 9f), BorderStyle = BorderStyle.FixedSingle };
    private readonly Button _btnSubmitPractical = new();
    private readonly Button _btnRetryPractical = new();
    private readonly Button _btnOpenDoc = new();
    private readonly Button _btnLang = new();
    private readonly Button _btnLeave = new();

    private readonly FlowLayoutPanel _pnlQuiz = new() { Dock = DockStyle.Bottom, Height = 44, Visible = false, Padding = new Padding(10, 4, 10, 4), BackColor = Color.FromArgb(0xF8, 0xFA, 0xFC) };
    private readonly TextBox _txtShortAnswer = new() { Width = 280, Visible = false };
    private readonly Button _btnSubmitQuiz = new() { Text = "Gửi đáp án", Width = 110, Height = 30, Visible = false };

    private static string LiveDir => Path.Combine(AppBrand.DataDir, "live");

    public LiveDesktopForm(string serverUrl = "")
    {
        _serverUrl = string.IsNullOrWhiteSpace(serverUrl)
            ? SecureAuthStore.ResolveDefaultServerUrl().TrimEnd('/')
            : serverUrl.TrimEnd('/');

        Text = $"{AppBrand.Name} — Thi đấu Thực hành (Word · Excel · PowerPoint)";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(760, 260);
        Size = new Size(920, 410);
        BackColor = Color.FromArgb(0xF8, 0xFA, 0xFC);
        Font = new Font("Segoe UI", 9.5f);
        try { if (!string.IsNullOrEmpty(Environment.ProcessPath)) Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath); } catch { }

        BuildJoinUi();
        BuildGameUi();

        Controls.Add(_pnlGame);
        Controls.Add(_pnlJoin);

        _tickTimer.Tick += (_, _) => UpdateTimerLabel();
        FormClosing += (_, _) => CleanupSession();
    }

    private void BuildJoinUi()
    {
        var title = new Label
        {
            Text = "🎮 Thi đấu Thực hành Live (Word · Excel · PowerPoint)",
            Font = new Font("Segoe UI", 13.5f, FontStyle.Bold),
            ForeColor = Color.FromArgb(0x0F, 0x17, 0x2A),
            Location = new Point(20, 14),
            AutoSize = true
        };
        var sub = new Label
        {
            Text = "Nhập mã PIN 6 số do giáo viên cấp. Tài liệu Word/PowerPoint/Excel sẽ tự tải về và mở ngay phía trên thanh thi đấu.",
            ForeColor = Color.FromArgb(0x47, 0x55, 0x69),
            Location = new Point(20, 44),
            AutoSize = true
        };

        int y = 80;
        Label MakeLbl(string t, int ly) => new() { Text = t, Location = new Point(20, ly + 4), Width = 160, Font = new Font("Segoe UI Semibold", 9.2f) };

        _txtServer.SetBounds(185, y, 500, 28);
        _txtServer.Text = _serverUrl;
        _pnlJoin.Controls.AddRange(new Control[] { title, sub, MakeLbl("Máy chủ API:", y), _txtServer });

        y += 38;
        _txtPin.SetBounds(185, y, 180, 32);
        _txtPin.Font = new Font("Consolas", 14f, FontStyle.Bold);
        _txtPin.MaxLength = 6;
        _txtPin.PlaceholderText = "123456";
        _pnlJoin.Controls.AddRange(new Control[] { MakeLbl("Mã PIN (6 số):", y), _txtPin });

        y += 42;
        _txtNick.SetBounds(185, y, 300, 28);
        var saved = SecureAuthStore.Load();
        _txtNick.Text = !string.IsNullOrWhiteSpace(saved.DisplayName) ? saved.DisplayName : "";
        _pnlJoin.Controls.AddRange(new Control[] { MakeLbl("Tên hiển thị:", y), _txtNick });

        y += 38;
        _txtStudentName.SetBounds(185, y, 250, 28);
        _txtStudentName.Text = saved.DisplayName ?? "";
        _txtStudentName.PlaceholderText = "Họ và tên (khi thi chính thức)";
        _txtStudentCode.SetBounds(445, y, 180, 28);
        _txtStudentCode.Text = saved.StudentCode ?? "";
        _txtStudentCode.PlaceholderText = "MSSV";
        _pnlJoin.Controls.AddRange(new Control[] { MakeLbl("Họ tên / MSSV (tùy chọn):", y), _txtStudentName, _txtStudentCode });

        y += 44;
        _btnJoin.Text = "Vào phòng thi đấu";
        _btnJoin.SetBounds(185, y, 200, 36);
        _btnJoin.BackColor = Color.FromArgb(0x25, 0x63, 0xEB);
        _btnJoin.ForeColor = Color.White;
        _btnJoin.FlatStyle = FlatStyle.Flat;
        _btnJoin.FlatAppearance.BorderSize = 0;
        _btnJoin.Font = new Font("Segoe UI Semibold", 9.8f);
        _btnJoin.Click += async (_, _) => await JoinRoomAsync();

        _lblJoinStatus.SetBounds(185, y + 44, 600, 42);
        _pnlJoin.Controls.AddRange(new Control[] { _btnJoin, _lblJoinStatus });
    }

    private void BuildGameUi()
    {
        var header = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = Color.FromArgb(0x1E, 0x3A, 0x8A), Padding = new Padding(12, 8, 12, 6) };
        _lblRoom.Location = new Point(12, 4);
        _lblStats.Location = new Point(12, 23);
        _lblTimer.Dock = DockStyle.Right;
        _lblTimer.TextAlign = ContentAlignment.MiddleRight;
        header.Controls.AddRange(new Control[] { _lblRoom, _lblStats, _lblTimer });

        StyleBtn(_btnSubmitPractical, "📤 Nộp bài thực hành (Chấm Server)", 245, Color.FromArgb(0x10, 0x7C, 0x41), Color.White);
        _btnSubmitPractical.Click += async (_, _) => await SubmitPracticalAsync(retryOnly: false);

        StyleBtn(_btnRetryPractical, "↻ Thử gửi lại", 105, Color.FromArgb(0xD9, 0x77, 0x06), Color.White);
        _btnRetryPractical.Visible = false;
        _btnRetryPractical.Click += async (_, _) => await SubmitPracticalAsync(retryOnly: true);

        StyleBtn(_btnOpenDoc, "📄 Mở lại tài liệu", 130, Color.White, Color.FromArgb(0x1E, 0x29, 0x3B));
        _btnOpenDoc.Click += async (_, _) => await EnsureDocumentOpenAsync();

        StyleBtn(_btnLang, "VI/EN", 60, Color.White, Color.FromArgb(0x1E, 0x29, 0x3B));
        _btnLang.Click += (_, _) => { _en = !_en; RenderState(); };

        StyleBtn(_btnLeave, "Rời phòng", 90, Color.FromArgb(0xDC, 0x26, 0x26), Color.White);
        _btnLeave.Click += (_, _) => Close();

        _pnlActions.Controls.AddRange(new Control[] { _btnSubmitPractical, _btnRetryPractical, _btnOpenDoc, _btnLang, _btnLeave });

        _btnSubmitQuiz.BackColor = Color.FromArgb(0x25, 0x63, 0xEB);
        _btnSubmitQuiz.ForeColor = Color.White;
        _btnSubmitQuiz.FlatStyle = FlatStyle.Flat;
        _btnSubmitQuiz.Click += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_txtShortAnswer.Text))
                await SubmitQuizAnswerAsync(new { text = _txtShortAnswer.Text.Trim() });
        };
        _pnlQuiz.Controls.AddRange(new Control[] { _txtShortAnswer, _btnSubmitQuiz });

        var center = new Panel { Dock = DockStyle.Fill };
        center.Controls.Add(_lblPrompt);
        center.Controls.Add(_pnlQuiz);
        center.Controls.Add(_pnlActions);
        center.Controls.Add(_lblFeedback);

        _pnlGame.Controls.Add(center);
        _pnlGame.Controls.Add(_lstBoard);
        _pnlGame.Controls.Add(header);
    }

    private static void StyleBtn(Button b, string text, int w, Color bg, Color fg)
    {
        b.Text = text;
        b.Width = w;
        b.Height = 32;
        b.Margin = new Padding(0, 0, 8, 0);
        b.BackColor = bg;
        b.ForeColor = fg;
        b.FlatStyle = FlatStyle.Flat;
        b.FlatAppearance.BorderColor = Color.FromArgb(0xCB, 0xD5, 0xE1);
        b.Font = new Font("Segoe UI Semibold", 8.8f);
    }

    private async Task JoinRoomAsync()
    {
        if (_busy) return;
        var pin = _txtPin.Text.Trim();
        var nick = _txtNick.Text.Trim();
        _serverUrl = _txtServer.Text.Trim().TrimEnd('/');
        if (pin.Length != 6 || !pin.All(char.IsDigit))
        {
            _lblJoinStatus.Text = "Vui lòng nhập đúng mã PIN gồm 6 chữ số.";
            return;
        }
        if (string.IsNullOrWhiteSpace(nick))
        {
            _lblJoinStatus.Text = "Vui lòng nhập tên hiển thị.";
            return;
        }
        _busy = true;
        _btnJoin.Enabled = false;
        _lblJoinStatus.ForeColor = Color.FromArgb(0x25, 0x63, 0xEB);
        _lblJoinStatus.Text = "Đang kết nối tới phòng thi đấu...";
        try
        {
            using var http = new LiveHttpClient(_serverUrl);
            var join = await http.JoinByPinAsync(pin, nick, new LiveAvatar(), _txtStudentName.Text.Trim(), _txtStudentCode.Text.Trim(), "practice_live");
            _roomId = join.RoomId;
            _pin = join.Pin;
            _playerId = join.PlayerId;
            _playerToken = join.PlayerToken;
            _state = join.State;

            _ws?.Dispose();
            _ws = new LiveWsBridge(_serverUrl, _roomId, _playerToken);
            _ws.OnEvent += OnWsEvent;
            _ws.Start();

            _pnlJoin.Visible = false;
            _pnlGame.Visible = true;
            DockToBottom();
            _tickTimer.Start();
            RenderState();
            _ = EnsureDocumentOpenAsync();
        }
        catch (Exception ex)
        {
            _lblJoinStatus.ForeColor = Color.FromArgb(0xDC, 0x26, 0x26);
            _lblJoinStatus.Text = "Không vào được phòng: " + ex.Message;
        }
        finally
        {
            _busy = false;
            _btnJoin.Enabled = true;
        }
    }

    private void DockToBottom()
    {
        var wa = Screen.FromControl(this).WorkingArea;
        int h = 250;
        SetBounds(wa.Left, wa.Bottom - h, wa.Width, h);
        TopMost = true;
    }

    private void OnWsEvent(string eventName, JsonElement payload)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(new Action(async () =>
        {
            try
            {
                if (eventName is "state" or "question_started" or "question_locked" or "room_finished" or "player_joined" or "leaderboard")
                {
                    await RefreshStateAsync();
                }
            }
            catch { }
        }));
    }

    private async Task RefreshStateAsync()
    {
        if (string.IsNullOrWhiteSpace(_roomId)) return;
        using var http = new LiveHttpClient(_serverUrl);
        _state = await http.GetStateAsync(_roomId, _playerToken);
        RenderState();
        if (IsPracticalQuestion(_state.Question))
            _ = EnsureDocumentOpenAsync();
    }

    private static string AppKindForQuestion(LiveQuestion? q)
    {
        var qt = (q?.QType ?? "").Trim().ToLowerInvariant();
        if (qt is "word_task" or "docx_task") return "word";
        if (qt is "powerpoint_task" or "ppt_task" or "pptx_task") return "powerpoint";
        if (qt == "excel_task") return "excel";
        return "";
    }

    private static bool IsPracticalQuestion(LiveQuestion? q) => !string.IsNullOrEmpty(AppKindForQuestion(q));

    private async Task EnsureDocumentOpenAsync()
    {
        if (_state == null || !_state.HasWorkbook) return;
        var qApp = AppKindForQuestion(_state.Question);
        if (string.IsNullOrEmpty(qApp)) qApp = _docApp;
        if (_office.IsOpen && !string.IsNullOrEmpty(_docPath) && File.Exists(_docPath)) return;

        try
        {
            SetFeedback("Đang tải tài liệu phòng thi đấu...", isError: false);
            if (string.IsNullOrEmpty(_docPath) || !File.Exists(_docPath))
            {
                using var http = new LiveHttpClient(_serverUrl);
                _docPath = await http.DownloadRoomDocumentAsync(_roomId, _playerToken, LiveDir, $"{_roomId}_{_pin}");
            }
            var ext = Path.GetExtension(_docPath).ToLowerInvariant();
            _docApp = ext switch
            {
                ".docx" => "word",
                ".pptx" => "powerpoint",
                _ => "excel"
            };
            var wa = Screen.FromControl(this).WorkingArea;
            _office.OpenDocumentBottomDocked(_docApp, _docPath, null, Height, wa, $"live_{_roomId}");
            SetFeedback($"Đã mở tài liệu {_docApp.ToUpperInvariant()}: {Path.GetFileName(_docPath)} (không cần nhấn Ctrl+S)", isError: false);
        }
        catch (Exception ex)
        {
            SetFeedback("Không mở được tài liệu: " + ex.Message, isError: true);
        }
    }

    private async Task SubmitPracticalAsync(bool retryOnly)
    {
        if (_busy || _state?.Question == null) return;
        _busy = true;
        _btnSubmitPractical.Enabled = false;
        _btnRetryPractical.Enabled = false;
        try
        {
            string snap = _lastSnapshotPath;
            if (!retryOnly || string.IsNullOrWhiteSpace(snap) || !File.Exists(snap))
            {
                var ext = string.IsNullOrEmpty(_docPath) ? ".xlsx" : Path.GetExtension(_docPath);
                snap = Path.Combine(Path.GetTempPath(), $"certilab_live_{_roomId}_{Guid.NewGuid():N}{ext}");
                SetFeedback("Đang chụp bản sao trực tiếp từ RAM...", isError: false);
                _office.SaveSnapshot(snap);
                _lastSnapshotPath = snap;
            }
            SetFeedback("Đang gửi lên server chấm điểm...", isError: false);
            using var http = new LiveHttpClient(_serverUrl);
            var res = await http.SubmitPracticalAsync(_roomId, _playerToken, _state.Question.Index, snap);
            _btnRetryPractical.Visible = false;
            var icon = res.IsCorrect ? "✓ ĐẠT" : "✗ CHƯA ĐẠT";
            SetFeedback($"{icon} · {res.CriteriaPassed}/{res.CriteriaTotal} tiêu chí · +{res.PointsAwarded} điểm · Tổng {res.TotalScore} (#{res.Rank})", isError: !res.IsCorrect);
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            _btnRetryPractical.Visible = true;
            SetFeedback("Gửi lỗi (đã giữ bản sao để thử lại): " + ex.Message, isError: true);
        }
        finally
        {
            _busy = false;
            _btnSubmitPractical.Enabled = true;
            _btnRetryPractical.Enabled = true;
        }
    }

    private async Task SubmitQuizAnswerAsync(object answer)
    {
        if (_busy || _state?.Question == null) return;
        _busy = true;
        try
        {
            using var http = new LiveHttpClient(_serverUrl);
            var res = await http.SubmitQuizAsync(_roomId, _playerToken, _state.Question.Index, answer);
            SetFeedback($"{(res.IsCorrect ? "✓ Đúng!" : "✗ Chưa đúng")} · +{res.PointsAwarded} điểm · Tổng {res.TotalScore} (#{res.Rank})", isError: !res.IsCorrect);
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            SetFeedback("Lỗi gửi đáp án: " + ex.Message, isError: true);
        }
        finally
        {
            _busy = false;
        }
    }

    private void RenderState()
    {
        if (_state == null) return;
        _lblRoom.Text = $"{_state.Title}  ·  PIN {_state.Pin}  ·  {_state.Mode.ToUpperInvariant()}";
        var me = _state.Me;
        _lblStats.Text = $"Điểm: {me?.Score ?? 0}  |  Chuỗi: {me?.Streak ?? 0}  |  Hạng: #{me?.Rank ?? 0}/{_state.PlayerCount}";

        var q = _state.Question;
        bool isPractical = IsPracticalQuestion(q);
        _btnSubmitPractical.Visible = isPractical && _state.Status == "question";
        _btnOpenDoc.Visible = _state.HasWorkbook;

        if (_state.Status == "lobby")
            _lblPrompt.Text = $"Đang ở phòng chờ ({_state.PlayerCount} người chơi). Chờ giáo viên bắt đầu trận đấu...";
        else if (_state.Status == "finished")
            _lblPrompt.Text = $"Trận đấu đã kết thúc! Hạng của bạn: #{me?.Rank ?? 0}/{_state.PlayerCount} · Điểm: {me?.Score ?? 0}";
        else if (q != null)
        {
            var body = (_en && !string.IsNullOrWhiteSpace(q.Payload.PromptEn)) ? q.Payload.PromptEn : q.Payload.Prompt;
            _lblPrompt.Text = $"Câu {q.Index + 1}/{q.Total} [{q.QType}]: {body}";
        }

        // Render quiz controls for non-practical questions
        _pnlQuiz.Controls.Clear();
        if (!isPractical && q != null && _state.Status == "question")
        {
            _pnlQuiz.Visible = true;
            if (q.QType == "short_text")
            {
                _txtShortAnswer.Visible = true;
                _btnSubmitQuiz.Visible = true;
                _pnlQuiz.Controls.AddRange(new Control[] { _txtShortAnswer, _btnSubmitQuiz });
            }
            else if (q.QType == "true_false")
            {
                foreach (var (lbl, val) in new[] { ("Đúng", true), ("Sai", false) })
                {
                    var b = new Button { Text = lbl, Width = 120, Height = 32, BackColor = Color.White };
                    b.Click += async (_, _) => await SubmitQuizAnswerAsync(new { value = val });
                    _pnlQuiz.Controls.Add(b);
                }
            }
            else if (q.Payload.Options.Count > 0)
            {
                for (int i = 0; i < q.Payload.Options.Count; i++)
                {
                    int idx = i;
                    var b = new Button { Text = $"{(char)('A' + i)}. {q.Payload.Options[i]}", AutoSize = true, Height = 32, BackColor = Color.White };
                    b.Click += async (_, _) => await SubmitQuizAnswerAsync(new { indices = new[] { idx } });
                    _pnlQuiz.Controls.Add(b);
                }
            }
        }
        else
        {
            _pnlQuiz.Visible = false;
        }

        // Leaderboard
        _lstBoard.Items.Clear();
        _lstBoard.Items.Add("=== BẢNG XẾP HẠNG ===");
        foreach (var p in _state.Leaderboard.Take(10))
            _lstBoard.Items.Add($"#{p.Rank} {p.Nickname} — {p.Score}đ");

        UpdateTimerLabel();
    }

    private void UpdateTimerLabel()
    {
        if (_state == null || _state.Status != "question" || string.IsNullOrWhiteSpace(_state.QuestionEndsAt))
        {
            _lblTimer.Text = "";
            return;
        }
        if (!DateTimeOffset.TryParse(_state.QuestionEndsAt, out var ends)) return;
        var offsetMs = _ws?.ServerOffsetMs ?? 0;
        var left = (ends - DateTimeOffset.UtcNow.AddMilliseconds(offsetMs)).TotalSeconds;
        var secs = Math.Max(0, (int)Math.Ceiling(left));
        _lblTimer.Text = $"⏱ {secs}s";
    }

    private void SetFeedback(string text, bool isError)
    {
        _lblFeedback.Text = text;
        _lblFeedback.ForeColor = isError ? Color.FromArgb(0xB9, 0x1C, 0x1C) : Color.FromArgb(0x06, 0x5F, 0x46);
    }

    private void CleanupSession()
    {
        _tickTimer.Stop();
        _tickTimer.Dispose();
        _ws?.Dispose();
        _ws = null;
        _office.Dispose();
    }
}
