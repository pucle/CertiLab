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
                        new TaskDef { Id = "t2", Objective = "MO210.4.2", Text = "Dùng hàm IF tại cột Thưởng: Đạt KPI thưởng 15%, ngược lại 0%.", I18n = new() { ["en"] = new TaskText { Text = "Use IF in Bonus column: 15% if KPI met, otherwise 0%." } } },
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
        // Project 2 is active (Task 2 = Current + Viewed, Task 1 = Completed, Task 3 = NeedsReview, Task 4 = Unviewed -> ALL 4 statuses visible!)
        var viewed = new[] { "p1:t1", "p1:t2", "p1:t3", "p2:t1", "p2:t2", "p2:t3" };
        var completed = new[] { "p1:t1", "p1:t2", "p2:t1" };
        var flagged = new[] { "p1:t3", "p2:t3" };

        // Shot 1: Shared ExamSummaryDialog (VI, Light, Excel — both P1 and P2 visible so all 4 task statuses show clearly)
        var sumVi = ExamProgressTracker.BuildSummary(
            exam, currentProjectIndex: 1, currentTaskIndex: 1,
            viewed, completed, flagged, "Thời gian còn lại", "00:38:42", english: false);
        var shot1 = Path.Combine(shotsDir, "01_summary_dialog_excel_vi_light.png");
        using (var dlg1 = new ExamSummaryDialog(sumVi, "excel", isDark: false, english: false, isAssignment: false))
        {
            dlg1.CreateControl();
            dlg1.SaveProofScreenshot(shot1);
        }
        assert("Proof 1: Captured 01_summary_dialog_excel_vi_light.png", File.Exists(shot1) && new FileInfo(shot1).Length > 5000, shot1);

        // Shot 2: Narrow window + English + Dark Mode + Word accent + Incomplete filter
        var sumEn = ExamProgressTracker.BuildSummary(
            exam, currentProjectIndex: 1, currentTaskIndex: 1,
            viewed, completed, flagged, "Time remaining", "00:38:42", english: true);
        var shot2 = Path.Combine(shotsDir, "02_summary_dialog_narrow_en_dark_filtered.png");
        using (var dlg2 = new ExamSummaryDialog(sumEn, "word", isDark: true, english: true, isAssignment: false))
        {
            dlg2.Size = new Size(420, 520);
            dlg2.CreateControl();
            dlg2.SetFilter(ExamSummaryFilter.Incomplete);
            dlg2.SaveProofScreenshot(shot2);
        }
        assert("Proof 2: Captured 02_summary_dialog_narrow_en_dark_filtered.png", File.Exists(shot2) && new FileInfo(shot2).Length > 5000, shot2);

        // Shot 3: Real WebView2 Desktop Dock (exam-bar.html showing 'Tổng quan (3/7)' button + 'Giới thiệu' tab 0)
        var shot3 = Path.Combine(shotsDir, "03_desktop_webview_dock_with_summary_btn.png");
        CaptureWebViewDockShot(exam, viewed, completed, flagged, shot3);
        assert("Proof 3: Captured 03_desktop_webview_dock_with_summary_btn.png", File.Exists(shot3) && new FileInfo(shot3).Length > 5000, shot3);

        // Shot 4: Simulated Excel Add-in header + tabs + shared ExamSummaryDialog side-by-side/stacked proof
        var shot4 = Path.Combine(shotsDir, "04_addin_header_and_summary_vi.png");
        CaptureAddInHeaderAndSummaryComposite(sumVi, shot4);
        assert("Proof 4: Captured 04_addin_header_and_summary_vi.png", File.Exists(shot4) && new FileInfo(shot4).Length > 5000, shot4);
    }

    private static void CaptureWebViewDockShot(
        Exam exam,
        IEnumerable<string> viewed,
        IEnumerable<string> completed,
        IEnumerable<string> flagged,
        string outputPath)
    {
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
                Size = new Size(1366, 190),
                ShowInTaskbar = false,
                Opacity = 0.01 // off-focus transparent window still renders WebView2 CapturePreviewAsync cleanly
            };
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
    }

    private static void CaptureAddInHeaderAndSummaryComposite(ExamProgressSummary sum, string outputPath)
    {
        // Renders the exact Add-in header + tab bar layout (with updated unambiguous label & 'Giới thiệu' tab 0 + 'Tổng quan (3/7)' button)
        // beneath the shared ExamSummaryDialog that opens when clicking 'Tổng quan (3/7)' in Excel Add-in.
        using var dlg = new ExamSummaryDialog(sum, "excel", isDark: false, english: false, isAssignment: false);
        dlg.Size = new Size(720, 520);
        dlg.CreateControl();
        var tmpDlgPng = Path.Combine(Path.GetTempPath(), $"addin_dlg_{Guid.NewGuid():N}.png");
        try
        {
            dlg.SaveProofScreenshot(tmpDlgPng);
            using var dlgImg = Image.FromFile(tmpDlgPng);

            int W = 1120;
            int barH = 118;
            int H = dlgImg.Height + barH + 40;
            using var canvas = new Bitmap(W, H);
            using var g = Graphics.FromImage(canvas);
            g.Clear(Color.FromArgb(0xE8, 0xEC, 0xF1));

            // Draw simulated Excel Add-in bottom pane strip at the bottom (exact colors & strings of AddIn/ExamPane.cs)
            int paneY = H - barH;
            var green = Color.FromArgb(0x10, 0x7C, 0x41);
            using (var brHeader = new SolidBrush(green))
                g.FillRectangle(brHeader, 0, paneY, W, 42);

            using var fBold = new Font("Segoe UI", 9.8f, FontStyle.Bold);
            using var fBtn = new Font("Segoe UI", 9f, FontStyle.Regular);
            var headerLabel = $"Project {sum.CurrentProjectIndex + 1} / {sum.TotalProjects}   ·   {ExamProgressTracker.FormatHeaderProgressLabel(sum, english: false)}";
            TextRenderer.DrawText(g, headerLabel, fBold, new Rectangle(14, paneY, 520, 42), Color.White, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
            TextRenderer.DrawText(g, sum.TimeValue, fBold, new Rectangle(W / 2 - 60, paneY, 120, 42), Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            // Right buttons on Add-in header: Tổng quan (3/7) | Làm lại | Lưu | Chấm điểm
            string[] rightBtns = { $"Tổng quan ({sum.CompletedTasks}/{sum.TotalTasks})", "Làm lại", "Lưu", "Chấm điểm" };
            int rx = W - 14;
            for (int i = rightBtns.Length - 1; i >= 0; i--)
            {
                var sz = TextRenderer.MeasureText(g, rightBtns[i], i == 0 ? fBold : fBtn);
                int bw = sz.Width + 18;
                rx -= bw;
                var rBtn = new Rectangle(rx, paneY + 6, bw, 30);
                using var bFill = new SolidBrush(i == 0 ? Color.White : Color.FromArgb(0x0C, 0x62, 0x33));
                g.FillRectangle(bFill, rBtn);
                using var bPen = new Pen(Color.FromArgb(200, 255, 255, 255));
                g.DrawRectangle(bPen, rBtn);
                TextRenderer.DrawText(g, rightBtns[i], i == 0 ? fBold : fBtn, rBtn, i == 0 ? green : Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                rx -= 6;
            }

            // Add-in tab row (showing 'Giới thiệu' instead of duplicate 'Tổng quan'!)
            using (var brPane = new SolidBrush(Color.FromArgb(0xF4, 0xF7, 0xF5)))
                g.FillRectangle(brPane, 0, paneY + 42, W, barH - 42);
            var curProj = sum.Projects[sum.CurrentProjectIndex];
            var tabs = new List<(string Text, bool Active)> { ("Giới thiệu", false) };
            for (int i = 0; i < curProj.Tasks.Count; i++)
            {
                var t = curProj.Tasks[i];
                var lbl = $"Task {i + 1}" + (t.IsCompleted ? " ✓" : "") + (t.IsFlagged ? " ★" : "");
                tabs.Add((lbl, t.IsCurrentTask));
            }
            int tx = 260;
            foreach (var tb in tabs)
            {
                var tRect = new Rectangle(tx, paneY + 50, 92, 30);
                using var tbBr = new SolidBrush(tb.Active ? green : Color.FromArgb(0xE2, 0xE8, 0xE4));
                g.FillRectangle(tbBr, tRect);
                TextRenderer.DrawText(g, tb.Text, fBold, tRect, tb.Active ? Color.White : Color.FromArgb(0x11, 0x18, 0x27), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
                tx += 98;
            }

            // Draw the real ExamSummaryDialog centered above the Add-in pane
            int dx = (W - dlgImg.Width) / 2;
            g.DrawImage(dlgImg, dx, 18, dlgImg.Width, dlgImg.Height);
            canvas.Save(outputPath, ImageFormat.Png);
        }
        finally
        {
            try { if (File.Exists(tmpDlgPng)) File.Delete(tmpDlgPng); } catch { }
        }
    }
}
