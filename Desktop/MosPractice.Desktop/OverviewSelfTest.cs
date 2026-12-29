using System.Drawing.Imaging;
using ExamEngine;
using ExamEngine.Ui;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MosPractice.Desktop;

/// <summary>
/// End-to-end verification & real UI proof capture for feat/overview (--self-test-overview [shotsDir]):
/// 1. Verifies Desktop BottomExamBarForm state tracking (Viewed / Completed / Flagged),
///    cross-project jump via NavigateToProjectAndTask, non-mutation of Completed during task grading,
///    and full state + workfile restoration across Save -> Close -> ResumeFromSavedSession.
/// 2. Renders real screenshots of ExamSummaryDialog (VI/EN, Light/Dark, Narrow/Wide) and real WebView2 exam-bar.html dock.
/// </summary>
internal static class OverviewSelfTest
{
    public static int RunAll(string? shotsDir = null)
    {
        Console.WriteLine("=== Overview / Exam Summary Self-Test & Proof Capture ===");
        int passed = 0, failed = 0;

        void Assert(string name, bool ok, string detail = "")
        {
            if (ok) { passed++; Console.WriteLine($"  [PASS] {name}"); }
            else { failed++; Console.WriteLine($"  [FAIL] {name}" + (detail.Length > 0 ? $" — {detail}" : "")); }
        }

        var prevRoot = ExamLibrary.LocalAppDataRootOverride;
        var prevEn = DesktopStrings.IsEnglish;
        var tmp = Path.Combine(Path.GetTempPath(), "CertiLabOverviewTest_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);

        try
        {
            var appDataRoot = Path.Combine(tmp, "appdata");
            Directory.CreateDirectory(Path.Combine(appDataRoot, "CertiLab"));
            File.WriteAllText(Path.Combine(appDataRoot, "CertiLab", ExamLibrary.MigrationMarkerFileName), "done");
            ExamLibrary.LocalAppDataRootOverride = appDataRoot;
            ExamLibrary.ResetMigrationCacheForTesting();
            AppBrand.ResetMigrationCacheForTesting();
            DesktopStrings.IsEnglish = false;

            // Build a realistic 3-project Excel exam fixture on disk
            var examDir = Path.Combine(tmp, "exam");
            Directory.CreateDirectory(examDir);
            var exam = BuildFixtureExam(examDir);
            var examJsonPath = Path.Combine(examDir, "overview-test-exam.json");
            exam.Save(examJsonPath);

            // 1. Open BottomExamBarForm (headless Office), mark statuses, switch projects, save & close
            using (var bar1 = new BottomExamBarForm(examJsonPath, "training", "excel", false, "off", new Size(1366, 768), 100, skipAutoBundledLoad: true))
            {
                bar1.SuppressOfficeLaunchForSelfTest = true;
                bar1.LoadExam(examJsonPath);

                // Initially on Project 1 (index 0), Task 1 (activeTab = 1) -> p1:t1 is auto-viewed
                var sumInit = bar1.BuildCurrentProgressSummary();
                Assert("Desktop 1: Initial load marks Project 1 Task 1 as Viewed & Current (Unviewed = 7 of 8)",
                    sumInit.TotalTasks == 8 && sumInit.UnviewedTasks == 7 &&
                    sumInit.Projects[0].Tasks[0].IsViewed && sumInit.Projects[0].Tasks[0].IsCurrentTask,
                    $"total={sumInit.TotalTasks} unviewed={sumInit.UnviewedTasks}");

                // Mark p1:t1 Completed via dock bridge action
                using (var docDone = System.Text.Json.JsonDocument.Parse("{\"action\":\"done\"}"))
                    bar1.OnDockBridgeAction("done", docDone.RootElement);

                // Move to p1:t2 and mark Flagged for review
                using (var docNext = System.Text.Json.JsonDocument.Parse("{\"action\":\"next\"}"))
                    bar1.OnDockBridgeAction("next", docNext.RootElement);
                using (var docFlag = System.Text.Json.JsonDocument.Parse("{\"action\":\"flag\"}"))
                    bar1.OnDockBridgeAction("flag", docFlag.RootElement);

                // Jump directly to Project 2 (index 1), Task 2 (index 1) — just like clicking a row in Summary!
                bar1.NavigateToProjectAndTask(1, 1);

                // Modify Project 2 work file on disk to prove work file backup survives exit & resume
                var p2Work = bar1.ProjectWorkFilesForTest["p2"];
                var editedBytes = File.ReadAllBytes(p2Work).Concat(new byte[] { 0x43, 0x4C, 0x42 }).ToArray();
                File.WriteAllBytes(p2Work, editedBytes);

                var sumMid = bar1.BuildCurrentProgressSummary();
                Assert("Desktop 2: Cross-project jump preserves P1 statuses & marks P2 Task 2 Current+Viewed",
                    bar1.CurrentProjIdxForTest == 1 &&
                    sumMid.CompletedTasks == 1 && sumMid.ReviewTasks == 1 && sumMid.UnviewedTasks == 5 &&
                    sumMid.Projects[1].DefaultExpanded && !sumMid.Projects[0].DefaultExpanded &&
                    sumMid.Projects[1].Tasks[1].IsCurrentTask && sumMid.Projects[1].Tasks[1].IsViewed,
                    $"proj={bar1.CurrentProjIdxForTest} done={sumMid.CompletedTasks} rev={sumMid.ReviewTasks} unviewed={sumMid.UnviewedTasks}");

                // Simulate closing the app (writes saved-session.json + SavedSessionWork backup)
                bar1.SimulateFormClosingForTest();
            }

            // 2. Re-open a brand-new BottomExamBarForm and ResumeFromSavedSession
            using (var bar2 = new BottomExamBarForm(null, "training", "excel", false, "off", new Size(1366, 768), 100, skipAutoBundledLoad: true))
            {
                bar2.SuppressOfficeLaunchForSelfTest = true;
                bar2.ResumeFromSavedSession(examJsonPath);

                var sumResumed = bar2.BuildCurrentProgressSummary();
                var restoredP2Bytes = File.ReadAllBytes(bar2.ProjectWorkFilesForTest["p2"]);
                Assert("Desktop 3: ResumeFromSavedSession restores exact Project 2 Task 2, Viewed, Completed, Flagged & edited workfile bytes",
                    bar2.CurrentProjIdxForTest == 1 &&
                    sumResumed.CompletedTasks == 1 &&
                    sumResumed.ReviewTasks == 1 &&
                    sumResumed.UnviewedTasks == 5 &&
                    sumResumed.Projects[0].Tasks[0].IsCompleted &&
                    sumResumed.Projects[0].Tasks[1].IsFlagged &&
                    sumResumed.Projects[1].Tasks[1].IsCurrentTask &&
                    restoredP2Bytes.Length >= 3 && restoredP2Bytes[^3] == 0x43 && restoredP2Bytes[^2] == 0x4C && restoredP2Bytes[^1] == 0x42,
                    $"proj={bar2.CurrentProjIdxForTest} done={sumResumed.CompletedTasks} rev={sumResumed.ReviewTasks} unviewed={sumResumed.UnviewedTasks}");
            }

            // 3. Render real screenshots if requested
            if (!string.IsNullOrWhiteSpace(shotsDir))
            {
                CaptureProofScreenshots(exam, shotsDir!, Assert);
            }
        }
        finally
        {
            DesktopStrings.IsEnglish = prevEn;
            ExamLibrary.LocalAppDataRootOverride = prevRoot;
            ExamLibrary.ResetMigrationCacheForTesting();
            AppBrand.ResetMigrationCacheForTesting();
            try { Directory.Delete(tmp, true); } catch { }
        }

        Console.WriteLine($"\nOVERVIEW SELF-TEST RESULT: {passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    private static Exam BuildFixtureExam(string dir)
    {
        for (int i = 1; i <= 3; i++)
        {
            var wbPath = Path.Combine(dir, $"p{i}.xlsx");
            WorkbookBuilder.Build(new WorkbookSpec
            {
                Sheets = new() { new SheetSpec { Name = "Data", Blocks = new() } }
            }, wbPath);
        }

        return new Exam
        {
            Id = "mo210-overview-demo",
            App = "excel",
            Title = "Đề thi thử MOS Excel MO-210 — Đề chuẩn 1",
            I18n = new() { ["en"] = new ExamText { Title = "MOS Excel MO-210 Practice Exam 1" } },
            DurationMinutes = 50,
            Projects = new()
            {
                new ProjectDef
                {
                    Id = "p1",
                    Title = "Báo cáo doanh thu Quý 1",
                    Template = "p1.xlsx",
                    I18n = new() { ["en"] = new ProjectText { Title = "Q1 Revenue Report" } },
                    Tasks = new()
                    {
                        new TaskDef { Id = "t1", Objective = "MO210.3.1", Text = "Chuyển vùng A3:F18 thành bảng Excel Table kiểu TableStyleMedium2.", I18n = new() { ["en"] = new TaskText { Text = "Convert A3:F18 into an Excel Table with TableStyleMedium2." } } },
                        new TaskDef { Id = "t2", Objective = "MO210.4.1", Text = "Tại ô F19, dùng hàm SUM tính tổng cột Doanh thu.", I18n = new() { ["en"] = new TaskText { Text = "In cell F19, calculate the total Revenue using SUM." } } },
                        new TaskDef { Id = "t3", Objective = "MO210.1.3", Text = "Đóng băng 2 hàng tiêu đề trên cùng của trang tính.", I18n = new() { ["en"] = new TaskText { Text = "Freeze the top 2 header rows of the worksheet." } } }
                    }
                },
                new ProjectDef
                {
                    Id = "p2",
                    Title = "Phân tích nhân sự & lương thưởng",
                    Template = "p2.xlsx",
                    I18n = new() { ["en"] = new ProjectText { Title = "HR & Compensation Analysis" } },
                    Tasks = new()
                    {
                        new TaskDef { Id = "t1", Objective = "MO210.2.2", Text = "Định dạng cột Lương cơ bản theo kiểu Currency không số lẻ.", I18n = new() { ["en"] = new TaskText { Text = "Format Base Salary as Currency with zero decimal places." } } },
                        new TaskDef
                        {
                            Id = "t2",
                            Objective = "MO210.4.2",
                            Text = "Tại trang tính `LuongThuong`, trên cột **Thưởng KPI** (vùng `G4:G28`), hãy viết công thức `IF` kiểm tra nếu điểm KPI ở cột `E` lớn hơn hoặc bằng `85` thì mức thưởng bằng `15%` nhân với **Lương cơ bản** ở cột `D`; ngược lại trả về `0`.\nTiếp theo, sao chép công thức từ ô `G4` xuống toàn bộ các dòng `G5:G28` của bảng nhân sự mà không làm thay đổi màu nền xen kẽ của bảng.\nCuối cùng, tại ô `G29`, dùng hàm `SUM` tính tổng quỹ thưởng KPI của toàn công ty và áp dụng định dạng số `Accounting` không có chữ số thập phân.",
                            I18n = new() { ["en"] = new TaskText { Text = "On worksheet `LuongThuong`, in the **KPI Bonus** column (`G4:G28`), enter an `IF` formula checking whether KPI in column `E` is at least `85` (return `15%` of **Base Salary** in `D`, else `0`).\nFill the formula down `G5:G28` without overwriting banded row formatting.\nFinally, in `G29`, calculate total KPI Bonus with `SUM` and apply `Accounting` format with zero decimal places." } }
                        },
                        new TaskDef { Id = "t3", Objective = "MO210.3.3", Text = "Sắp xếp bảng Lương theo Phòng ban (A-Z) rồi theo Lương giảm dần.", I18n = new() { ["en"] = new TaskText { Text = "Sort table by Department (A-Z) then Salary descending." } } },
                        new TaskDef { Id = "t4", Objective = "MO210.5.1", Text = "Tạo biểu đồ Clustered Column so sánh lương trung bình theo phòng ban.", I18n = new() { ["en"] = new TaskText { Text = "Create a Clustered Column chart comparing average salary by department." } } }
                    }
                },
                new ProjectDef
                {
                    Id = "p3",
                    Title = "Lịch giao hàng kho vận",
                    Template = "p3.xlsx",
                    I18n = new() { ["en"] = new ProjectText { Title = "Logistics Delivery Schedule" } },
                    Tasks = new()
                    {
                        new TaskDef { Id = "t1", Objective = "MO210.1.4", Text = "Thiết lập vùng in A1:G30 vừa khít 1 trang chiều ngang.", I18n = new() { ["en"] = new TaskText { Text = "Set print area A1:G30 to fit 1 page wide." } } }
                    }
                }
            }
        };
    }

    private static void CaptureProofScreenshots(Exam exam, string shotsDir, Action<string, bool, string> assert)
    {
        Directory.CreateDirectory(shotsDir);
        // Project 2 is active (Task 2 = Current + Viewed with a realistic 3-line prompt, Task 1 = Completed, Task 3 = NeedsReview, Task 4 = Unviewed -> ALL 4 statuses visible!)
        var viewed = new[] { "p1:t1", "p1:t2", "p1:t3", "p2:t1", "p2:t2", "p2:t3" };
        var completed = new[] { "p1:t1", "p1:t2", "p2:t1" };
        var flagged = new[] { "p1:t3", "p2:t3" };

        // Shot 1: Shared ExamSummaryDialog (VI, Light, Excel — single native title bar + single X close button, resizable)
        var sumVi = ExamProgressTracker.BuildSummary(
            exam, currentProjectIndex: 1, currentTaskIndex: 1,
            viewed, completed, flagged, "Thời gian còn lại", "00:38:42", english: false);
        var shot1 = Path.Combine(shotsDir, "01_summary_dialog_excel_vi_light.png");
        int visibleWide = 0;
        bool isResizable = false;
        using (var dlg1 = new ExamSummaryDialog(sumVi, "excel", isDark: false, english: false, isAssignment: false))
        {
            dlg1.CreateControl();
            dlg1.SaveProofScreenshot(shot1);
            visibleWide = dlg1.CountFullyVisibleTaskRows();
            isResizable = dlg1.FormBorderStyle == FormBorderStyle.Sizable;
        }
        assert("Proof 1: Captured 01_summary_dialog_excel_vi_light.png (single native title bar, Sizable, >= 4 tasks visible)",
            File.Exists(shot1) && new FileInfo(shot1).Length > 5000 && isResizable && visibleWide >= 4,
            $"resizable={isResizable} visibleTasks={visibleWide} path={shot1}");

        // Shot 2: Narrow & short window (420px logical width × 390px logical height) + English + Dark Mode + Word accent
        var sumEn = ExamProgressTracker.BuildSummary(
            exam, currentProjectIndex: 1, currentTaskIndex: 1,
            viewed, completed, flagged, "Time remaining", "00:38:42", english: true);
        var shot2 = Path.Combine(shotsDir, "02_summary_dialog_narrow_en_dark_filtered.png");
        int visibleNarrowShort = 0;
        using (var dlg2 = new ExamSummaryDialog(sumEn, "word", isDark: true, english: true, isAssignment: false))
        {
            float dpiScale = dlg2.DeviceDpi > 0 ? dlg2.DeviceDpi / 96f : 1f;
            dlg2.Size = new Size((int)Math.Round(420 * dpiScale), (int)Math.Round(400 * dpiScale));
            dlg2.CreateControl();
            // Keep All filter on P2 (4 tasks) first to assert 420x400 shows >= 4 tasks without scrolling!
            dlg2.SaveProofScreenshot(shot2);
            visibleNarrowShort = dlg2.CountFullyVisibleTaskRows();
        }
        assert("Proof 2: Narrow/short 420x400 Summary dialog shows >= 4 full task rows & captured PNG",
            File.Exists(shot2) && new FileInfo(shot2).Length > 5000 && visibleNarrowShort >= 4,
            $"visibleNarrowShort={visibleNarrowShort} path={shot2}");

        // Shot 3: Real WebView2 Desktop Dock (exam-bar.html showing >= 3 lines of question without vertical scrolling + unified 'Kết thúc bài', 'Câu', '⚑')
        var shot3 = Path.Combine(shotsDir, "03_desktop_webview_dock_with_summary_btn.png");
        var (noScroll3Lines, renderedLines, finishText, flagTabOk) = CaptureWebViewDockShot(exam, viewed, completed, flagged, shot3);
        assert("Proof 3: Desktop WebView2 dock renders >= 3 question lines without vertical scroll & unified labels ('Kết thúc bài', 'Câu', '⚑')",
            File.Exists(shot3) && new FileInfo(shot3).Length > 5000 && noScroll3Lines && renderedLines >= 3 && finishText == "Kết thúc bài" && flagTabOk,
            $"noScroll={noScroll3Lines} lines={renderedLines} finish='{finishText}' flagTab={flagTabOk}");

        // Shot 4: Simulated Excel Add-in header + tabs + shared ExamSummaryDialog composite (unified 'Câu', '⚑', 'Kết thúc bài')
        var shot4 = Path.Combine(shotsDir, "04_addin_header_and_summary_vi.png");
        CaptureAddInHeaderAndSummaryComposite(sumVi, shot4);
        assert("Proof 4: Captured 04_addin_header_and_summary_vi.png", File.Exists(shot4) && new FileInfo(shot4).Length > 5000, shot4);
    }

    private static (bool NoScroll, int LineCount, string FinishBtnText, bool FlagTabOk) CaptureWebViewDockShot(
        Exam exam,
        IEnumerable<string> viewed,
        IEnumerable<string> completed,
        IEnumerable<string> flagged,
        string outputPath)
    {
        bool noScroll = false;
        int lineCount = 0;
        string finishText = "";
        bool flagTabOk = false;
        var cacheDir = Path.Combine(Path.GetTempPath(), "CertiLabOverviewShot_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(cacheDir);
        try
        {
            var payload = ExamSessionController.BuildDockStatePayload(
                "excel",
                isDark: false,
                mode: "training",
                clockText: "00:38:42",
                feedbackText: "",
                hintOpen: false,
                exam: exam,
                projIdx: 1,
                activeTab: 2,
                doneTasks: new HashSet<string>(completed),
                flaggedTasks: new HashSet<string>(flagged),
                skippedTasks: new HashSet<string>(),
                viewedTasks: new HashSet<string>(viewed));
            var json = System.Text.Json.JsonSerializer.Serialize(payload);
            var html = AppBrand.LoadUiHtml("exam-bar.html");

            using var host = new Form
            {
                FormBorderStyle = FormBorderStyle.None,
                StartPosition = FormStartPosition.Manual,
                Location = new Point(40, 40),
                ShowInTaskbar = false,
                Opacity = 0.01 // off-focus transparent window still renders WebView2 CapturePreviewAsync cleanly
            };
            float dpiScale = host.DeviceDpi > 0 ? host.DeviceDpi / 96f : 1f;
            int dockW = (int)Math.Round(1366 * dpiScale);
            int dockH = Math.Clamp((int)Math.Round(196 * dpiScale), 170, 300);
            host.Size = new Size(dockW, dockH);

            using var web = new WebView2 { Dock = DockStyle.Fill };
            host.Controls.Add(web);

            host.Shown += async (_, _) =>
            {
                try
                {
                    var env = await CoreWebView2Environment.CreateAsync(null, cacheDir);
                    await web.EnsureCoreWebView2Async(env);
                    var readyTcs = new TaskCompletionSource<bool>();
                    web.CoreWebView2.WebMessageReceived += (_, e) =>
                    {
                        if (e.TryGetWebMessageAsString().Contains("\"ready\""))
                            readyTcs.TrySetResult(true);
                    };
                    web.CoreWebView2.NavigateToString(html);
                    await Task.WhenAny(readyTcs.Task, Task.Delay(8000));
                    await web.CoreWebView2.ExecuteScriptAsync($"window.certilabExamBar({json});");
                    await Task.Delay(250);

                    var rawMetrics = await web.CoreWebView2.ExecuteScriptAsync("""
                        (() => {
                            const b = document.getElementById('dockBody');
                            const q = document.getElementById('qText');
                            const lh = parseFloat(getComputedStyle(b).lineHeight) || 18.4;
                            const qh = q.getBoundingClientRect().height;
                            const tabs = Array.from(document.querySelectorAll('.qtab')).map(x => x.textContent).join('|');
                            return JSON.stringify({
                                clientH: b.clientHeight,
                                scrollH: b.scrollHeight,
                                lines: Math.round(qh / lh),
                                finishText: document.getElementById('btnSubmit').textContent.trim(),
                                tabs: tabs
                            });
                        })()
                    """);
                    var innerJson = System.Text.Json.JsonSerializer.Deserialize<string>(rawMetrics) ?? "{}";
                    using (var doc = System.Text.Json.JsonDocument.Parse(innerJson))
                    {
                        var r = doc.RootElement;
                        int clientH = r.GetProperty("clientH").GetInt32();
                        int scrollH = r.GetProperty("scrollH").GetInt32();
                        lineCount = r.GetProperty("lines").GetInt32();
                        finishText = r.GetProperty("finishText").GetString() ?? "";
                        var tabsStr = r.GetProperty("tabs").GetString() ?? "";
                        noScroll = scrollH <= clientH + 1;
                        flagTabOk = tabsStr.Contains("Câu 3 ⚑") && !tabsStr.Contains("Task") && !tabsStr.Contains("★");
                    }

                    await using var fs = File.Create(outputPath);
                    await web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
                }
                finally
                {
                    host.Close();
                }
            };
            Application.Run(host);
        }
        finally
        {
            try { Directory.Delete(cacheDir, true); } catch { }
        }
        return (noScroll, lineCount, finishText, flagTabOk);
    }

    private static void CaptureAddInHeaderAndSummaryComposite(ExamProgressSummary sum, string outputPath)
    {
        // Renders the exact Add-in header + tab bar + bottom action row (unified 'Câu', '⚑', 'Kết thúc bài')
        // beneath the shared ExamSummaryDialog (single native title bar + single X close button).
        using var dlg = new ExamSummaryDialog(sum, "excel", isDark: false, english: false, isAssignment: false);
        dlg.CreateControl();
        var tmpDlgPng = Path.Combine(Path.GetTempPath(), $"addin_dlg_{Guid.NewGuid():N}.png");
        try
        {
            dlg.SaveProofScreenshot(tmpDlgPng);
            using var dlgImg = Image.FromFile(tmpDlgPng);

            int W = Math.Max(1140, dlgImg.Width + 120);
            int barH = 128;
            int H = dlgImg.Height + barH + 36;
            using var canvas = new Bitmap(W, H);
            using var g = Graphics.FromImage(canvas);
            g.Clear(Color.FromArgb(0xE8, 0xEC, 0xF1));

            // Draw simulated Excel Add-in bottom pane strip at the bottom (exact colors & unified strings of AddIn/ExamPane.cs)
            int paneY = H - barH;
            var green = Color.FromArgb(0x10, 0x7C, 0x41);
            using (var brHeader = new SolidBrush(green))
                g.FillRectangle(brHeader, 0, paneY, W, 40);

            using var fBold = new Font("Segoe UI", 9.5f, FontStyle.Bold);
            using var fBtn = new Font("Segoe UI", 8.8f, FontStyle.Regular);
            var headerLabel = $"Project {sum.CurrentProjectIndex + 1} / {sum.TotalProjects}   ·   {ExamProgressTracker.FormatHeaderProgressLabel(sum, english: false)}";
            TextRenderer.DrawText(g, headerLabel, fBold, new Rectangle(14, paneY, 540, 40), Color.White, green, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, sum.TimeValue, fBold, new Rectangle(W / 2 - 60, paneY, 120, 40), Color.White, green, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            // Right buttons on Add-in header: Tổng quan (3/8) | Làm lại | Lưu | Chấm điểm
            string[] rightBtns = { $"Tổng quan ({sum.CompletedTasks}/{sum.TotalTasks})", "Làm lại", "Lưu", "Chấm điểm" };
            int rx = W - 14;
            for (int i = rightBtns.Length - 1; i >= 0; i--)
            {
                var sz = TextRenderer.MeasureText(g, rightBtns[i], i == 0 ? fBold : fBtn);
                int bw = sz.Width + 18;
                rx -= bw;
                var rBtn = new Rectangle(rx, paneY + 5, bw, 30);
                var btnBg = i == 0 ? Color.White : Color.FromArgb(0x0C, 0x62, 0x33);
                using var bFill = new SolidBrush(btnBg);
                g.FillRectangle(bFill, rBtn);
                using var bPen = new Pen(Color.FromArgb(200, 255, 255, 255));
                g.DrawRectangle(bPen, rBtn);
                TextRenderer.DrawText(g, rightBtns[i], i == 0 ? fBold : fBtn, rBtn, i == 0 ? green : Color.White, btnBg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                rx -= 6;
            }

            // Add-in tab row + action row (unified 'Giới thiệu', 'Câu 1 ✓', 'Câu 2', 'Câu 3 ⚑', 'Câu 4', and 'Kết thúc bài')
            using (var brPane = new SolidBrush(Color.FromArgb(0xF4, 0xF7, 0xF5)))
                g.FillRectangle(brPane, 0, paneY + 40, W, barH - 40);
            var curProj = sum.Projects[sum.CurrentProjectIndex];
            var tabs = new List<(string Text, bool Active)> { ("Giới thiệu", false) };
            for (int i = 0; i < curProj.Tasks.Count; i++)
            {
                var t = curProj.Tasks[i];
                var lbl = $"Câu {i + 1}" + (t.IsCompleted ? " ✓" : "") + (t.IsFlagged ? " ⚑" : "");
                tabs.Add((lbl, t.IsCurrentTask));
            }
            int tx = (W - tabs.Count * 96) / 2;
            foreach (var tb in tabs)
            {
                var tRect = new Rectangle(tx, paneY + 47, 90, 28);
                var tabBg = tb.Active ? green : Color.FromArgb(0xE2, 0xE8, 0xE4);
                using var tbBr = new SolidBrush(tabBg);
                g.FillRectangle(tbBr, tRect);
                TextRenderer.DrawText(g, tb.Text, fBold, tRect, tb.Active ? Color.White : Color.FromArgb(0x11, 0x18, 0x27), tabBg, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                tx += 96;
            }

            // Bottom action buttons strip showing unified 'Câu trước | Đánh dấu xong | Cần xem lại | Câu tiếp | Trợ giúp | Kết thúc bài'
            string[] botBtns = { "Câu trước", "Đánh dấu xong", "Cần xem lại", "Câu tiếp", "Trợ giúp", "Kết thúc bài" };
            int bx = (W - 650) / 2;
            for (int i = 0; i < botBtns.Length; i++)
            {
                var sz = TextRenderer.MeasureText(g, botBtns[i], fBold);
                int bw = sz.Width + 20;
                var bRect = new Rectangle(bx, paneY + 86, bw, 30);
                Color fill = i == 1 ? Color.FromArgb(0x0D, 0x7A, 0x6B)
                           : i == 2 ? Color.FromArgb(0xC2, 0x5E, 0x00)
                           : i == 4 ? Color.FromArgb(0x18, 0x5A, 0xBD)
                           : i == 5 ? green
                           : Color.FromArgb(0xE2, 0xE8, 0xE4);
                Color fg = (i == 0 || i == 3) ? Color.FromArgb(0x11, 0x18, 0x27) : Color.White;
                using var bb = new SolidBrush(fill);
                g.FillRectangle(bb, bRect);
                TextRenderer.DrawText(g, botBtns[i], fBold, bRect, fg, fill, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                bx += bw + (i == 4 ? 18 : 8);
            }

            // Draw the real ExamSummaryDialog centered above the Add-in pane
            int dx = (W - dlgImg.Width) / 2;
            g.DrawImage(dlgImg, dx, 16, dlgImg.Width, dlgImg.Height);
            canvas.Save(outputPath, ImageFormat.Png);
        }
        finally
        {
            try { if (File.Exists(tmpDlgPng)) File.Delete(tmpDlgPng); } catch { }
        }
    }
}
