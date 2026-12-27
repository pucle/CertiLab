using System.IO.Compression;
using System.Text;
using System.Text.Json;
using ExamEngine;

/// <summary>
/// Deterministic Golden Test Suite for Core OOXML Grader (Excel, Word, PowerPoint).
/// Covers: full pass, partial pass, fail, and corrupt non-zip file.
/// Compares exact earned/max score AND per-criterion pass/score/maxPoints against golden_expected.json.
/// </summary>
internal static class GoldenSuite
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private sealed record GoldenCriterion(string Type, bool Passed, double Score, double MaxPoints);
    private sealed record GoldenCase(string CaseId, string App, double Earned, double Max, bool FullyCorrect, List<GoldenCriterion> Criteria);

    private static void WriteZip(string path, Dictionary<string, string> entries)
    {
        if (File.Exists(path)) File.Delete(path);
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var kv in entries)
        {
            var e = zip.CreateEntry(kv.Key, CompressionLevel.Optimal);
            using var sw = new StreamWriter(e.Open(), new UTF8Encoding(false));
            sw.Write(kv.Value);
        }
    }

    private static List<GoldenCase> EvaluateAll(string tmp)
    {
        var results = new List<GoldenCase>();

        // --- EXCEL TASK (3 checks, total max = 5 pts: value=2, formula=2, sheetExists=1) ---
        var excelTask = new TaskDef
        {
            Id = "golden_xl_t1",
            Text = "Golden Excel task",
            Checks = new()
            {
                new CheckDef { Type = "cellValue", Sheet = "Sales", Cell = "B2", Expected = "150", Points = 2 },
                new CheckDef { Type = "formulaUses", Sheet = "Sales", Cell = "B3", Expected = "SUM", Points = 2 },
                new CheckDef { Type = "sheetExists", Sheet = "Summary", Points = 1 }
            }
        };

        var xlPass = Path.Combine(tmp, "golden_xl_pass.xlsx");
        WorkbookBuilder.Build(WorkbookSpec.FromJson("""
        {
          "sheets": [
            { "name": "Sales", "blocks": [{ "at": "A1", "rows": [["Item","Amount"],["A",150],["Total","=SUM(B2:B2)"]] }] },
            { "name": "Summary", "blocks": [] }
          ]
        }
        """), xlPass);

        var xlPartial = Path.Combine(tmp, "golden_xl_partial.xlsx");
        WorkbookBuilder.Build(WorkbookSpec.FromJson("""
        {
          "sheets": [
            { "name": "Sales", "blocks": [{ "at": "A1", "rows": [["Item","Amount"],["A",150],["Total",150]] }] }
          ]
        }
        """), xlPartial);

        var xlFail = Path.Combine(tmp, "golden_xl_fail.xlsx");
        WorkbookBuilder.Build(WorkbookSpec.FromJson("""
        {
          "sheets": [
            { "name": "Sales", "blocks": [{ "at": "A1", "rows": [["Item","Amount"],["A",99],["Total",99]] }] }
          ]
        }
        """), xlFail);

        var xlCorrupt = Path.Combine(tmp, "golden_xl_corrupt.xlsx");
        File.WriteAllText(xlCorrupt, "CORRUPT_NON_ZIP_WORKBOOK_DATA");

        results.Add(EvalCase("excel_pass", "excel", xlPass, excelTask));
        results.Add(EvalCase("excel_partial", "excel", xlPartial, excelTask));
        results.Add(EvalCase("excel_fail", "excel", xlFail, excelTask));
        results.Add(EvalCase("excel_corrupt", "excel", xlCorrupt, excelTask));

        // --- WORD TASK (2 checks, total max = 4 pts) ---
        var wordTask = new TaskDef
        {
            Id = "golden_wd_t1",
            Text = "Golden Word task",
            Checks = new()
            {
                new CheckDef { Type = "wordTextContains", Expected = "CertiLab Report", Points = 2 },
                new CheckDef { Type = "wordPageSetup", Property = "orientation", Expected = "landscape", Points = 2 }
            }
        };

        var wdPass = Path.Combine(tmp, "golden_wd_pass.docx");
        WriteZip(wdPass, new()
        {
            ["word/document.xml"] =
                "<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p><w:r><w:t>CertiLab Report 2026</w:t></w:r></w:p><w:sectPr><w:pgSz w:w='15840' w:h='12240' w:orient='landscape'/></w:sectPr></w:body></w:document>"
        });
        var wdPartial = Path.Combine(tmp, "golden_wd_partial.docx");
        WriteZip(wdPartial, new()
        {
            ["word/document.xml"] =
                "<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p><w:r><w:t>CertiLab Report 2026</w:t></w:r></w:p><w:sectPr><w:pgSz w:w='12240' w:h='15840'/></w:sectPr></w:body></w:document>"
        });
        var wdFail = Path.Combine(tmp, "golden_wd_fail.docx");
        WriteZip(wdFail, new()
        {
            ["word/document.xml"] =
                "<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body><w:p><w:r><w:t>Blank</w:t></w:r></w:p></w:body></w:document>"
        });
        var wdCorrupt = Path.Combine(tmp, "golden_wd_corrupt.docx");
        File.WriteAllText(wdCorrupt, "NOT_A_DOCX_ARCHIVE");

        results.Add(EvalCase("word_pass", "word", wdPass, wordTask));
        results.Add(EvalCase("word_partial", "word", wdPartial, wordTask));
        results.Add(EvalCase("word_fail", "word", wdFail, wordTask));
        results.Add(EvalCase("word_corrupt", "word", wdCorrupt, wordTask));

        // --- POWERPOINT TASK (2 checks, total max = 4 pts) ---
        var pptTask = new TaskDef
        {
            Id = "golden_ppt_t1",
            Text = "Golden PowerPoint task",
            Checks = new()
            {
                new CheckDef { Type = "pptSlideCount", Expected = "2", Points = 2 },
                new CheckDef { Type = "pptSlideHidden", Target = "2", Value = "true", Points = 2 }
            }
        };

        var pptPass = Path.Combine(tmp, "golden_ppt_pass.pptx");
        WriteZip(pptPass, new()
        {
            ["ppt/slides/slide1.xml"] = "<p:sld xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main'/>",
            ["ppt/slides/slide2.xml"] = "<p:sld xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main' show='0'/>"
        });
        var pptPartial = Path.Combine(tmp, "golden_ppt_partial.pptx");
        WriteZip(pptPartial, new()
        {
            ["ppt/slides/slide1.xml"] = "<p:sld xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main'/>",
            ["ppt/slides/slide2.xml"] = "<p:sld xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main'/>"
        });
        var pptFail = Path.Combine(tmp, "golden_ppt_fail.pptx");
        WriteZip(pptFail, new()
        {
            ["ppt/slides/slide1.xml"] = "<p:sld xmlns:p='http://schemas.openxmlformats.org/presentationml/2006/main'/>"
        });
        var pptCorrupt = Path.Combine(tmp, "golden_ppt_corrupt.pptx");
        File.WriteAllText(pptCorrupt, "CORRUPT_PPTX");

        results.Add(EvalCase("ppt_pass", "powerpoint", pptPass, pptTask));
        results.Add(EvalCase("ppt_partial", "powerpoint", pptPartial, pptTask));
        results.Add(EvalCase("ppt_fail", "powerpoint", pptFail, pptTask));
        results.Add(EvalCase("ppt_corrupt", "powerpoint", pptCorrupt, pptTask));

        return results;
    }

    private static GoldenCase EvalCase(string caseId, string app, string filePath, TaskDef task)
    {
        TaskResult tr;
        try
        {
            tr = Grader.GradeTaskAuto(app, filePath, task);
        }
        catch
        {
            tr = new TaskResult
            {
                Task = task,
                Checks = task.Checks.Select(c => new CheckResult(c, false, "corrupt", 0)).ToList()
            };
        }
        return new GoldenCase(
            caseId,
            app,
            Math.Round(tr.Earned, 4),
            Math.Round(tr.Max, 4),
            tr.FullyCorrect,
            tr.Checks.Select(c => new GoldenCriterion(c.Def.Type, c.Passed, Math.Round(c.Score, 4), Math.Round(c.Def.MaxPoints, 4))).ToList()
        );
    }

    public static void Run(string tmp, Action<string, bool, string> assert)
    {
        Console.WriteLine("\n=== 6. Golden Snapshot Verification (Excel / Word / PowerPoint: Pass, Partial, Fail, Corrupt) ===");
        var goldenPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "golden_expected.json"));
        var actual = EvaluateAll(tmp);
        var actualJson = JsonSerializer.Serialize(actual, JsonOpts).Replace("\r\n", "\n").Trim();

        if (Environment.GetEnvironmentVariable("UPDATE_GOLDEN") == "1")
        {
            File.WriteAllText(goldenPath, actualJson + "\n", new UTF8Encoding(false));
            Console.WriteLine($"  [INFO] Updated golden snapshot at {goldenPath}");
        }

        if (!File.Exists(goldenPath))
        {
            assert("Golden expected snapshot exists", false, $"Missing {goldenPath}");
            return;
        }

        var expectedJson = File.ReadAllText(goldenPath, Encoding.UTF8).Replace("\r\n", "\n").Trim();
        var expected = JsonSerializer.Deserialize<List<GoldenCase>>(expectedJson) ?? new();

        assert("Golden suite case count matches snapshot (12 cases)", actual.Count == expected.Count && actual.Count == 12,
            $"actual={actual.Count}, expected={expected.Count}");

        for (int i = 0; i < Math.Min(actual.Count, expected.Count); i++)
        {
            var a = JsonSerializer.Serialize(actual[i]);
            var e = JsonSerializer.Serialize(expected[i]);
            assert($"Golden [{actual[i].CaseId}] ({actual[i].Earned}/{actual[i].Max}) matches expected criteria", a == e,
                $"expected={e} | actual={a}");
        }

        assert("Full canonical golden JSON matches snapshot", actualJson == expectedJson, "Snapshot mismatch — grading behavior changed!");
        assert("Golden pass cases score 100%", actual.Where(c => c.CaseId.EndsWith("_pass")).All(c => c.FullyCorrect && c.Earned == c.Max), "Pass case < 100%");
        assert("Golden partial cases score strictly partial", actual.Where(c => c.CaseId.EndsWith("_partial")).All(c => !c.FullyCorrect && c.Earned > 0 && c.Earned < c.Max), "Partial case not partial");
        assert("Golden fail/corrupt cases score 0", actual.Where(c => c.CaseId.EndsWith("_fail") || c.CaseId.EndsWith("_corrupt")).All(c => !c.FullyCorrect && c.Earned == 0), "Fail/corrupt case != 0");
    }
}
