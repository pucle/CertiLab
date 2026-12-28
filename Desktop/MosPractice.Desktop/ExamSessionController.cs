using System.Text.Json;
using ExamEngine;

namespace MosPractice.Desktop;

/// <summary>
/// Shared exam session state serializer and WebView2 dock state builder,
/// usable across BottomExamBarForm, DesktopHomeForm, and CertiLabWebHomeForm.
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
        IEnumerable<string> doneTasks)
    {
        if (exam == null || string.IsNullOrWhiteSpace(currentExamPath)) return;
        try
        {
            var dir = Path.GetDirectoryName(sessionPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var payload = new
            {
                examPath = currentExamPath,
                examId = exam.Id,
                mode,
                projIdx,
                activeTab,
                elapsedSec,
                remainingSec,
                flagged = flaggedTasks.ToArray(),
                done = doneTasks.ToArray(),
                savedAt = DateTime.UtcNow.ToString("O")
            };
            var tmp = $"{sessionPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload));
            File.Move(tmp, sessionPath, overwrite: true);
        }
        catch { }
    }

    public static void ClearSavedSession(string sessionPath)
    {
        ExamLibrary.MarkMigrationItemsHandled("file:saved-session.json");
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
        bool isSubmitting = false)
    {
        var subj = SubjectTheme.GetSubject(appKind);
        int projCount = exam?.Projects.Count ?? 0;
        var projLabel = exam != null
            ? $"{subj.Name.Replace("Microsoft ", "")} {subj.ExamCode} · Dự án {projIdx + 1}/{projCount}"
            : $"{subj.Name.Replace("Microsoft ", "")} {subj.ExamCode}";

        var tabs = new List<object>
        {
            new { index = 0, label = "Tổng quan", active = activeTab == 0 }
        };
        bool isFlagged = false, isDone = false, isSkipped = false;
        string qText = "Chưa mở đề thi. Bấm menu '⋯' -> 'Đổi đề...' để bắt đầu.";
        string objText = "";
        string hintText = "";
        string overviewHtml = "";

        if (exam != null && projIdx >= 0 && projIdx < exam.Projects.Count)
        {
            var proj = exam.Projects[projIdx];
            for (int i = 0; i < proj.Tasks.Count; i++)
            {
                var key = $"{proj.Id}:{proj.Tasks[i].Id}";
                var mark = doneTasks.Contains(key) ? " ✓" : flaggedTasks.Contains(key) ? " ⚑" : skippedTasks.Contains(key) ? " ○" : "";
                tabs.Add(new { index = i + 1, label = $"Câu {i + 1}{mark}", active = activeTab == i + 1 });
            }

            if (activeTab == 0)
            {
                overviewHtml = $"<strong>{System.Net.WebUtility.HtmlEncode(exam.Title)}</strong><br/>"
                    + $"Dự án hiện tại: <strong>{System.Net.WebUtility.HtmlEncode(proj.Title)}</strong> ({proj.Tasks.Count} câu). "
                    + "Chọn tab <strong>Câu 1..N</strong> để xem yêu cầu.";
            }
            else if (activeTab - 1 < proj.Tasks.Count)
            {
                var task = proj.Tasks[activeTab - 1];
                var key = $"{proj.Id}:{task.Id}";
                isFlagged = flaggedTasks.Contains(key);
                isDone = doneTasks.Contains(key);
                isSkipped = skippedTasks.Contains(key);
                qText = task.Text;
                objText = task.Objective ?? "";
                hintText = task.Hints?.Count > 0 ? string.Join(" ", task.Hints) : (task.Solution ?? "");
            }
        }

        var modeLabel = mode == "testing" ? "Testing" : mode == "assignment" ? "Bài tập" : "Training";
        return new
        {
            app = appKind,
            dark = isDark,
            projectLabel = projLabel,
            mode,
            modeLabel,
            clockText,
            objective = objText,
            feedbackText,
            isOverview = activeTab == 0,
            overviewHtml,
            questionText = qText,
            hintText,
            hintOpen,
            isFlagged,
            isDone,
            isSkipped,
            isSubmitting,
            tabs
        };
    }
}
