using System.Text.Json;
using ExamEngine;

internal static class ExamProgressTrackerTests
{
    public static void Run(Action<string, bool, string> assert)
    {
        Console.WriteLine("\n=== 7. Shared ExamProgressTracker & State Persistence Suite ===");

        var exam = new Exam
        {
            Id = "mos-overview-suite",
            Title = "Đề luyện tập tổng hợp",
            I18n = new() { ["en"] = new ExamText { Title = "Comprehensive Practice Exam" } },
            DurationMinutes = 50,
            Projects = new()
            {
                new ProjectDef
                {
                    Id = "p1",
                    Title = "Doanh thu Q1",
                    I18n = new() { ["en"] = new ProjectText { Title = "Q1 Revenue" } },
                    Tasks = new()
                    {
                        new TaskDef { Id = "t1", Text = "Định dạng bảng **Sales** thành `TableStyleMedium2`.", Objective = "MO210.3.1", I18n = new() { ["en"] = new TaskText { Text = "Format **Sales** as `TableStyleMedium2`." } } },
                        new TaskDef { Id = "t2", Text = "Tính trung bình vùng D3:D12 tại ô D13.", Objective = "MO210.4.1", I18n = new() { ["en"] = new TaskText { Text = "Compute AVERAGE of D3:D12 in D13." } } },
                        new TaskDef { Id = "t3", Text = "Đóng băng hàng tiêu đề đầu tiên.", Objective = "MO210.1.3" }
                    }
                },
                new ProjectDef
                {
                    Id = "p2",
                    Title = "Nhân sự",
                    I18n = new() { ["en"] = new ProjectText { Title = "Human Resources" } },
                    Tasks = new()
                    {
                        // Intentionally reuse identical bare task IDs "t1", "t2" to test cross-project isolation!
                        new TaskDef { Id = "t1", Text = "Sắp xếp cột Phòng ban tăng dần.", Objective = "MO210.3.3" },
                        new TaskDef { Id = "t2", Text = "Tạo biểu đồ cột Clustered Column.", Objective = "MO210.5.1" }
                    }
                }
            }
        };

        // 1. Initial state on Project 2 (index 1), Task 1 (index 0): only active task is viewed; default expanded is Project 2 only
        var s0 = ExamProgressTracker.BuildSummary(
            exam,
            currentProjectIndex: 1,
            currentTaskIndex: 0,
            viewedKeys: Array.Empty<string>(),
            completedKeys: Array.Empty<string>(),
            flaggedKeys: Array.Empty<string>(),
            timeLabel: "Thời gian còn lại",
            timeValue: "00:49:10",
            english: false);

        assert("Overview 1: TotalTasks=5, Completed=0, Incomplete=5, Review=0, Unviewed=4 (active task auto-viewed)",
            s0.TotalTasks == 5 && s0.CompletedTasks == 0 && s0.IncompleteTasks == 5 && s0.ReviewTasks == 0 && s0.UnviewedTasks == 4,
            $"total={s0.TotalTasks} done={s0.CompletedTasks} unviewed={s0.UnviewedTasks}");

        assert("Overview 2: DefaultExpanded opens ONLY current project (Project 2)",
            !s0.Projects[0].DefaultExpanded && s0.Projects[1].DefaultExpanded && s0.Projects[1].Tasks[0].IsCurrentTask,
            $"p1Exp={s0.Projects[0].DefaultExpanded} p2Exp={s0.Projects[1].DefaultExpanded}");

        // 2. All 4 statuses + composite key isolation (marking p1:t1 completed must NOT affect p2:t1!)
        var viewed = new HashSet<string> { "p1:t1", "p1:t2", "p2:t1" };
        var completed = new HashSet<string> { "p1:t1" };
        var flagged = new HashSet<string> { "p2:t1" };

        var s1 = ExamProgressTracker.BuildSummary(
            exam,
            currentProjectIndex: 0,
            currentTaskIndex: 1, // p1:t2 is current & viewed
            viewedKeys: viewed,
            completedKeys: completed,
            flaggedKeys: flagged,
            timeLabel: "Thời gian còn lại",
            timeValue: "00:35:00",
            english: false);

        var p1t1 = s1.Projects[0].Tasks[0];
        var p1t2 = s1.Projects[0].Tasks[1];
        var p1t3 = s1.Projects[0].Tasks[2];
        var p2t1 = s1.Projects[1].Tasks[0];
        var p2t2 = s1.Projects[1].Tasks[1];

        assert("Overview 3: 4 distinct statuses with both symbol and text (Completed, Viewed+Current, Unviewed, NeedsReview)",
            p1t1.Status == ExamTaskProgressStatus.Completed && p1t1.StatusSymbol == "✓" && p1t1.StatusLabel == "Đã xong" &&
            p1t2.Status == ExamTaskProgressStatus.Viewed && p1t2.IsCurrentTask && p1t2.StatusSymbol == "●" && p1t2.StatusLabel == "Đã xem" && p1t2.CurrentBadgeText.Contains("Đang làm") &&
            p1t3.Status == ExamTaskProgressStatus.Unviewed && p1t3.StatusSymbol == "○" && p1t3.StatusLabel == "Chưa xem" &&
            p2t1.Status == ExamTaskProgressStatus.NeedsReview && p2t1.StatusSymbol == "⚑" && p2t1.StatusLabel == "Cần xem lại" && !p2t1.IsCompleted &&
            p2t2.Status == ExamTaskProgressStatus.Unviewed,
            $"p1t1={p1t1.Status}/{p1t1.StatusLabel}, p1t2={p1t2.Status}/{p1t2.CurrentBadgeText}, p1t3={p1t3.Status}, p2t1={p2t1.Status}");

        assert("Overview 4: Per-project and whole-exam counters accurate & unambiguous header label",
            s1.CompletedTasks == 1 && s1.IncompleteTasks == 4 && s1.ReviewTasks == 1 && s1.UnviewedTasks == 2 &&
            s1.Projects[0].CompletedTasks == 1 && s1.Projects[0].TotalTasks == 3 &&
            s1.Projects[1].CompletedTasks == 0 && s1.Projects[1].ReviewTasks == 1 &&
            ExamProgressTracker.FormatHeaderProgressLabel(s1, english: false) == "Xong (project): 1/3 · Cả bài: 1/5",
            ExamProgressTracker.FormatHeaderProgressLabel(s1, english: false));

        // 3. Filter modes: All / Incomplete / NeedsReview
        var p1Incomplete = s1.Projects[0].FilterTasks(ExamSummaryFilter.Incomplete);
        var p1Review = s1.Projects[0].FilterTasks(ExamSummaryFilter.NeedsReview);
        var p2Review = s1.Projects[1].FilterTasks(ExamSummaryFilter.NeedsReview);
        assert("Overview 5: Filters All / Incomplete / NeedsReview return exact matching tasks",
            s1.Projects[0].FilterTasks(ExamSummaryFilter.All).Count == 3 &&
            p1Incomplete.Count == 2 && p1Incomplete.All(t => t.Key != "p1:t1") &&
            p1Review.Count == 0 &&
            p2Review.Count == 1 && p2Review[0].Key == "p2:t1",
            $"p1Inc={p1Incomplete.Count}, p2Rev={p2Review.Count}");

        // 4. English localization + Finish confirmation includes exact unfinished count
        var sEn = ExamProgressTracker.BuildSummary(
            exam, 0, 1, viewed, completed, flagged, "Time remaining", "00:35:00", english: true);
        var confirmVi = ExamProgressTracker.BuildFinishConfirmationMessage(s1, isAssignment: false, english: false);
        var confirmEn = ExamProgressTracker.BuildFinishConfirmationMessage(sEn, isAssignment: false, english: true);
        assert("Overview 6: VI/EN localization & Finish confirmation explicitly states unfinished task count (4)",
            sEn.ExamTitle == "Comprehensive Practice Exam" &&
            sEn.Projects[0].Tasks[0].StatusLabel == "Completed" &&
            confirmVi.Contains("4 câu CHƯA đánh dấu xong") &&
            confirmEn.Contains("4 task(s) NOT marked as completed"),
            confirmVi);

        // 5. Persistence & restoration across SessionState JSON (including legacy bare key migration without cross-project leakage!)
        var legacySt = new SessionState
        {
            ProjectIndex = 1,
            TaskIndex = 1,
            Completed = new List<string> { "t1", "p2:t2" }, // "t1" legacy bare key -> maps only to p1:t1, NOT p2:t1!
            Flagged = new List<string> { "p2:t1" },
            Viewed = new List<string> { "p1:t2" },
            TaskSeconds = new Dictionary<string, double> { ["p1:t3"] = 12.5 }
        };
        var json = JsonSerializer.Serialize(legacySt, ExamJson.Write);
        var restoredSt = JsonSerializer.Deserialize<SessionState>(json, ExamJson.Read)!;
        var restDone = ExamProgressTracker.NormalizeKeys(exam, restoredSt.Completed);
        var restFlag = ExamProgressTracker.NormalizeKeys(exam, restoredSt.Flagged);
        var restView = ExamProgressTracker.InferViewedKeys(
            exam, restoredSt.Viewed, restDone, restFlag, restoredSt.TaskSeconds, restoredSt.ProjectIndex, restoredSt.TaskIndex);

        var sRestored = ExamProgressTracker.BuildSummary(
            exam, restoredSt.ProjectIndex, restoredSt.TaskIndex, restView, restDone, restFlag, "Time", "00:20:00", english: false);
        assert("Overview 7: SessionState round-trip preserves Viewed/Completed/Flagged & upgrades legacy bare keys safely",
            sRestored.CompletedTasks == 2 &&
            restDone.Contains("p1:t1") && restDone.Contains("p2:t2") && !restDone.Contains("p2:t1") &&
            sRestored.ReviewTasks == 1 && restFlag.Contains("p2:t1") &&
            sRestored.UnviewedTasks == 0 &&
            sRestored.Projects[1].Tasks[1].IsCurrentTask,
            $"done={string.Join(",", restDone)} unviewed={sRestored.UnviewedTasks}");
    }
}
