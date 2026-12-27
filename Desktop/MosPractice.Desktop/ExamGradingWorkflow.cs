using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using ExamEngine;

namespace MosPractice.Desktop;

internal sealed record SingleTaskGradeOutcome(
    bool Ok,
    TaskResult? Result,
    bool FromCache,
    long ElapsedMs,
    string? ErrorMessage);

internal sealed record FinalExamEvaluation(
    AttemptReportData ReportData,
    List<object> TaskPayload,
    double Earned,
    double Max,
    int Score1000,
    bool Passed);

/// <summary>
/// Stateless grading, report DTO construction, history logging, and assignment ZIP export
/// extracted from BottomExamBarForm (Prompt 4).
/// </summary>
internal static class ExamGradingWorkflow
{
    public static SingleTaskGradeOutcome GradeSingleTask(
        OfficeComHost office,
        SnapshotHashCache hashCache,
        string workRoot,
        string appKind,
        ProjectDef proj,
        TaskDef task,
        string projectWorkFile)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var snap = Path.Combine(workRoot, $"snap_{proj.Id}_{DateTime.UtcNow.Ticks}{Path.GetExtension(projectWorkFile)}");
            if (office.IsOpen) office.SaveSnapshot(snap);
            else File.WriteAllBytes(snap, File.ReadAllBytes(projectWorkFile));

            var hashKey = $"{proj.Id}:{task.Id}";
            var sha = SnapshotHashCache.ComputeFileSha256(snap);
            if (hashCache.TryGetTask(hashKey, sha, out var cached))
            {
                try { File.Delete(snap); } catch { }
                sw.Stop();
                GradingTelemetry.Record(appKind, "task", sw.ElapsedMilliseconds, true, office.LastSnapshotMethod);
                return new SingleTaskGradeOutcome(true, cached, true, sw.ElapsedMilliseconds, null);
            }

            var res = Grader.GradeTaskAuto(appKind, snap, task);
            hashCache.SetTask(hashKey, sha, res);
            try { File.Delete(snap); } catch { }
            sw.Stop();
            GradingTelemetry.Record(appKind, "task", sw.ElapsedMilliseconds, false, office.LastSnapshotMethod);
            return new SingleTaskGradeOutcome(true, res, false, sw.ElapsedMilliseconds, null);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new SingleTaskGradeOutcome(false, null, false, sw.ElapsedMilliseconds, FriendlyComErrorMapper.ToVietnamese(ex));
        }
    }

    public static FinalExamEvaluation EvaluateAllProjects(
        Exam exam,
        string appKind,
        string mode,
        string activeAttemptId,
        int elapsedSec,
        IReadOnlyDictionary<string, string> submittedProjectSnapshots,
        IReadOnlyDictionary<string, string> projectWorkFiles,
        ISet<string> flaggedTasks,
        ISet<string> doneTasks)
    {
        double earned = 0, max = 0;
        var objStats = new Dictionary<string, ObjectiveReportItem>(StringComparer.OrdinalIgnoreCase);
        var taskPayload = new List<object>();
        var taskReports = new List<TaskReportItem>();
        int globalIdx = 0, correctCnt = 0, wrongCnt = 0, skippedCnt = 0, flaggedCnt = 0;

        foreach (var proj in exam.Projects)
        {
            var file = submittedProjectSnapshots.TryGetValue(proj.Id, out var s) && File.Exists(s)
                ? s : (projectWorkFiles.TryGetValue(proj.Id, out var w) ? w : "");
            foreach (var task in proj.Tasks)
            {
                globalIdx++;
                TaskResult tr;
                if (!string.IsNullOrEmpty(file) && File.Exists(file))
                {
                    try { tr = Grader.GradeTaskAuto(appKind, file, task); }
                    catch { tr = new TaskResult { Task = task }; }
                }
                else tr = new TaskResult { Task = task };

                earned += tr.Earned;
                max += tr.Max;
                var key = $"{proj.Id}:{task.Id}";
                bool isFlagged = flaggedTasks.Contains(key);
                bool isDone = doneTasks.Contains(key);
                bool isSkipped = !tr.FullyCorrect && !isDone && tr.Earned == 0;
                if (tr.FullyCorrect) correctCnt++;
                else if (isSkipped) skippedCnt++;
                else wrongCnt++;
                if (isFlagged) flaggedCnt++;

                var rawObj = string.IsNullOrWhiteSpace(task.Objective) ? "Khác" : task.Objective!;
                var objParts = rawObj.Split('|', 2);
                var objId = objParts[0].Trim();
                var objName = objParts.Length > 1 ? objParts[1].Trim() : objId;
                if (!objStats.TryGetValue(objId, out var oItem))
                {
                    oItem = new ObjectiveReportItem { ObjectiveId = objId, NameVi = objName, Domain = SubjectTheme.GetSubject(appKind).ExamCode };
                    objStats[objId] = oItem;
                }
                oItem.TotalTasks++;
                if (tr.FullyCorrect) oItem.CorrectTasks++;
                oItem.Earned += tr.Earned;
                oItem.Max += tr.Max;

                var criteria = tr.Checks.Select(c => new CriterionReportItem
                {
                    Label = ReportHumanizer.FriendlyCriterionLabel(c.Def),
                    Passed = c.Passed,
                    Detail = ReportHumanizer.FriendlyDetail(c),
                    Earned = c.Score,
                    Max = c.Def.MaxPoints
                }).ToList();
                var sol = task.GetStructuredSolution();

                taskReports.Add(new TaskReportItem
                {
                    GlobalIndex = globalIdx,
                    ProjectId = proj.Id,
                    ProjectTitle = string.IsNullOrWhiteSpace(proj.Title) ? proj.Id : proj.Title,
                    TaskId = task.Id,
                    ObjectiveId = objId,
                    Prompt = task.Text,
                    Passed = tr.FullyCorrect,
                    Skipped = isSkipped,
                    Flagged = isFlagged,
                    Earned = tr.Earned,
                    Max = tr.Max,
                    Criteria = criteria,
                    Solution = sol
                });

                taskPayload.Add(new
                {
                    taskId = task.Id,
                    projectId = proj.Id,
                    projectTitle = proj.Title,
                    objectiveId = objId,
                    prompt = task.Text,
                    earned = tr.Earned,
                    maxPoints = tr.Max,
                    passed = tr.FullyCorrect,
                    skipped = isSkipped,
                    flagged = isFlagged,
                    criteria = criteria.Select(c => new { label = c.Label, passed = c.Passed, detail = c.Detail, earned = c.Earned, max = c.Max }),
                    solution = new { steps = sol.Steps, notes = sol.Notes, commonMistakes = sol.CommonMistakes, shortcuts = sol.Shortcuts, verified = sol.Verified }
                });
            }
        }

        int score1000 = max > 0 ? (int)Math.Round(earned / max * 1000.0) : 0;
        int passMark = exam.PassingScore > 0 ? exam.PassingScore : 700;
        bool passed = score1000 >= passMark;
        var objsSorted = objStats.Values.OrderBy(o => o.Percent).ThenBy(o => o.ObjectiveId).ToList();

        var reportData = new AttemptReportData
        {
            AttemptId = activeAttemptId,
            ExamId = exam.Id,
            ExamTitle = exam.Title,
            App = appKind,
            ExamCode = SubjectTheme.GetSubject(appKind).ExamCode,
            Mode = mode,
            SubmittedAt = DateTime.Now,
            Score1000 = score1000,
            PassingScore = passMark,
            ElapsedSeconds = elapsedSec,
            DurationMinutes = exam.DurationMinutes,
            CorrectCount = correctCnt,
            IncorrectCount = wrongCnt,
            SkippedCount = skippedCnt,
            FlaggedCount = flaggedCnt,
            Objectives = objsSorted,
            Tasks = taskReports,
            NextObjectives = objsSorted.Take(3).ToList()
        };

        return new FinalExamEvaluation(reportData, taskPayload, earned, max, score1000, passed);
    }

    public static void AppendLocalHistory(string histPath, string appKind, Exam exam, string mode, int score1000, bool passed, int elapsedSec)
    {
        try
        {
            var dir = Path.GetDirectoryName(histPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var histEntry = JsonSerializer.Serialize(new
            {
                at = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                app = appKind,
                examId = exam.Id,
                title = exam.Title,
                mode,
                score1000,
                passed,
                elapsedSec
            });
            File.AppendAllText(histPath, histEntry + Environment.NewLine);
        }
        catch { }
    }

    public static void ExportAssignmentZip(
        string appKind,
        Exam exam,
        int score1000,
        bool passed,
        int elapsedSec,
        List<object> taskPayload,
        IReadOnlyDictionary<string, string> submittedProjectSnapshots)
    {
        try
        {
            var outDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "MosPracticeSubmissions");
            Directory.CreateDirectory(outDir);
            var zipPath = Path.Combine(outDir, $"BaiNop_{appKind}_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            var resJson = JsonSerializer.Serialize(new { exam = exam.Title, app = appKind, score1000, passed, elapsedSec, tasks = taskPayload }, new JsonSerializerOptions { WriteIndented = true });
            var re = zip.CreateEntry("result.json");
            using (var sw = new StreamWriter(re.Open())) sw.Write(resJson);
            foreach (var kv in submittedProjectSnapshots)
            {
                if (File.Exists(kv.Value)) zip.CreateEntryFromFile(kv.Value, Path.GetFileName(kv.Value));
            }
        }
        catch { }
    }
}
