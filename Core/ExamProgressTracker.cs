using System.Text.RegularExpressions;

namespace ExamEngine;

public enum ExamTaskProgressStatus
{
    Unviewed = 0,
    Viewed = 1,
    Completed = 2,
    NeedsReview = 3
}

public enum ExamSummaryFilter
{
    All = 0,
    Incomplete = 1,
    NeedsReview = 2
}

public sealed record TaskProgressSummary(
    int ProjectIndex,
    int TaskIndex,
    string Key,
    string NumberLabel,
    string DisplayTitle,
    string Objective,
    ExamTaskProgressStatus Status,
    bool IsViewed,
    bool IsCompleted,
    bool IsFlagged,
    bool IsCurrentTask,
    bool IsProjectLocked,
    string StatusSymbol,
    string StatusLabel,
    string CurrentBadgeText)
{
    public bool MatchesFilter(ExamSummaryFilter filter) => filter switch
    {
        ExamSummaryFilter.Incomplete => !IsCompleted,
        ExamSummaryFilter.NeedsReview => IsFlagged,
        _ => true
    };
}

public sealed record ProjectProgressSummary(
    int ProjectIndex,
    string ProjectId,
    string HeaderTitle,
    string ProgressBadgeText,
    int TotalTasks,
    int CompletedTasks,
    int IncompleteTasks,
    int ReviewTasks,
    int UnviewedTasks,
    bool IsCurrentProject,
    bool IsLocked,
    bool DefaultExpanded,
    IReadOnlyList<TaskProgressSummary> Tasks)
{
    public IReadOnlyList<TaskProgressSummary> FilterTasks(ExamSummaryFilter filter) =>
        filter == ExamSummaryFilter.All ? Tasks : Tasks.Where(t => t.MatchesFilter(filter)).ToList();
}

public sealed record ExamProgressSummary(
    string ExamTitle,
    int CurrentProjectIndex,
    int CurrentTaskIndex,
    int TotalProjects,
    int TotalTasks,
    int CompletedTasks,
    int IncompleteTasks,
    int ReviewTasks,
    int UnviewedTasks,
    int CurrentProjectCompletedTasks,
    int CurrentProjectTotalTasks,
    string TimeLabel,
    string TimeValue,
    IReadOnlyList<ProjectProgressSummary> Projects);

/// <summary>
/// Nguồn dữ liệu và logic trạng thái tiến độ làm bài DUY NHẤT dùng chung cho cả Excel-DNA Add-in và CertiLab Desktop.
/// - Chỉ dựa trên thao tác của người học (Đã xem / Đã xong / Cần xem lại), TUYỆT ĐỐI không nhận hay tiết lộ kết quả chấm đúng/sai.
/// - Khóa chuẩn hóa "{projectId}:{taskId}" chống đụng độ ID giữa các project, đồng thời tự nâng cấp khóa cũ chỉ lưu "{taskId}".
/// </summary>
public static class ExamProgressTracker
{
    private static readonly Regex MarkdownCleanRegex = new(@"(\*\*|`)+", RegexOptions.Compiled);
    private static readonly Regex WhitespaceCollapseRegex = new(@"\s+", RegexOptions.Compiled);

    public static string MakeTaskKey(ProjectDef project, int projectIndex, TaskDef task, int taskIndex)
    {
        var pId = string.IsNullOrWhiteSpace(project.Id) ? $"p{projectIndex + 1}" : project.Id.Trim();
        var tId = string.IsNullOrWhiteSpace(task.Id) ? $"t{taskIndex + 1}" : task.Id.Trim();
        return $"{pId}:{tId}";
    }

    public static string MakeTaskKey(Exam exam, int projectIndex, int taskIndex)
    {
        if (projectIndex < 0 || projectIndex >= exam.Projects.Count) return "";
        var proj = exam.Projects[projectIndex];
        if (taskIndex < 0 || taskIndex >= proj.Tasks.Count) return "";
        return MakeTaskKey(proj, projectIndex, proj.Tasks[taskIndex], taskIndex);
    }

    /// <summary>
    /// Chuẩn hóa tập khóa đã lưu (hỗ trợ cả định dạng mới "p1:t1" lẫn định dạng cũ "t1" trong resume.json cũ).
    /// Nếu khóa trần "t1" xuất hiện ở nhiều project, chỉ ánh xạ vào nơi duy nhất hoặc project đầu tiên để không lan nhầm sang project khác.
    /// </summary>
    public static HashSet<string> NormalizeKeys(Exam? exam, IEnumerable<string>? rawKeys)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (rawKeys == null) return result;
        if (exam == null || exam.Projects.Count == 0)
        {
            foreach (var k in rawKeys)
                if (!string.IsNullOrWhiteSpace(k))
                    result.Add(k.Trim());
            return result;
        }

        var validComposite = new HashSet<string>(StringComparer.Ordinal);
        var bareLookup = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (int pi = 0; pi < exam.Projects.Count; pi++)
        {
            var p = exam.Projects[pi];
            for (int ti = 0; ti < p.Tasks.Count; ti++)
            {
                var t = p.Tasks[ti];
                var ck = MakeTaskKey(p, pi, t, ti);
                validComposite.Add(ck);
                if (!string.IsNullOrWhiteSpace(t.Id))
                {
                    var bare = t.Id.Trim();
                    if (!bareLookup.TryGetValue(bare, out var list))
                    {
                        list = new List<string>();
                        bareLookup[bare] = list;
                    }
                    list.Add(ck);
                }
            }
        }

        foreach (var raw in rawKeys)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.Trim();
            if (trimmed.Contains(':'))
            {
                if (validComposite.Contains(trimmed))
                    result.Add(trimmed);
            }
            else if (bareLookup.TryGetValue(trimmed, out var matches) && matches.Count > 0)
            {
                // Unique bare ID -> exact project; ambiguous bare ID -> project 0 only (prevents cross-project pollution)
                result.Add(matches[0]);
            }
        }
        return result;
    }

    public static HashSet<string> InferViewedKeys(
        Exam? exam,
        IEnumerable<string>? explicitViewed,
        IEnumerable<string>? completed,
        IEnumerable<string>? flagged,
        IReadOnlyDictionary<string, double>? legacyTaskSeconds = null,
        int? activeProjectIndex = null,
        int? activeTaskIndex = null)
    {
        var viewed = NormalizeKeys(exam, explicitViewed);
        foreach (var c in NormalizeKeys(exam, completed)) viewed.Add(c);
        foreach (var f in NormalizeKeys(exam, flagged)) viewed.Add(f);
        if (legacyTaskSeconds != null)
        {
            var fromSecs = legacyTaskSeconds.Where(kv => kv.Value > 0).Select(kv => kv.Key);
            foreach (var s in NormalizeKeys(exam, fromSecs)) viewed.Add(s);
        }
        if (exam != null && activeProjectIndex.HasValue && activeTaskIndex.HasValue && activeTaskIndex.Value >= 0)
        {
            var curKey = MakeTaskKey(exam, activeProjectIndex.Value, activeTaskIndex.Value);
            if (!string.IsNullOrEmpty(curKey)) viewed.Add(curKey);
        }
        return viewed;
    }

    public static string ExtractShortTaskTitle(TaskDef task, int taskIndex, bool english, int maxChars = 84)
    {
        string raw = task.Text ?? "";
        if (english && task.I18n != null &&
            (task.I18n.TryGetValue("en", out var tEn) || task.I18n.TryGetValue("EN", out tEn)) &&
            tEn != null && !string.IsNullOrWhiteSpace(tEn.Text))
        {
            raw = tEn.Text!;
        }
        else if (!english && task.I18n != null &&
                 (task.I18n.TryGetValue("vi", out var tVi) || task.I18n.TryGetValue("VI", out tVi)) &&
                 tVi != null && !string.IsNullOrWhiteSpace(tVi.Text))
        {
            raw = tVi.Text!;
        }

        var clean = MarkdownCleanRegex.Replace(raw, "");
        clean = WhitespaceCollapseRegex.Replace(clean, " ").Trim();
        if (string.IsNullOrWhiteSpace(clean))
            return english ? $"Task {taskIndex + 1}" : $"Câu {taskIndex + 1}";

        if (clean.Length > maxChars)
            clean = clean[..(maxChars - 1)].TrimEnd() + "…";
        return clean;
    }

    public static string ResolveExamTitle(Exam exam, bool english)
    {
        var lang = english ? "en" : "vi";
        if (exam.I18n != null)
        {
            foreach (var kv in exam.I18n)
            {
                if (string.Equals(kv.Key, lang, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value?.Title))
                    return kv.Value!.Title!;
            }
        }
        return string.IsNullOrWhiteSpace(exam.Title) ? exam.Id : exam.Title;
    }

    public static string ResolveProjectTitle(ProjectDef proj, int projectIndex, bool english)
    {
        var lang = english ? "en" : "vi";
        if (proj.I18n != null)
        {
            foreach (var kv in proj.I18n)
            {
                if (string.Equals(kv.Key, lang, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value?.Title))
                    return kv.Value!.Title!;
            }
        }
        return string.IsNullOrWhiteSpace(proj.Title) ? $"Project {projectIndex + 1}" : proj.Title;
    }

    public static (ExamTaskProgressStatus Status, string Symbol, string Label) DescribeTaskStatus(
        bool isViewed,
        bool isCompleted,
        bool isFlagged,
        bool english)
    {
        if (isFlagged && isCompleted)
        {
            return (
                ExamTaskProgressStatus.NeedsReview,
                "⚑ ✓",
                english ? "For review · Done" : "Cần xem lại · Đã xong");
        }
        if (isFlagged)
        {
            return (
                ExamTaskProgressStatus.NeedsReview,
                "⚑",
                english ? "For review" : "Cần xem lại");
        }
        if (isCompleted)
        {
            return (
                ExamTaskProgressStatus.Completed,
                "✓",
                english ? "Completed" : "Đã xong");
        }
        if (isViewed)
        {
            return (
                ExamTaskProgressStatus.Viewed,
                "●",
                english ? "Viewed" : "Đã xem");
        }
        return (
            ExamTaskProgressStatus.Unviewed,
            "○",
            english ? "Not viewed" : "Chưa xem");
    }

    public static ExamProgressSummary BuildSummary(
        Exam exam,
        int currentProjectIndex,
        int currentTaskIndex,
        IEnumerable<string>? viewedKeys,
        IEnumerable<string>? completedKeys,
        IEnumerable<string>? flaggedKeys,
        string timeLabel,
        string timeValue,
        bool english,
        IReadOnlyList<bool>? lockedProjects = null)
    {
        int safeProjIdx = exam.Projects.Count == 0
            ? 0
            : Math.Clamp(currentProjectIndex, 0, exam.Projects.Count - 1);

        var doneSet = NormalizeKeys(exam, completedKeys);
        var flagSet = NormalizeKeys(exam, flaggedKeys);
        var viewSet = InferViewedKeys(exam, viewedKeys, doneSet, flagSet, null, safeProjIdx, currentTaskIndex);

        int totalTasks = 0, totalDone = 0, totalReview = 0, totalUnviewed = 0;
        int curProjDone = 0, curProjTotal = 0;
        var projectSummaries = new List<ProjectProgressSummary>(exam.Projects.Count);

        for (int pi = 0; pi < exam.Projects.Count; pi++)
        {
            var proj = exam.Projects[pi];
            bool isCurProj = pi == safeProjIdx;
            bool isLocked = lockedProjects != null && pi < lockedProjects.Count && lockedProjects[pi];
            int pTotal = proj.Tasks.Count;
            int pDone = 0, pReview = 0, pUnviewed = 0;
            var taskItems = new List<TaskProgressSummary>(pTotal);

            for (int ti = 0; ti < pTotal; ti++)
            {
                var task = proj.Tasks[ti];
                var key = MakeTaskKey(proj, pi, task, ti);
                bool isDone = doneSet.Contains(key);
                bool isFlag = flagSet.Contains(key);
                bool isView = viewSet.Contains(key) || isDone || isFlag;
                bool isCurTask = isCurProj && currentTaskIndex == ti;
                if (isCurTask) isView = true;

                if (isDone) pDone++;
                if (isFlag) pReview++;
                if (!isView) pUnviewed++;

                var (status, sym, lbl) = DescribeTaskStatus(isView, isDone, isFlag, english);
                var numLbl = english ? $"Task {ti + 1}" : $"Câu {ti + 1}";
                var curBadge = isCurTask ? (english ? "▶ Current" : "▶ Đang làm") : "";
                taskItems.Add(new TaskProgressSummary(
                    ProjectIndex: pi,
                    TaskIndex: ti,
                    Key: key,
                    NumberLabel: numLbl,
                    DisplayTitle: ExtractShortTaskTitle(task, ti, english),
                    Objective: task.Objective ?? "",
                    Status: status,
                    IsViewed: isView,
                    IsCompleted: isDone,
                    IsFlagged: isFlag,
                    IsCurrentTask: isCurTask,
                    IsProjectLocked: isLocked,
                    StatusSymbol: sym,
                    StatusLabel: lbl,
                    CurrentBadgeText: curBadge));
            }

            totalTasks += pTotal;
            totalDone += pDone;
            totalReview += pReview;
            totalUnviewed += pUnviewed;
            if (isCurProj)
            {
                curProjDone = pDone;
                curProjTotal = pTotal;
            }

            var pTitle = ResolveProjectTitle(proj, pi, english);
            var headerTitle = $"Project {pi + 1}/{exam.Projects.Count} — {pTitle}";
            var progBadge = english
                ? $"Done {pDone}/{pTotal}" + (pReview > 0 ? $" · ⚑ {pReview}" : "") + (isLocked ? " · Locked" : "")
                : $"Đã xong {pDone}/{pTotal}" + (pReview > 0 ? $" · ⚑ {pReview}" : "") + (isLocked ? " · Đã khóa" : "");

            projectSummaries.Add(new ProjectProgressSummary(
                ProjectIndex: pi,
                ProjectId: proj.Id,
                HeaderTitle: headerTitle,
                ProgressBadgeText: progBadge,
                TotalTasks: pTotal,
                CompletedTasks: pDone,
                IncompleteTasks: pTotal - pDone,
                ReviewTasks: pReview,
                UnviewedTasks: pUnviewed,
                IsCurrentProject: isCurProj,
                IsLocked: isLocked,
                DefaultExpanded: isCurProj,
                Tasks: taskItems));
        }

        return new ExamProgressSummary(
            ExamTitle: ResolveExamTitle(exam, english),
            CurrentProjectIndex: safeProjIdx,
            CurrentTaskIndex: currentTaskIndex,
            TotalProjects: exam.Projects.Count,
            TotalTasks: totalTasks,
            CompletedTasks: totalDone,
            IncompleteTasks: totalTasks - totalDone,
            ReviewTasks: totalReview,
            UnviewedTasks: totalUnviewed,
            CurrentProjectCompletedTasks: curProjDone,
            CurrentProjectTotalTasks: curProjTotal,
            TimeLabel: timeLabel,
            TimeValue: timeValue,
            Projects: projectSummaries);
    }

    /// <summary>
    /// Ghi nhãn tiến độ trên thanh tiêu đề hoàn toàn rõ nghĩa (phân biệt rõ phạm vi Project hiện tại và Cả bài).
    /// </summary>
    public static string FormatHeaderProgressLabel(ExamProgressSummary summary, bool english, bool includeWholeExam = true)
    {
        if (!includeWholeExam || summary.TotalProjects <= 1)
        {
            return english
                ? $"Project done: {summary.CurrentProjectCompletedTasks}/{summary.CurrentProjectTotalTasks}"
                : $"Xong (project): {summary.CurrentProjectCompletedTasks}/{summary.CurrentProjectTotalTasks}";
        }
        return english
            ? $"Project done: {summary.CurrentProjectCompletedTasks}/{summary.CurrentProjectTotalTasks} · Exam: {summary.CompletedTasks}/{summary.TotalTasks}"
            : $"Xong (project): {summary.CurrentProjectCompletedTasks}/{summary.CurrentProjectTotalTasks} · Cả bài: {summary.CompletedTasks}/{summary.TotalTasks}";
    }

    public static string BuildFinishConfirmationMessage(ExamProgressSummary summary, bool isAssignment, bool english)
    {
        if (english)
        {
            var intro = isAssignment
                ? "Finish and grade all projects to prepare your submission (.zip)?"
                : "Finish and submit the entire exam now?";
            var warn = summary.IncompleteTasks > 0
                ? $"\n\n⚠ Warning: You still have {summary.IncompleteTasks} task(s) NOT marked as completed!"
                : "\n\n✓ All tasks have been marked as completed.";
            return $"{intro}\n\n" +
                   $"• Marked completed (entire exam): {summary.CompletedTasks}/{summary.TotalTasks}\n" +
                   $"• Not marked completed: {summary.IncompleteTasks}\n" +
                   $"• Marked for review: {summary.ReviewTasks}\n" +
                   $"• Not viewed yet: {summary.UnviewedTasks}" +
                   warn;
        }
        else
        {
            var intro = isAssignment
                ? "Chấm tất cả project, kết thúc và chuẩn bị gói nộp bài (.zip)?"
                : "Xác nhận kết thúc và nộp toàn bộ bài thi ngay bây giờ?";
            var warn = summary.IncompleteTasks > 0
                ? $"\n\n⚠ Lưu ý: Bạn còn {summary.IncompleteTasks} câu CHƯA đánh dấu xong!"
                : "\n\n✓ Bạn đã đánh dấu xong toàn bộ các câu trong bài.";
            return $"{intro}\n\n" +
                   $"• Đã đánh dấu xong (cả bài): {summary.CompletedTasks}/{summary.TotalTasks}\n" +
                   $"• Chưa đánh dấu xong: {summary.IncompleteTasks}\n" +
                   $"• Cần xem lại: {summary.ReviewTasks}\n" +
                   $"• Chưa xem: {summary.UnviewedTasks}" +
                   warn;
        }
    }

    public static string FormatHMS(int totalSeconds)
    {
        int s = Math.Max(0, totalSeconds);
        return $"{s / 3600:00}:{(s % 3600) / 60:00}:{s % 60:00}";
    }
}
