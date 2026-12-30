using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace ExamEngine.Ui;

public enum ExamSummaryAction
{
    None = 0,
    NavigateToTask = 1,
    FinishExam = 2
}

/// <summary>
/// Hộp thoại "Tổng quan tiến độ" (Summary, tách biệt với tab Giới thiệu/Overview của từng project)
/// dùng chung cho cả Excel-DNA Add-in và CertiLab Desktop (WebView2 dock & WinForms dự phòng).
/// - Chỉ dùng MỘT thanh tiêu đề gốc của cửa sổ và MỘT nút đóng [X] (kèm phím tắt Esc), cho phép kéo giãn tự do.
/// - Phần đầu siêu gọn để dành tối đa diện tích cho danh sách: cửa sổ hẹp/thấp (420px) vẫn hiển thị >= 4 câu rõ ràng.
/// </summary>
internal sealed class ExamSummaryDialog : Form
{
    public ExamSummaryAction ActionTaken { get; private set; } = ExamSummaryAction.None;
    public int SelectedProjectIndex { get; private set; } = -1;
    public int SelectedTaskIndex { get; private set; } = -1;

    private readonly ExamProgressSummary _summary;
    private readonly bool _english;
    private readonly bool _isDark;
    private readonly bool _isAssignment;
    private readonly Color _accent;
    private readonly Color _accentSoft;
    private readonly Func<string?>? _onSaveRequested;
    private readonly Func<(string Label, string Value)>? _liveTimeProvider;

    private ExamSummaryFilter _filter = ExamSummaryFilter.All;
    private readonly Dictionary<int, bool> _expanded = new();
    private readonly Dictionary<int, bool> _userToggled = new();

    private readonly Color _bg;
    private readonly Color _surface;
    private readonly Color _surfaceSubtle;
    private readonly Color _ink;
    private readonly Color _muted;
    private readonly Color _border;

    private Label _lblTimeMetric = null!;
    private Label _lblSaveStatus = null!;
    private Button _btnFilterAll = null!;
    private Button _btnFilterIncomplete = null!;
    private Button _btnFilterReview = null!;
    private SummaryListCanvas _canvas = null!;
    private readonly System.Windows.Forms.Timer _clockTimer = new() { Interval = 1000 };

    public ExamSummaryDialog(
        ExamProgressSummary summary,
        string appKind,
        bool isDark,
        bool english,
        bool isAssignment,
        Func<string?>? onSaveRequested = null,
        Func<(string Label, string Value)>? liveTimeProvider = null)
    {
        _summary = summary;
        _isDark = isDark;
        _english = english;
        _isAssignment = isAssignment;
        _onSaveRequested = onSaveRequested;
        _liveTimeProvider = liveTimeProvider;

        (_accent, _accentSoft) = ResolveSubjectColors(appKind, isDark);
        if (isDark)
        {
            _bg = Color.FromArgb(0x0F, 0x16, 0x24);
            _surface = Color.FromArgb(0x17, 0x20, 0x33);
            _surfaceSubtle = Color.FromArgb(0x1E, 0x29, 0x40);
            _ink = Color.FromArgb(0xF1, 0xF5, 0xF9);
            _muted = Color.FromArgb(0x94, 0xA3, 0xB8);
            _border = Color.FromArgb(0x2A, 0x36, 0x4F);
        }
        else
        {
            _bg = Color.FromArgb(0xF5, 0xF7, 0xFA);
            _surface = Color.White;
            _surfaceSubtle = Color.FromArgb(0xEE, 0xF2, 0xF7);
            _ink = Color.FromArgb(0x1B, 0x1F, 0x27);
            _muted = Color.FromArgb(0x5C, 0x66, 0x75);
            _border = Color.FromArgb(0xDF, 0xE4, 0xEC);
        }

        foreach (var p in _summary.Projects)
            _expanded[p.ProjectIndex] = p.DefaultExpanded;

        // Single native window title bar + single [X] close button + freely resizable edges/corners (Sizable without Min/Max buttons)
        AutoScaleMode = AutoScaleMode.Dpi;
        KeyPreview = true;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        MinimizeBox = false;
        MaximizeBox = false;
        HelpButton = false;
        BackColor = _bg;
        ForeColor = _ink;
        Font = new Font("Segoe UI", 9.2f);
        Text = _english
            ? $"Summary — {_summary.ExamTitle}"
            : $"Tổng quan — {_summary.ExamTitle}";
        try
        {
            if (!string.IsNullOrEmpty(Environment.ProcessPath))
                Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath);
        }
        catch { }

        float s = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        MinimumSize = new Size(ScalePx(360, s), ScalePx(330, s));
        ClientSize = new Size(ScalePx(640, s), ScalePx(470, s));

        BuildUi(s);

        if (_liveTimeProvider != null)
        {
            _clockTimer.Tick += (_, _) =>
            {
                if (IsDisposed) return;
                try
                {
                    var (_, tv) = _liveTimeProvider();
                    _lblTimeMetric.Text = $"⏱ {tv}";
                }
                catch { }
            };
            Shown += (_, _) => _clockTimer.Start();
        }
        FormClosed += (_, _) =>
        {
            _clockTimer.Stop();
            _clockTimer.Dispose();
        };
    }

    private static int ScalePx(int px, float scale) => (int)Math.Round(px * scale);

    private static (Color Accent, Color Soft) ResolveSubjectColors(string? appKind, bool isDark)
    {
        var k = (appKind ?? "excel").Trim().ToLowerInvariant();
        if (k == "word")
            return (Color.FromArgb(0x18, 0x5A, 0xBD), isDark ? Color.FromArgb(0x1D, 0x35, 0x5E) : Color.FromArgb(0xE8, 0xF0, 0xFB));
        if (k == "powerpoint")
            return (Color.FromArgb(0xC4, 0x3E, 0x1C), isDark ? Color.FromArgb(0x4A, 0x24, 0x1E) : Color.FromArgb(0xFC, 0xED, 0xE8));
        return (Color.FromArgb(0x10, 0x7C, 0x41), isDark ? Color.FromArgb(0x17, 0x3B, 0x2A) : Color.FromArgb(0xE8, 0xF5, 0xEE));
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            ActionTaken = ExamSummaryAction.None;
            DialogResult = DialogResult.Cancel;
            Close();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void BuildUi(float s)
    {
        // Thin 3px subject accent stripe right under the single native window title bar
        var accentStripe = new Panel
        {
            Dock = DockStyle.Top,
            Height = Math.Max(3, ScalePx(3, s)),
            BackColor = _accent
        };

        // Compact top summary + filter strip (~56px logical, fits 2 tight rows even at 420px width)
        var topStatsHost = new Panel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            BackColor = _surface,
            Padding = new Padding(ScalePx(10, s), ScalePx(6, s), ScalePx(10, s), ScalePx(5, s))
        };
        topStatsHost.Paint += (_, e) =>
        {
            using var pen = new Pen(_border, 1f);
            e.Graphics.DrawLine(pen, 0, topStatsHost.Height - 1, topStatsHost.Width, topStatsHost.Height - 1);
        };

        var metricsFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            BackColor = _surface,
            Margin = new Padding(0)
        };

        var chipDone = MakeMetricChip(
            _english
                ? $"✓ Done: {_summary.CompletedTasks}/{_summary.TotalTasks}"
                : $"✓ Đã xong: {_summary.CompletedTasks}/{_summary.TotalTasks}",
            _isDark ? Color.FromArgb(0x16, 0x3B, 0x2B) : Color.FromArgb(0xE8, 0xF5, 0xEE),
            _isDark ? Color.FromArgb(0x6E, 0xE7, 0xB7) : Color.FromArgb(0x10, 0x7C, 0x41),
            s);

        var chipReview = MakeMetricChip(
            _english
                ? $"⚑ Review: {_summary.ReviewTasks}"
                : $"⚑ Xem lại: {_summary.ReviewTasks}",
            _isDark ? Color.FromArgb(0x45, 0x2E, 0x11) : Color.FromArgb(0xFE, 0xF3, 0xC7),
            _isDark ? Color.FromArgb(0xFC, 0xD3, 0x4D) : Color.FromArgb(0xB4, 0x53, 0x09),
            s);

        var chipUnviewed = MakeMetricChip(
            _english
                ? $"○ Unviewed: {_summary.UnviewedTasks}"
                : $"○ Chưa xem: {_summary.UnviewedTasks}",
            _surfaceSubtle,
            _ink,
            s);

        _lblTimeMetric = MakeMetricChip(
            $"⏱ {_summary.TimeValue}",
            _accentSoft,
            _isDark ? Color.White : _accent,
            s);

        metricsFlow.Controls.AddRange(new Control[] { chipDone, chipReview, chipUnviewed, _lblTimeMetric });

        var filterFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            WrapContents = true,
            BackColor = _surface,
            Padding = new Padding(0, ScalePx(3, s), 0, 0),
            Margin = new Padding(0)
        };
        var lblFilter = new Label
        {
            AutoSize = true,
            Text = _english ? "Filter:" : "Lọc:",
            ForeColor = _muted,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Margin = new Padding(0, ScalePx(4, s), ScalePx(6, s), ScalePx(1, s)),
            UseMnemonic = false
        };
        _btnFilterAll = MakeFilterButton(
            _english ? $"All ({_summary.TotalTasks})" : $"Tất cả ({_summary.TotalTasks})",
            ExamSummaryFilter.All, s);
        _btnFilterIncomplete = MakeFilterButton(
            _english ? $"Incomplete ({_summary.IncompleteTasks})" : $"Chưa xong ({_summary.IncompleteTasks})",
            ExamSummaryFilter.Incomplete, s);
        _btnFilterReview = MakeFilterButton(
            _english ? $"For review ({_summary.ReviewTasks})" : $"Cần xem lại ({_summary.ReviewTasks})",
            ExamSummaryFilter.NeedsReview, s);

        filterFlow.Controls.AddRange(new Control[] { lblFilter, _btnFilterAll, _btnFilterIncomplete, _btnFilterReview });

        topStatsHost.Controls.Add(filterFlow);
        topStatsHost.Controls.Add(metricsFlow);
        void SyncTopWidth()
        {
            int innerW = Math.Max(ScalePx(220, s), ClientSize.Width - ScalePx(20, s));
            metricsFlow.MaximumSize = new Size(innerW, 0);
            filterFlow.MaximumSize = new Size(innerW, 0);
        }
        Resize += (_, _) => SyncTopWidth();
        SyncTopWidth();

        // Compact Footer bar (42px logical: Esc hint / Save status on left, Save & Finish Exam on right — no 2nd close button!)
        var footer = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = ScalePx(42, s),
            BackColor = _surface,
            Padding = new Padding(ScalePx(10, s), ScalePx(6, s), ScalePx(10, s), ScalePx(6, s))
        };
        footer.Paint += (_, e) =>
        {
            using var pen = new Pen(_border, 1f);
            e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
        };

        var rightBtns = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            BackColor = _surface,
            Margin = new Padding(0)
        };

        var btnSave = MakeActionButton(
            _english ? "Save" : "Lưu",
            primary: false, s,
            HandleSaveClick);
        btnSave.Margin = new Padding(0, 0, ScalePx(6, s), 0);

        var btnFinish = MakeActionButton(
            _english ? "Finish Exam" : "Kết thúc bài",
            primary: true, s,
            HandleFinishClick);
        btnFinish.Margin = new Padding(0);

        rightBtns.Controls.Add(btnSave);
        rightBtns.Controls.Add(btnFinish);

        _lblSaveStatus = new Label
        {
            Dock = DockStyle.Fill,
            Text = _english ? "Esc to return to current task" : "Nhấn Esc để quay lại câu đang làm",
            ForeColor = _muted,
            Font = new Font("Segoe UI", 8.3f, FontStyle.Regular),
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(0, 0, ScalePx(6, s), 0),
            AutoEllipsis = true,
            UseMnemonic = false
        };

        footer.Controls.Add(_lblSaveStatus);
        footer.Controls.Add(rightBtns);

        // Collapsible Project & Task List Canvas (gets maximum vertical room)
        _canvas = new SummaryListCanvas(this, s)
        {
            Dock = DockStyle.Fill,
            BackColor = _bg
        };

        Controls.Add(_canvas);
        Controls.Add(footer);
        Controls.Add(topStatsHost);
        Controls.Add(accentStripe);

        UpdateFilterButtonStyles();
        _canvas.RebuildLayout();
    }

    private Label MakeMetricChip(string text, Color back, Color fore, float s) => new()
    {
        AutoSize = true,
        Text = text,
        BackColor = back,
        ForeColor = fore,
        Font = new Font("Segoe UI", 8.4f, FontStyle.Bold),
        Padding = new Padding(ScalePx(7, s), ScalePx(2, s), ScalePx(7, s), ScalePx(2, s)),
        Margin = new Padding(0, 0, ScalePx(5, s), ScalePx(2, s)),
        UseMnemonic = false
    };

    private Button MakeFilterButton(string text, ExamSummaryFilter mode, float s)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            Height = ScalePx(24, s),
            FlatStyle = FlatStyle.Flat,
            Font = new Font("Segoe UI", 8.4f, FontStyle.Bold),
            Padding = new Padding(ScalePx(7, s), 0, ScalePx(7, s), 0),
            Margin = new Padding(0, 0, ScalePx(5, s), ScalePx(1, s)),
            Cursor = Cursors.Hand,
            UseMnemonic = false
        };
        b.FlatAppearance.BorderSize = 1;
        b.Click += (_, _) => SetFilter(mode);
        return b;
    }

    private Button MakeActionButton(string text, bool primary, float s, Action onClick)
    {
        var b = new Button
        {
            Text = text,
            AutoSize = true,
            MinimumSize = new Size(ScalePx(78, s), ScalePx(29, s)),
            Height = ScalePx(29, s),
            FlatStyle = FlatStyle.Flat,
            BackColor = primary ? _accent : _surfaceSubtle,
            ForeColor = primary ? Color.White : _ink,
            Font = new Font("Segoe UI", 8.8f, FontStyle.Bold),
            Padding = new Padding(ScalePx(10, s), 0, ScalePx(10, s), 0),
            Cursor = Cursors.Hand,
            UseMnemonic = false
        };
        b.FlatAppearance.BorderSize = primary ? 0 : 1;
        if (!primary) b.FlatAppearance.BorderColor = _border;
        b.Click += (_, _) => onClick();
        return b;
    }

    public void SetFilter(ExamSummaryFilter filter)
    {
        _filter = filter;
        foreach (var p in _summary.Projects)
        {
            if (!_userToggled.ContainsKey(p.ProjectIndex))
            {
                _expanded[p.ProjectIndex] = filter == ExamSummaryFilter.All
                    ? p.DefaultExpanded
                    : p.FilterTasks(filter).Count > 0;
            }
        }
        UpdateFilterButtonStyles();
        _canvas.RebuildLayout();
    }

    private void UpdateFilterButtonStyles()
    {
        StyleFilterBtn(_btnFilterAll, _filter == ExamSummaryFilter.All);
        StyleFilterBtn(_btnFilterIncomplete, _filter == ExamSummaryFilter.Incomplete);
        StyleFilterBtn(_btnFilterReview, _filter == ExamSummaryFilter.NeedsReview);
    }

    private void StyleFilterBtn(Button btn, bool active)
    {
        btn.BackColor = active ? _accent : _surfaceSubtle;
        btn.ForeColor = active ? Color.White : _ink;
        btn.FlatAppearance.BorderColor = active ? _accent : _border;
    }

    private void HandleSaveClick()
    {
        try
        {
            var note = _onSaveRequested?.Invoke();
            _lblSaveStatus.ForeColor = _isDark ? Color.FromArgb(0x6E, 0xE7, 0xB7) : Color.FromArgb(0x10, 0x7C, 0x41);
            _lblSaveStatus.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold);
            _lblSaveStatus.Text = !string.IsNullOrWhiteSpace(note)
                ? note!
                : (_english ? $"✓ Saved ({DateTime.Now:HH:mm:ss})" : $"✓ Đã lưu ({DateTime.Now:HH:mm:ss})");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                ex.Message,
                _english ? "Save Error" : "Lỗi khi lưu",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private void HandleFinishClick()
    {
        var msg = ExamProgressTracker.BuildFinishConfirmationMessage(_summary, _isAssignment, _english);
        var defaultBtn = _summary.IncompleteTasks > 0 ? MessageBoxDefaultButton.Button2 : MessageBoxDefaultButton.Button1;
        var res = MessageBox.Show(
            this,
            msg,
            _english ? "Confirm Finish Exam" : "Xác nhận kết thúc bài",
            MessageBoxButtons.YesNo,
            _summary.IncompleteTasks > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
            defaultBtn);
        if (res != DialogResult.Yes) return;

        ActionTaken = ExamSummaryAction.FinishExam;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void ToggleProjectExpanded(int projIdx)
    {
        bool cur = _expanded.TryGetValue(projIdx, out var v) && v;
        _expanded[projIdx] = !cur;
        _userToggled[projIdx] = true;
        _canvas.RebuildLayout();
    }

    private void SelectTaskRow(TaskProgressSummary task)
    {
        if (task.IsProjectLocked && task.ProjectIndex != _summary.CurrentProjectIndex)
        {
            MessageBox.Show(
                this,
                _english
                    ? "This project has already been graded and locked in Test mode."
                    : "Project này đã được chấm và khóa trong chế độ Thi thử (Test).",
                _english ? "Project Locked" : "Project đã khóa",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }
        SelectedProjectIndex = task.ProjectIndex;
        SelectedTaskIndex = task.TaskIndex;
        ActionTaken = ExamSummaryAction.NavigateToTask;
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>Đếm số dòng câu hỏi đang hiển thị trọn vẹn trong vùng danh sách mà không cần cuộn (dùng cho self-test).</summary>
    public int CountFullyVisibleTaskRows()
    {
        PerformLayout();
        _canvas.RebuildLayout();
        return _canvas.CountFullyVisibleTaskRows();
    }

    public Panel CanvasControlForTest => _canvas;

    public void ScrollToOffsetForTest(int scrollY)
    {
        _canvas.AutoScrollPosition = new Point(0, Math.Max(0, scrollY));
        _canvas.Invalidate();
        _canvas.Update();
    }

    public void ToggleProjectForTest(int projIdx) => ToggleProjectExpanded(projIdx);

    /// <summary>
    /// Vẽ trực tiếp vùng viewport hiện tại của SummaryListCanvas qua OnPaint thật (KHÔNG dùng DrawToBitmap)
    /// và kiểm tra từng dòng đang hiển thị có pixel chữ thật hay bị trắng chữ như lỗi cuộn GDI/TextRenderer.
    /// </summary>
    public (int VisibleRows, int RowsWithTitleInk, int RowsWithBadgeInk) MeasureRenderedRowInkForTest() =>
        _canvas.MeasureRenderedRowInkForTest();

    /// <summary>Hỗ trợ chụp ảnh kiểm thử giao diện ở mọi kích thước / DPI / ngôn ngữ.</summary>
    public void SaveProofScreenshot(string outputPath)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        bool wasVisible = Visible;
        var prevStart = StartPosition;
        var prevLoc = Location;
        if (!wasVisible)
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-3200, -3200);
            Show();
        }
        _canvas.RebuildLayout();
        PerformLayout();
        Refresh();
        Application.DoEvents();
        using var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(0, 0, Width, Height));
        bmp.Save(outputPath, System.Drawing.Imaging.ImageFormat.Png);
        if (!wasVisible)
        {
            Hide();
            Location = prevLoc;
            StartPosition = prevStart;
        }
    }

    // -------------------------------------------------------------------------
    // Double-buffered owner-drawn scrollable project/task list (compact & crisp)
    // -------------------------------------------------------------------------
    private sealed class SummaryListCanvas : Panel
    {
        private readonly ExamSummaryDialog _owner;
        private readonly float _scale;
        private readonly List<RowHit> _rows = new();
        private int _hoverIdx = -1;

        private sealed record RowHit(
            Rectangle Bounds,
            bool IsProjectHeader,
            ProjectProgressSummary Project,
            TaskProgressSummary? Task);

        public SummaryListCanvas(ExamSummaryDialog owner, float scale)
        {
            _owner = owner;
            _scale = scale;
            DoubleBuffered = true;
            AutoScroll = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }

        public int CountFullyVisibleTaskRows()
        {
            int viewH = ClientSize.Height;
            int scrollY = -AutoScrollPosition.Y;
            int count = 0;
            foreach (var r in _rows)
            {
                if (r.IsProjectHeader || r.Task == null) continue;
                if (r.Bounds.Top >= scrollY && r.Bounds.Bottom <= scrollY + viewH)
                    count++;
            }
            return count;
        }

        public (int VisibleRows, int RowsWithTitleInk, int RowsWithBadgeInk) MeasureRenderedRowInkForTest()
        {
            int w = Math.Max(10, ClientSize.Width);
            int h = Math.Max(10, ClientSize.Height);
            using var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            {
                using var pe = new PaintEventArgs(g, new Rectangle(0, 0, w, h));
                OnPaint(pe);
            }
            return InspectBitmapRowInk(bmp);
        }

        public (int VisibleRows, int RowsWithTitleInk, int RowsWithBadgeInk) InspectBitmapRowInk(Bitmap bmp)
        {
            int ox = AutoScrollPosition.X;
            int oy = AutoScrollPosition.Y;
            int visible = 0, titleOk = 0, badgeOk = 0;
            foreach (var r in _rows)
            {
                var vr = new Rectangle(r.Bounds.X + ox, r.Bounds.Y + oy, r.Bounds.Width, r.Bounds.Height);
                if (vr.Top < 2 || vr.Bottom > bmp.Height - 2) continue;
                visible++;

                // Title region (avoid chevron at left & badges at right)
                int tx1 = Math.Clamp(vr.Left + ScalePx(28, _scale), 0, bmp.Width - 2);
                int tx2 = Math.Clamp(vr.Right - ScalePx(135, _scale), tx1 + 1, bmp.Width - 1);
                int ty1 = Math.Clamp(vr.Top + 4, 0, bmp.Height - 2);
                int ty2 = Math.Clamp(vr.Bottom - 4, ty1 + 1, bmp.Height - 1);

                // Right-side status/progress badge region
                int bx1 = Math.Clamp(vr.Right - ScalePx(95, _scale), 0, bmp.Width - 2);
                int bx2 = Math.Clamp(vr.Right - ScalePx(10, _scale), bx1 + 1, bmp.Width - 1);

                if (CountContrastPixels(bmp, tx1, ty1, tx2, ty2) >= 18) titleOk++;
                if (CountContrastPixels(bmp, bx1, ty1, bx2, ty2) >= 12) badgeOk++;
            }
            return (visible, titleOk, badgeOk);
        }

        private static int CountContrastPixels(Bitmap bmp, int x1, int y1, int x2, int y2)
        {
            // Compare interior pixels against the row background sampled near top-left of the box
            Color bg = bmp.GetPixel(x1, y1);
            int ink = 0;
            for (int y = y1; y <= y2; y++)
            {
                for (int x = x1; x <= x2; x++)
                {
                    var c = bmp.GetPixel(x, y);
                    int diff = Math.Abs(c.R - bg.R) + Math.Abs(c.G - bg.G) + Math.Abs(c.B - bg.B);
                    if (diff > 55) ink++;
                }
            }
            return ink;
        }

        protected override void OnResize(EventArgs eventargs)
        {
            base.OnResize(eventargs);
            RebuildLayout();
        }

        protected override void OnScroll(ScrollEventArgs se)
        {
            base.OnScroll(se);
            Invalidate();
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            if (!Focused && _owner.ContainsFocus)
                Focus();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            Invalidate();
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_HSCROLL = 0x0114;
            const int WM_VSCROLL = 0x0115;
            const int WM_MOUSEWHEEL = 0x020A;
            base.WndProc(ref m);
            if (m.Msg == WM_VSCROLL || m.Msg == WM_HSCROLL || m.Msg == WM_MOUSEWHEEL)
            {
                // Force full double-buffered repaint after Win32 ScrollWindowEx so GDI TextRenderer
                // never leaves partial stale strips during fast wheel or thumb-track scrolling.
                Invalidate();
            }
        }

        public void RebuildLayout()
        {
            int prevScrollY = -AutoScrollPosition.Y;
            _rows.Clear();
            int pad = ScalePx(8, _scale);
            int availW = Math.Max(ScalePx(220, _scale), ClientSize.Width - pad * 2);
            int y = pad;
            int projH = ScalePx(31, _scale);
            int taskH = ScalePx(29, _scale);
            int gapProj = ScalePx(5, _scale);

            foreach (var p in _owner._summary.Projects)
            {
                var visibleTasks = p.FilterTasks(_owner._filter);
                if (_owner._filter != ExamSummaryFilter.All && visibleTasks.Count == 0)
                    continue;

                var pRect = new Rectangle(pad, y, availW, projH);
                _rows.Add(new RowHit(pRect, true, p, null));
                y += projH;

                bool exp = _owner._expanded.TryGetValue(p.ProjectIndex, out var isExp) && isExp;
                if (exp)
                {
                    foreach (var t in visibleTasks)
                    {
                        var tRect = new Rectangle(pad, y, availW, taskH);
                        _rows.Add(new RowHit(tRect, false, p, t));
                        y += taskH;
                    }
                }
                y += gapProj;
            }

            int totalH = y + pad;
            AutoScrollMinSize = new Size(0, totalH);
            int maxScrollY = Math.Max(0, totalH - ClientSize.Height);
            int clampedScrollY = Math.Clamp(prevScrollY, 0, maxScrollY);
            AutoScrollPosition = new Point(0, clampedScrollY);
            _hoverIdx = -1;
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var logicalPt = new Point(e.X - AutoScrollPosition.X, e.Y - AutoScrollPosition.Y);
            int hit = -1;
            for (int i = 0; i < _rows.Count; i++)
            {
                if (_rows[i].Bounds.Contains(logicalPt))
                {
                    hit = i;
                    break;
                }
            }
            if (hit != _hoverIdx)
            {
                _hoverIdx = hit;
                Cursor = hit >= 0 ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hoverIdx != -1)
            {
                _hoverIdx = -1;
                Cursor = Cursors.Default;
                Invalidate();
            }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            var logicalPt = new Point(e.X - AutoScrollPosition.X, e.Y - AutoScrollPosition.Y);
            foreach (var r in _rows)
            {
                if (!r.Bounds.Contains(logicalPt)) continue;
                if (r.IsProjectHeader)
                    _owner.ToggleProjectExpanded(r.Project.ProjectIndex);
                else if (r.Task != null)
                    _owner.SelectTaskRow(r.Task);
                break;
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(_owner._bg);

            // IMPORTANT: Do NOT use g.TranslateTransform with Win32 GDI TextRenderer.DrawText!
            // TextRenderer acquires a raw HDC via g.GetHdc() without GDI+ WorldTransform, causing
            // GDI+ backgrounds to scroll while TextRenderer text stays at untranslated coordinates
            // and gets painted over. Translate row rectangles explicitly into client coordinates.
            int ox = AutoScrollPosition.X;
            int oy = AutoScrollPosition.Y;
            int viewH = ClientSize.Height;

            if (_rows.Count == 0)
            {
                using var emptyFont = new Font("Segoe UI", 9f);
                var emptyTxt = _owner._english
                    ? "No tasks match the selected filter."
                    : "Không có câu nào khớp với bộ lọc đang chọn.";
                TextRenderer.DrawText(
                    g,
                    emptyTxt,
                    emptyFont,
                    new Rectangle(0, ScalePx(28, _scale), ClientSize.Width, ScalePx(36, _scale)),
                    _owner._muted,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                return;
            }

            using var fontProj = new Font("Segoe UI", 9f, FontStyle.Bold);
            using var fontBadge = new Font("Segoe UI", 8f, FontStyle.Bold);
            using var fontTaskNum = new Font("Segoe UI", 8.8f, FontStyle.Bold);
            using var fontTask = new Font("Segoe UI", 8.8f, FontStyle.Regular);
            using var borderPen = new Pen(_owner._border, 1f);

            for (int i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                var vr = new Rectangle(row.Bounds.X + ox, row.Bounds.Y + oy, row.Bounds.Width, row.Bounds.Height);
                if (vr.Bottom < 0 || vr.Top > viewH)
                    continue;

                bool hover = i == _hoverIdx;
                if (row.IsProjectHeader)
                    DrawProjectHeader(g, vr, row.Project, hover, fontProj, fontBadge, borderPen);
                else if (row.Task != null)
                    DrawTaskRow(g, vr, row.Task, hover, fontTaskNum, fontTask, fontBadge, borderPen);
            }
        }

        private void DrawProjectHeader(
            Graphics g,
            Rectangle r,
            ProjectProgressSummary p,
            bool hover,
            Font fontProj,
            Font fontBadge,
            Pen borderPen)
        {
            bool exp = _owner._expanded.TryGetValue(p.ProjectIndex, out var isExp) && isExp;
            Color fill = p.IsCurrentProject
                ? _owner._accentSoft
                : (hover ? _owner._surfaceSubtle : _owner._surface);
            using (var br = new SolidBrush(fill))
                g.FillRectangle(br, r);
            g.DrawRectangle(borderPen, r);

            if (p.IsCurrentProject)
            {
                using var accBr = new SolidBrush(_owner._accent);
                g.FillRectangle(accBr, r.X, r.Y, Math.Max(3, ScalePx(4, _scale)), r.Height);
            }

            int cx = r.X + ScalePx(13, _scale);
            int cy = r.Y + r.Height / 2;
            int cs = ScalePx(4, _scale);
            using (var chevPen = new Pen(_owner._ink, Math.Max(1.5f, 1.5f * _scale)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            {
                if (exp)
                    g.DrawLines(chevPen, new[] { new Point(cx - cs, cy - cs / 2), new Point(cx, cy + cs / 2 + 1), new Point(cx + cs, cy - cs / 2) });
                else
                    g.DrawLines(chevPen, new[] { new Point(cx - cs / 2, cy - cs), new Point(cx + cs / 2 + 1, cy), new Point(cx - cs / 2, cy + cs) });
            }

            var badgeSize = TextRenderer.MeasureText(g, p.ProgressBadgeText, fontBadge, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            int badgeW = badgeSize.Width + ScalePx(12, _scale);
            int badgeH = ScalePx(19, _scale);
            var badgeRect = new Rectangle(r.Right - badgeW - ScalePx(8, _scale), r.Y + (r.Height - badgeH) / 2, badgeW, badgeH);
            Color badgeBg = p.CompletedTasks == p.TotalTasks && p.TotalTasks > 0
                ? (_owner._isDark ? Color.FromArgb(0x16, 0x3B, 0x2B) : Color.FromArgb(0xE8, 0xF5, 0xEE))
                : _owner._surfaceSubtle;
            Color badgeFg = p.CompletedTasks == p.TotalTasks && p.TotalTasks > 0
                ? (_owner._isDark ? Color.FromArgb(0x6E, 0xE7, 0xB7) : Color.FromArgb(0x10, 0x7C, 0x41))
                : _owner._ink;
            using (var bbr = new SolidBrush(badgeBg))
                g.FillRectangle(bbr, badgeRect);
            TextRenderer.DrawText(
                g, p.ProgressBadgeText, fontBadge, badgeRect, badgeFg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            int titleX = r.X + ScalePx(25, _scale);
            int titleMaxW = Math.Max(ScalePx(50, _scale), badgeRect.Left - titleX - ScalePx(6, _scale));
            var curSuffix = p.IsCurrentProject ? (_owner._english ? " (Current)" : " (Đang mở)") : "";
            var titleRect = new Rectangle(titleX, r.Y, titleMaxW, r.Height);
            TextRenderer.DrawText(
                g, p.HeaderTitle + curSuffix, fontProj, titleRect, _owner._ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        private void DrawTaskRow(
            Graphics g,
            Rectangle r,
            TaskProgressSummary t,
            bool hover,
            Font fontTaskNum,
            Font fontTask,
            Font fontBadge,
            Pen borderPen)
        {
            Color fill = t.IsCurrentTask
                ? (_owner._isDark ? Color.FromArgb(0x1E, 0x30, 0x4D) : Color.FromArgb(0xF0, 0xF6, 0xFF))
                : (hover ? _owner._surfaceSubtle : _owner._surface);
            using (var br = new SolidBrush(fill))
                g.FillRectangle(br, r);
            g.DrawLine(borderPen, r.Left, r.Top, r.Left, r.Bottom);
            g.DrawLine(borderPen, r.Right, r.Top, r.Right, r.Bottom);
            g.DrawLine(borderPen, r.Left, r.Bottom, r.Right, r.Bottom);

            if (t.IsCurrentTask)
            {
                using var curBar = new SolidBrush(_owner._accent);
                g.FillRectangle(curBar, r.X, r.Y, Math.Max(3, ScalePx(4, _scale)), r.Height);
            }

            var statusFull = $"{t.StatusSymbol} {t.StatusLabel}";
            var stMeasure = TextRenderer.MeasureText(g, statusFull, fontBadge, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            int stW = stMeasure.Width + ScalePx(12, _scale);
            int stH = ScalePx(19, _scale);
            var stRect = new Rectangle(r.Right - stW - ScalePx(8, _scale), r.Y + (r.Height - stH) / 2, stW, stH);

            var (stBg, stFg) = GetStatusColors(t);
            using (var sbr = new SolidBrush(stBg))
                g.FillRectangle(sbr, stRect);
            TextRenderer.DrawText(
                g, statusFull, fontBadge, stRect, stFg,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            int rightLimit = stRect.Left - ScalePx(6, _scale);

            if (t.IsCurrentTask && !string.IsNullOrEmpty(t.CurrentBadgeText))
            {
                var curM = TextRenderer.MeasureText(g, t.CurrentBadgeText, fontBadge, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                int curW = curM.Width + ScalePx(10, _scale);
                if (rightLimit - curW > r.X + ScalePx(95, _scale))
                {
                    var curRect = new Rectangle(rightLimit - curW, r.Y + (r.Height - stH) / 2, curW, stH);
                    using (var cbr = new SolidBrush(_owner._accent))
                        g.FillRectangle(cbr, curRect);
                    TextRenderer.DrawText(
                        g, t.CurrentBadgeText, fontBadge, curRect, Color.White,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                    rightLimit = curRect.Left - ScalePx(6, _scale);
                }
            }

            int leftX = r.X + ScalePx(16, _scale);
            var numText = (t.IsCurrentTask && rightLimit <= r.X + ScalePx(160, _scale) ? "▶ " : "") + t.NumberLabel + ":";
            var numM = TextRenderer.MeasureText(g, numText, fontTaskNum, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            var numRect = new Rectangle(leftX, r.Y, numM.Width + ScalePx(4, _scale), r.Height);
            TextRenderer.DrawText(
                g, numText, fontTaskNum, numRect, t.IsCurrentTask ? _owner._accent : _owner._ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            int descX = numRect.Right + ScalePx(3, _scale);
            int descW = Math.Max(ScalePx(24, _scale), rightLimit - descX);
            var descRect = new Rectangle(descX, r.Y, descW, r.Height);
            TextRenderer.DrawText(
                g, t.DisplayTitle, fontTask, descRect, _owner._ink,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        private (Color Bg, Color Fg) GetStatusColors(TaskProgressSummary t)
        {
            if (t.IsFlagged)
            {
                return _owner._isDark
                    ? (Color.FromArgb(0x45, 0x2E, 0x11), Color.FromArgb(0xFC, 0xD3, 0x4D))
                    : (Color.FromArgb(0xFE, 0xF3, 0xC7), Color.FromArgb(0xB4, 0x53, 0x09));
            }
            if (t.IsCompleted)
            {
                return _owner._isDark
                    ? (Color.FromArgb(0x16, 0x3B, 0x2B), Color.FromArgb(0x6E, 0xE7, 0xB7))
                    : (Color.FromArgb(0xE8, 0xF5, 0xEE), Color.FromArgb(0x10, 0x7C, 0x41));
            }
            if (t.IsViewed)
            {
                return _owner._isDark
                    ? (Color.FromArgb(0x1E, 0x3A, 0x5F), Color.FromArgb(0x93, 0xC5, 0xFD))
                    : (Color.FromArgb(0xE8, 0xF0, 0xFB), Color.FromArgb(0x18, 0x5A, 0xBD));
            }
            return (_owner._surfaceSubtle, _owner._muted);
        }
    }
}
