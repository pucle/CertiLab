using System.Text.Json;
using ExamEngine;

namespace MosPractice.Desktop;

internal sealed class SavedExamSessionDto
{
    public string ExamPath { get; set; } = "";
    public string ExamId { get; set; } = "";
    public string AppKind { get; set; } = "";
    public string Mode { get; set; } = "training";
    public int ProjIdx { get; set; }
    public int ActiveTab { get; set; } = 1;
    public int ElapsedSec { get; set; }
    public int RemainingSec { get; set; }
    public string[] Viewed { get; set; } = Array.Empty<string>();
    public string[] Flagged { get; set; } = Array.Empty<string>();
    public string[] Done { get; set; } = Array.Empty<string>();
    public string[] Skipped { get; set; } = Array.Empty<string>();
    public string WorkBackupDir { get; set; } = "";
    public string SavedAt { get; set; } = "";
}

/// <summary>
/// Shared exam session state serializer and WebView2 dock state builder,
/// usable across BottomExamBarForm, DesktopHomeForm, and CertiLabWebHomeForm.
/// Uses ExamEngine.ExamProgressTracker as the single source of truth shared with Excel-DNA Add-in.
/// </summary>
internal static class ExamSessionController
{
    public static void SaveSessionProgress(
        string sessionPath,
        Exam? exam,
        string currentExamPath,
        string mode,
        int projIdx,
        int activeTab,
        int elapsedSec,
        int remainingSec,
        IEnumerable<string> flaggedTasks,
        IEnumerable<string> doneTasks,
        IEnumerable<string>? viewedTasks = null,
        IEnumerable<string>? skippedTasks = null,
        string appKind = "",
        string workBackupDir = "")
    {
        if (exam == null || string.IsNullOrWhiteSpace(currentExamPath)) return;
        try
        {
            var dir = Path.GetDirectoryName(sessionPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var payload = new SavedExamSessionDto
            {
                ExamPath = currentExamPath,
                ExamId = exam.Id,
                AppKind = string.IsNullOrWhiteSpace(appKind) ? exam.App : appKind,
                Mode = mode,
                ProjIdx = projIdx,
                ActiveTab = activeTab,
                ElapsedSec = elapsedSec,
                RemainingSec = remainingSec,
                Viewed = (viewedTasks ?? Array.Empty<string>()).ToArray(),
                Flagged = flaggedTasks.ToArray(),
                Done = doneTasks.ToArray(),
                Skipped = (skippedTasks ?? Array.Empty<string>()).ToArray(),
                WorkBackupDir = workBackupDir,
                SavedAt = DateTime.UtcNow.ToString("O")
            };
            var opts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            var tmp = $"{sessionPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, opts));
            File.Move(tmp, sessionPath, overwrite: true);
        }
        catch { }
    }

    public static SavedExamSessionDto? LoadSavedSession(string sessionPath)
    {
        try
        {
            if (!File.Exists(sessionPath)) return null;
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var dto = JsonSerializer.Deserialize<SavedExamSessionDto>(File.ReadAllText(sessionPath), opts);
            if (dto == null || string.IsNullOrWhiteSpace(dto.ExamPath)) return null;
            return dto;
        }
        catch
        {
            return null;
        }
    }

    public static void ClearSavedSession(string sessionPath)
    {
        ExamLibrary.MarkMigrationItemsHandled("file:saved-session.json");
        try
        {
            var existing = LoadSavedSession(sessionPath);
            if (existing != null && !string.IsNullOrWhiteSpace(existing.WorkBackupDir) && Directory.Exists(existing.WorkBackupDir))
            {
                try { Directory.Delete(existing.WorkBackupDir, recursive: true); } catch { }
            }
        }
        catch { }
        try { if (File.Exists(sessionPath)) File.Delete(sessionPath); } catch { }
    }

    public static object BuildDockStatePayload(
        string appKind,
        bool isDark,
        string mode,
        string clockText,
        string feedbackText,
        bool hintOpen,
        Exam? exam,
        int projIdx,
        int activeTab,
        ISet<string> doneTasks,
        ISet<string> flaggedTasks,
        ISet<string> skippedTasks,
        ISet<string>? viewedTasks = null,
        bool isSubmitting = false,
        int fontPx = 13,
        bool collapsed = false)
    {
        bool en = DesktopStrings.IsEnglish;
        var subj = SubjectTheme.GetSubject(appKind);
        int projCount = exam?.Projects.Count ?? 0;

        ExamProgressSummary? progSummary = null;
        if (exam != null && projCount > 0)
        {
            int curTaskIdx = activeTab > 0 ? activeTab - 1 : -1;
            progSummary = ExamProgressTracker.BuildSummary(
                exam,
                projIdx,
                curTaskIdx,
                viewedTasks,
                doneTasks,
                flaggedTasks,
                mode == "testing"
                    ? (en ? "Time remaining" : "Thời gian còn lại")
                    : (en ? "Time elapsed" : "Thời gian đã làm"),
                clockText,
                en);
        }

        var projWord = en ? "Project" : "Dự án";
        var projLabel = exam != null && progSummary != null
            ? $"{subj.Name.Replace("Microsoft ", "")} {subj.ExamCode} · {projWord} {projIdx + 1}/{projCount} · {ExamProgressTracker.FormatHeaderProgressLabel(progSummary, en, includeWholeExam: false)}"
            : $"{subj.Name.Replace("Microsoft ", "")} {subj.ExamCode}";

        var projLabelCompact = exam != null && progSummary != null
            ? $"{(en ? "P" : "DA")} {projIdx + 1}/{projCount} · {progSummary.Projects[projIdx].CompletedTasks}/{progSummary.Projects[projIdx].TotalTasks}"
            : $"{subj.ExamCode}";

        var summaryBtnLabel = progSummary != null
            ? (en ? $"Summary ({progSummary.CompletedTasks}/{progSummary.TotalTasks})" : $"Tổng quan ({progSummary.CompletedTasks}/{progSummary.TotalTasks})")
            : (en ? "Summary" : "Tổng quan");

        var tabs = new List<object>
        {
            new { index = 0, label = en ? "Overview" : "Giới thiệu", active = activeTab == 0 }
        };
        bool isFlagged = false, isDone = false, isSkipped = false;
        string qText = en
            ? "No exam loaded. Open menu '⋯' -> 'Change exam...' to begin."
            : "Chưa mở đề thi. Bấm menu '⋯' -> 'Đổi đề...' để bắt đầu.";
        string objText = "";
        string hintText = "";
        bool hasHint = false;
        string overviewHtml = "";

        if (exam != null && projIdx >= 0 && projIdx < exam.Projects.Count)
        {
            var proj = exam.Projects[projIdx];
            var taskWord = en ? "Task" : "Câu";
            for (int i = 0; i < proj.Tasks.Count; i++)
            {
                var key = ExamProgressTracker.MakeTaskKey(proj, projIdx, proj.Tasks[i], i);
                var mark = "";
                if (doneTasks.Contains(key)) mark += " ✓";
                if (flaggedTasks.Contains(key)) mark += " ⚑";
                else if (skippedTasks.Contains(key) && !doneTasks.Contains(key)) mark += " ○";
                tabs.Add(new { index = i + 1, label = $"{taskWord} {i + 1}{mark}", active = activeTab == i + 1 });
            }

            if (activeTab == 0)
            {
                var pTitle = ExamProgressTracker.ResolveProjectTitle(proj, projIdx, en);
                var eTitle = ExamProgressTracker.ResolveExamTitle(exam, en);
                overviewHtml = en
                    ? $"<strong>{System.Net.WebUtility.HtmlEncode(eTitle)}</strong><br/>Current project: <strong>{System.Net.WebUtility.HtmlEncode(pTitle)}</strong> ({proj.Tasks.Count} tasks). Select a <strong>Task 1..N</strong> tab to view instructions, or click <strong>Summary</strong> to view overall exam progress."
                    : $"<strong>{System.Net.WebUtility.HtmlEncode(eTitle)}</strong><br/>Dự án hiện tại: <strong>{System.Net.WebUtility.HtmlEncode(pTitle)}</strong> ({proj.Tasks.Count} câu). Chọn tab <strong>Câu 1..N</strong> để xem yêu cầu, hoặc bấm nút <strong>Tổng quan</strong> trên thanh trên để xem tiến độ cả bài.";
            }
            else if (activeTab - 1 < proj.Tasks.Count)
            {
                var task = proj.Tasks[activeTab - 1];
                var key = ExamProgressTracker.MakeTaskKey(proj, projIdx, task, activeTab - 1);
                isFlagged = flaggedTasks.Contains(key);
                isDone = doneTasks.Contains(key);
                isSkipped = skippedTasks.Contains(key);
                qText = en && task.I18n != null && task.I18n.TryGetValue("en", out var tEn) && !string.IsNullOrWhiteSpace(tEn.Text)
                    ? tEn.Text!
                    : task.Text;
                objText = task.Objective ?? "";
                var hints = en && task.I18n != null && task.I18n.TryGetValue("en", out var thEn) && thEn.Hints is { Count: > 0 }
                    ? thEn.Hints
                    : task.Hints;
                hintText = hints?.Count > 0
                    ? string.Join(" ", hints)
                    : (task.Checks.Select(c => c.Hint).FirstOrDefault(h => !string.IsNullOrWhiteSpace(h)) ?? task.Solution ?? "");
                hasHint = !string.IsNullOrWhiteSpace(hintText);
            }
        }

        var modeLabel = mode == "testing" ? "Testing" : mode == "assignment" ? (en ? "Assignment" : "Bài tập") : "Training";
        return new
        {
            app = appKind,
            dark = isDark,
            lang = en ? "en" : "vi",
            projectLabel = projLabel,
            projectLabelCompact = projLabelCompact,
            summaryBtnLabel,
            hasNextProject = exam != null && projIdx + 1 < exam.Projects.Count,
            mode,
            modeLabel,
            clockText,
            objective = objText,
            feedbackText,
            isOverview = activeTab == 0,
            overviewHtml,
            questionText = qText,
            hintText,
            hasHint,
            hintOpen = hintOpen && hasHint,
            isFlagged,
            isDone,
            isSkipped,
            isSubmitting,
            fontPx,
            collapsed,
            tabs
        };
    }
}
