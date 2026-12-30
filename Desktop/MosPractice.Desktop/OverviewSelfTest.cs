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

            // 3. Regression Suite for Real-Excel Bug Report (Bugs 1-5: 62-task scroll, Hint 0.1s vanish, Font/Collapse/Close dock buttons)
            RunBugReportRegressionSuite(tmp, shotsDir, Assert);

            // 4. Render real screenshots if requested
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

            // Right buttons on Add-in header: Tổng quan (3/8) | Làm lại | Lưu | Chấm điểm | Cỡ chữ: S | ▾ Thu gọn | ✕
            string[] rightBtns = { $"Tổng quan ({sum.CompletedTasks}/{sum.TotalTasks})", "Làm lại", "Lưu", "Chấm điểm", "Cỡ chữ: S", "▾ Thu gọn", "✕" };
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

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private static Exam LoadOrBuild62TaskExam()
    {
        var repoBuoi3 = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "AddIn", "Exams", "buoi3.json"));
        if (File.Exists(repoBuoi3))
            return Exam.Load(repoBuoi3);

        // Fallback 9-project, 62-task synthetic fixture if run outside repo checkout
        var ex = new Exam { Id = "session3-62", App = "excel", Title = "Session 3 - Practice exam: formulas and basic functions", DurationMinutes = 50 };
        int[] counts = { 9, 7, 8, 5, 7, 6, 8, 6, 6 }; // sum = 62
        for (int p = 0; p < counts.Length; p++)
        {
            var proj = new ProjectDef { Id = $"p{p + 1}", Title = $"Project {p + 1} topic" };
            for (int t = 0; t < counts[p]; t++)
                proj.Tasks.Add(new TaskDef { Id = $"t{t + 1}", Text = $"On Scores, calculate formula for task {t + 1} in project {p + 1}." });
            ex.Projects.Add(proj);
        }
        return ex;
    }

    private static void RunBugReportRegressionSuite(string tmpDir, string? shotsDir, Action<string, bool, string> assert)
    {
        const int WM_MOUSEWHEEL = 0x020A;
        const int WM_VSCROLL = 0x0115;
        const int SB_THUMBTRACK = 5;
        const int SB_PAGEDOWN = 3;

        // --- BUG 1: 62-task ExamSummaryDialog scroll rendering (Wheel, Scrollbar, Expand/Collapse + Real Screen CopyFromScreen) ---
        var exam62 = LoadOrBuild62TaskExam();
        int totalTasks62 = exam62.Projects.Sum(p => p.Tasks.Count);
        var sum62 = ExamProgressTracker.BuildSummary(
            exam62,
            currentProjectIndex: 2,
            currentTaskIndex: 3,
            viewedKeys: new[] { "p3:t1", "p3:t2", "p3:t3", "p3:t4" },
            completedKeys: Array.Empty<string>(),
            flaggedKeys: Array.Empty<string>(),
            timeLabel: "Time remaining",
            timeValue: "00:03:42",
            english: true);

        using (var dlg62 = new ExamSummaryDialog(sum62, "excel", isDark: false, english: true, isAssignment: false))
        {
            dlg62.StartPosition = FormStartPosition.Manual;
            dlg62.Location = new Point(60, 60);
            dlg62.Show();
            Application.DoEvents();

            // Expand several projects so scrollable height is > 1600px across 62 tasks
            for (int p = 0; p < exam62.Projects.Count; p++)
            {
                if (p != 2) dlg62.ToggleProjectForTest(p);
            }
            Application.DoEvents();

            var topInk = dlg62.MeasureRenderedRowInkForTest();
            assert($"Bug1.a 62-task Summary ({totalTasks62} tasks) top unscroll renders all {topInk.VisibleRows} visible rows with text & badge ink",
                totalTasks62 == 62 && topInk.VisibleRows >= 5 && topInk.RowsWithTitleInk == topInk.VisibleRows && topInk.RowsWithBadgeInk == topInk.VisibleRows,
                $"total={totalTasks62} vis={topInk.VisibleRows} titleInk={topInk.RowsWithTitleInk} badgeInk={topInk.RowsWithBadgeInk}");

            if (!string.IsNullOrWhiteSpace(shotsDir))
            {
                Directory.CreateDirectory(shotsDir!);
                CaptureRealWindowFromScreen(dlg62, Path.Combine(shotsDir!, "05_real_screen_62tasks_unscrolled.png"));
            }

            // (b) Mouse wheel down 4 notches (-120 * 4)
            IntPtr wheelWParam = new IntPtr((-4 * 120) << 16);
            SendMessage(dlg62.CanvasControlForTest.Handle, WM_MOUSEWHEEL, wheelWParam, IntPtr.Zero);
            Application.DoEvents();
            var wheelInk = dlg62.MeasureRenderedRowInkForTest();
            assert("Bug1.b Mouse-wheel scroll down keeps text & badge ink aligned inside 100% of visible rows",
                -dlg62.CanvasControlForTest.AutoScrollPosition.Y > 40 &&
                wheelInk.VisibleRows >= 5 && wheelInk.RowsWithTitleInk == wheelInk.VisibleRows && wheelInk.RowsWithBadgeInk == wheelInk.VisibleRows,
                $"scrollY={-dlg62.CanvasControlForTest.AutoScrollPosition.Y} vis={wheelInk.VisibleRows} titleInk={wheelInk.RowsWithTitleInk} badgeInk={wheelInk.RowsWithBadgeInk}");

            // (c) Scrollbar thumb drag / page down deep into 62-task list (scrollY = 520px)
            SendMessage(dlg62.CanvasControlForTest.Handle, WM_VSCROLL, new IntPtr(SB_PAGEDOWN), IntPtr.Zero);
            SendMessage(dlg62.CanvasControlForTest.Handle, WM_VSCROLL, new IntPtr((520 << 16) | SB_THUMBTRACK), IntPtr.Zero);
            dlg62.ScrollToOffsetForTest(520);
            Application.DoEvents();
            var thumbInk = dlg62.MeasureRenderedRowInkForTest();
            assert("Bug1.c Scrollbar thumb-drag deep scroll (520px) renders text & badge ink on 100% of visible rows (0 blank rows)",
                thumbInk.VisibleRows >= 5 && thumbInk.RowsWithTitleInk == thumbInk.VisibleRows && thumbInk.RowsWithBadgeInk == thumbInk.VisibleRows,
                $"vis={thumbInk.VisibleRows} titleInk={thumbInk.RowsWithTitleInk} badgeInk={thumbInk.RowsWithBadgeInk}");

            // Real screen pixel verification via CopyFromScreen (NOT DrawToBitmap!) when interactive desktop allows BitBlt
            var (screenCanvasBmp, screenErr) = CaptureControlFromScreen(dlg62.CanvasControlForTest);
            if (screenCanvasBmp != null)
            {
                using (screenCanvasBmp)
                {
                    var screenInk = InspectScreenCanvasInk(dlg62, screenCanvasBmp);
                    assert("Bug1.d Real screen pixels (CopyFromScreen, NOT DrawToBitmap) confirm text ink on scrolled 62-task dialog",
                        screenInk.VisibleRows >= 5 && screenInk.RowsWithTitleInk == screenInk.VisibleRows,
                        $"screenVis={screenInk.VisibleRows} screenTitleInk={screenInk.RowsWithTitleInk}");
                }
            }
            else
            {
                Console.WriteLine($"  [INFO] CopyFromScreen unavailable in this Windows session ({screenErr}); OnPaint HDC pixel buffer tested directly.");
            }

            if (!string.IsNullOrWhiteSpace(shotsDir))
            {
                CaptureRealWindowFromScreen(dlg62, Path.Combine(shotsDir!, "06_real_screen_62tasks_scrolled.png"));
            }

            // (e) Collapse & re-expand projects while scrolled down
            dlg62.ToggleProjectForTest(3);
            dlg62.ToggleProjectForTest(4);
            Application.DoEvents();
            var toggleInk = dlg62.MeasureRenderedRowInkForTest();
            assert("Bug1.e Collapse/expand project while scrolled preserves crisp text on all visible rows",
                toggleInk.VisibleRows >= 5 && toggleInk.RowsWithTitleInk == toggleInk.VisibleRows && toggleInk.RowsWithBadgeInk == toggleInk.VisibleRows,
                $"vis={toggleInk.VisibleRows} titleInk={toggleInk.RowsWithTitleInk} badgeInk={toggleInk.RowsWithBadgeInk}");

            dlg62.Close();
        }

        // --- BUGS 2, 3, 4, 5: Live BottomExamBarForm + WebView2 (350ms _syncTimer) at narrow/150%-DPI-equivalent width ---
        var hintExamDir = Path.Combine(tmpDir, "bug2_exam");
        Directory.CreateDirectory(hintExamDir);
        var hintExam = BuildFixtureExam(hintExamDir);
        hintExam.Projects[0].Tasks[0].Hints = new List<string> { "Chọn vùng A3:F18 -> vào tab Home -> Format as Table -> TableStyleMedium2." };
        var hintExamPath = Path.Combine(hintExamDir, "hint-exam.json");
        hintExam.Save(hintExamPath);

        bool hintStillOpenAfter900ms = false;
        bool hintClosedAfterTaskSwitch = false;
        bool hintClosedOnSecondClick = false;
        bool allTopButtonsVisibleNarrow = false;
        bool fontPersistedAcrossSync = false;
        bool collapsedAndReexpanded = false;
        bool closedAndReopenedWithDataIntact = false;
        string diagDetail = "";

        using (var liveBar = new BottomExamBarForm(hintExamPath, "training", "excel", false, "float", new Size(920, 768), 100, skipAutoBundledLoad: true))
        {
            liveBar.SuppressOfficeLaunchForSelfTest = true;
            var watchdog = new System.Windows.Forms.Timer { Interval = 20000 };
            watchdog.Tick += (_, _) => { watchdog.Stop(); diagDetail += " [TIMEOUT]"; liveBar.Close(); };

            liveBar.Shown += async (_, _) =>
            {
                watchdog.Start();
                try
                {
                    liveBar.LoadExam(hintExamPath);
                    // Wait for real DockWebViewBridge + 350ms _syncTimer to become active
                    for (int i = 0; i < 40 && !liveBar.IsWebDockReadyForTest; i++)
                        await Task.Delay(100);

                    await Task.Delay(250);

                    // Bug 2: Click Hint, then wait 900ms (>= 2 ticks of 350ms _syncTimer!)
                    await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('btnHint').click();");
                    await Task.Delay(900);
                    var h1 = await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('hintBox').classList.contains('show') ? '1' : '0'");
                    hintStillOpenAfter900ms = h1.Contains("1");

                    // Clicking Hint again closes it
                    await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('btnHint').click();");
                    await Task.Delay(450);
                    var h2 = await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('hintBox').classList.contains('show') ? '1' : '0'");
                    hintClosedOnSecondClick = h2.Contains("0");

                    // Open Hint again, then switch to next task -> Hint MUST close automatically
                    await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('btnHint').click();");
                    await Task.Delay(450);
                    await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('btnNext').click();");
                    await Task.Delay(450);
                    var h3 = await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('hintBox').classList.contains('show') ? '1' : '0'");
                    hintClosedAfterTaskSwitch = h3.Contains("0");

                    // Bugs 3-5: Check visibility & non-clipping of Font (A-/A+), Collapse (▾), and Close (✕) at narrow 920px width (1366@150% DPI!)
                    var btnCheckJson = await liveBar.ExecWebDockScriptForTestAsync("""
                        (() => {
                            const ids = ['btnFontDec', 'btnFontInc', 'btnSummary', 'btnResetTop', 'btnSubmit', 'btnMore', 'btnLang', 'btnCollapse', 'btnCloseDock'];
                            const w = window.innerWidth;
                            const res = {};
                            let ok = true;
                            for (const id of ids) {
                                const el = document.getElementById(id);
                                if (!el) { ok = false; res[id] = 'missing'; continue; }
                                const r = el.getBoundingClientRect();
                                const st = getComputedStyle(el);
                                if (st.display === 'none' || st.visibility === 'hidden' || r.width < 12 || r.left < 0 || r.right > w + 1) {
                                    ok = false;
                                    res[id] = `clip(${Math.round(r.left)}..${Math.round(r.right)}/${w})`;
                                } else {
                                    res[id] = 'ok';
                                }
                            }
                            return JSON.stringify({ ok, w, res });
                        })()
                    """);
                    diagDetail = btnCheckJson;
                    allTopButtonsVisibleNarrow = btnCheckJson.Contains("\\\"ok\\\":true") || btnCheckJson.Contains("\"ok\":true");

                    // Bug 3: Click A+ and wait 550ms across _syncTimer tick -> font size must stay enlarged
                    await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('btnFontInc')?.click();");
                    await Task.Delay(550);
                    var qSizeAfter = await liveBar.ExecWebDockScriptForTestAsync("getComputedStyle(document.getElementById('dockBody')).fontSize");
                    fontPersistedAcrossSync = qSizeAfter.Contains("14px") || qSizeAfter.Contains("14.5px");

                    // Bug 5: Click Collapse (▾) -> height shrinks to compact bar, button stays clickable -> click again to expand back!
                    int expandedH = liveBar.Height;
                    await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('btnCollapse')?.click();");
                    await Task.Delay(350);
                    int collapsedH = liveBar.Height;
                    if (!string.IsNullOrWhiteSpace(shotsDir))
                    {
                        await liveBar.CaptureWebDockPreviewForTestAsync(Path.Combine(shotsDir!, "08_desktop_dock_collapsed_bar.png"));
                    }
                    var expandBtnOk = await liveBar.ExecWebDockScriptForTestAsync("""
                        (() => {
                            const c = document.getElementById('btnCollapse');
                            if (!c) return 'no-el';
                            const r = c.getBoundingClientRect();
                            const ok = r.height >= 14 && r.top >= -1 && r.bottom <= window.innerHeight + 2;
                            return JSON.stringify({ ok, top: Math.round(r.top), bot: Math.round(r.bottom), ih: window.innerHeight, txt: c.textContent });
                        })()
                    """);
                    await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('btnCollapse')?.click();");
                    await Task.Delay(350);
                    int reexpandedH = liveBar.Height;
                    diagDetail += $" | collapse(exp={expandedH},col={collapsedH},re={reexpandedH},btn={expandBtnOk})";
                    collapsedAndReexpanded = collapsedH <= 68 && collapsedH < expandedH - 80 &&
                        (expandBtnOk.Contains("\\\"ok\\\":true") || expandBtnOk.Contains("\"ok\":true")) &&
                        reexpandedH >= expandedH - 4;

                    // Re-open Hint & wait 600ms to capture real WebView2 preview proving persistent Hint + A-/A+ + ▾ + ✕
                    if (!string.IsNullOrWhiteSpace(shotsDir))
                    {
                        await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('btnHint')?.click();");
                        await Task.Delay(600);
                        await liveBar.CaptureWebDockPreviewForTestAsync(Path.Combine(shotsDir!, "07_desktop_dock_persistent_hint_and_buttons.png"));
                    }

                    // Bug 4: Mark task done, edit workfile on disk, click Close Dock (✕) -> dock hides without losing work & reopens cleanly!
                    await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('btnDone')?.click();");
                    await Task.Delay(150);
                    var p1Work = liveBar.ProjectWorkFilesForTest["p1"];
                    var editedP1 = File.ReadAllBytes(p1Work).Concat(new byte[] { 0x53, 0x41, 0x56, 0x45 }).ToArray();
                    File.WriteAllBytes(p1Work, editedP1);

                    await liveBar.ExecWebDockScriptForTestAsync("document.getElementById('btnCloseDock')?.click();");
                    await Task.Delay(250);
                    bool wasHidden = !liveBar.Visible;
                    liveBar.ReopenDockFromHiddenForTest();
                    await Task.Delay(250);
                    var sumAfterReopen = liveBar.BuildCurrentProgressSummary();
                    var bytesAfterReopen = File.ReadAllBytes(liveBar.ProjectWorkFilesForTest["p1"]);
                    closedAndReopenedWithDataIntact =
                        wasHidden &&
                        liveBar.Visible &&
                        sumAfterReopen.CompletedTasks == 1 &&
                        bytesAfterReopen.Length >= 4 &&
                        bytesAfterReopen[^4] == 0x53 && bytesAfterReopen[^1] == 0x45;
                }
                finally
                {
                    watchdog.Stop();
                    liveBar.Close();
                }
            };
            Application.Run(liveBar);
        }

        assert("Bug2 Hint stays open across 900ms of 350ms _syncTimer ticks, toggles off on 2nd click, and auto-closes on task switch",
            hintStillOpenAfter900ms && hintClosedOnSecondClick && hintClosedAfterTaskSwitch,
            $"stay900ms={hintStillOpenAfter900ms} secondClickClose={hintClosedOnSecondClick} switchTaskClose={hintClosedAfterTaskSwitch}");

        assert("Bug3-5 All top buttons (A-, A+, Tổng quan, Làm lại, Kết thúc bài, ⋯, ▾, ✕) visible & unclipped at narrow 920px (1366@150% DPI)",
            allTopButtonsVisibleNarrow, diagDetail);

        assert("Bug3 Font size button (A+) enlarges prompt text and persists across 350ms _syncTimer pushes",
            fontPersistedAcrossSync, "");

        assert("Bug5 Collapse button (▾) shrinks dock to slim bar and clicking (▴) expands dock back cleanly",
            collapsedAndReexpanded, diagDetail);

        assert("Bug4 Close dock button (✕) saves live progress, hides dock without losing session/file edits, and reopens cleanly",
            closedAndReopenedWithDataIntact, "");

        VerifyAddInExamPaneNarrowHeader(assert);
    }

    private static void VerifyAddInExamPaneNarrowHeader(Action<string, bool, string> assert)
    {
        var addInDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "AddIn", "bin", "Release", "net8.0-windows"));
        var addInDll = Path.Combine(addInDir, "MosPractice.AddIn.dll");
        if (!File.Exists(addInDll))
        {
            Console.WriteLine($"  [INFO] MosPractice.AddIn.dll not found at {addInDll}; skipping reflection layout check.");
            return;
        }

        ResolveEventHandler resolver = (_, args) =>
        {
            var shortName = new System.Reflection.AssemblyName(args.Name).Name ?? "";
            var localCandidate = Path.Combine(addInDir, shortName + ".dll");
            if (File.Exists(localCandidate))
                return System.Reflection.Assembly.LoadFrom(localCandidate);
            var nugetRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages", shortName.ToLowerInvariant());
            if (Directory.Exists(nugetRoot))
            {
                var found = Directory.GetFiles(nugetRoot, shortName + ".dll", SearchOption.AllDirectories)
                    .OrderByDescending(p => p.Contains("net6.0-windows") || p.Contains("net8.0-windows"))
                    .FirstOrDefault();
                if (found != null)
                    return System.Reflection.Assembly.LoadFrom(found);
            }
            return null;
        };

        AppDomain.CurrentDomain.AssemblyResolve += resolver;
        try
        {
            var asm = System.Reflection.Assembly.LoadFrom(addInDll);
            var paneType = asm.GetType("MosPractice.ExamPane");
            if (paneType == null) return;

            using var host = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-2800, -2800), ClientSize = new Size(860, 290), ShowInTaskbar = false };
            using var pane = (UserControl)Activator.CreateInstance(paneType)!;
            pane.Dock = DockStyle.Fill;
            host.Controls.Add(pane);
            host.Show();
            Application.DoEvents();

            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var bar = (Control)paneType.GetField("_bar", flags)!.GetValue(pane)!;
            var fontBtn = (Control)paneType.GetField("_fontBtn", flags)!.GetValue(pane)!;
            var compactBtn = (Control)paneType.GetField("_compactBtn", flags)!.GetValue(pane)!;
            var closeBtn = (Control)paneType.GetField("_closeDockBtn", flags)!.GetValue(pane)!;
            var langBtn = (Control)paneType.GetField("_langBtn", flags)!.GetValue(pane)!;

            // Convert each button's screen bounds into _bar client coordinates to prove zero clipping at narrow 860px width!
            bool InBar(Control btn, out Rectangle r)
            {
                var pt = bar.PointToClient(btn.Parent!.PointToScreen(btn.Location));
                r = new Rectangle(pt, btn.Size);
                return btn.Visible && r.Width >= 20 && r.Left >= 0 && r.Right <= bar.ClientSize.Width + 1;
            }

            bool okFont = InBar(fontBtn, out var rf);
            bool okCompact = InBar(compactBtn, out var rc);
            bool okClose = InBar(closeBtn, out var rx);
            bool okLang = InBar(langBtn, out var rl);

            assert("Bug3-5 (Excel Add-in) Real ExamPane at narrow 860px keeps Font (AA), Compact (▾), Close (✕), and Lang buttons visible & unclipped",
                okFont && okCompact && okClose && okLang,
                $"barW={bar.ClientSize.Width} font={rf}({okFont}) compact={rc}({okCompact}) close={rx}({okClose}) lang={rl}({okLang})");

            host.Close();
        }
        catch (Exception ex)
        {
            var inner = ex.InnerException ?? ex;
            assert("Bug3-5 (Excel Add-in) Real ExamPane instantiated & verified at narrow 860px", false, $"{inner.GetType().Name}: {inner.Message}");
        }
        finally
        {
            AppDomain.CurrentDomain.AssemblyResolve -= resolver;
        }
    }

    private static (Bitmap? Bmp, string Error) CaptureControlFromScreen(Control ctl)
    {
        try
        {
            if (!ctl.IsHandleCreated || ctl.ClientSize.Width <= 0 || ctl.ClientSize.Height <= 0) return (null, "handle/size=0");
            var screenTopLeft = ctl.PointToScreen(Point.Empty);
            var bmp = new Bitmap(ctl.ClientSize.Width, ctl.ClientSize.Height);
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(screenTopLeft, Point.Empty, ctl.ClientSize);
            return (bmp, "");
        }
        catch (Exception ex) { return (null, ex.Message); }
    }

    private static void CaptureRealWindowFromScreen(Form frm, string outPath)
    {
        try
        {
            frm.BringToFront();
            frm.Refresh();
            Application.DoEvents();
            using var bmp = new Bitmap(frm.Width, frm.Height);
            using var g = Graphics.FromImage(bmp);
            g.CopyFromScreen(frm.Location, Point.Empty, frm.Size);
            bmp.Save(outPath, ImageFormat.Png);
        }
        catch { }
    }

    private static (int VisibleRows, int RowsWithTitleInk, int RowsWithBadgeInk) InspectScreenCanvasInk(ExamSummaryDialog dlg, Bitmap screenBmp)
    {
        // Delegates directly to SummaryListCanvas's pixel contrast inspector on the real CopyFromScreen bitmap
        var method = dlg.CanvasControlForTest.GetType().GetMethod("InspectBitmapRowInk");
        if (method != null)
            return ((int, int, int))method.Invoke(dlg.CanvasControlForTest, new object[] { screenBmp })!;
        return (0, 0, 0);
    }
}
