using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MosPractice.Desktop;

/// <summary>
/// Prompt 3 Windows WebView2 Smoke Test (--self-test-webview):
/// Boots real WebView2 controls for index.html, exam-bar.html, and report.html,
/// verifies bidirectional C# <-> JS postMessage round-trip, DOM rendering, and zero JS runtime errors.
/// </summary>
internal static class WebViewSmokeSelfTest
{
    public static int RunAll()
    {
        Console.WriteLine("=== WebView2 Bidirectional Smoke Test (index.html, exam-bar.html, report.html) ===");
        int passed = 0, failed = 0;

        void Check(string name, bool ok, string detail = "")
        {
            if (ok) { passed++; Console.WriteLine($"  [PASS] {name}"); }
            else { failed++; Console.WriteLine($"  [FAIL] {name}" + (detail.Length > 0 ? $" — {detail}" : "")); }
        }

        var tmpCache = Path.Combine(Path.GetTempPath(), "CertiLabWebViewSmoke_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpCache);

        try
        {
            // 1. index.html
            RunSingleScreen(
                tmpCache, "index.html",
                injectScript: """
                    window.certilabReceive({
                        type: 'state',
                        payload: {
                            userName: 'Smoke Student',
                            userSignedIn: true,
                            version: '2.0.0',
                            hasSavedSession: true,
                            savedSessionLabel: 'Excel MO-210 — Sample 1',
                            exams: [{ id: 'mo210-sample-1', title: 'Đề mẫu Excel 1', app: 'excel', path: 'sample.json', projects: 7, tasks: 35, duration: 50 }],
                            history: [{ at: '2026-12-27 20:00', app: 'excel', title: 'Đề mẫu Excel 1', mode: 'Training', score1000: 850, passed: true }]
                        }
                    });
                    window.certilabReceive({ type: 'wake', isAwake: false, failed: false, message: 'Đang khởi động máy chủ (5s)' });
                """,
                domVerifyScript: "JSON.stringify({ errors: window.__smokeErrors || [], wakeShown: document.getElementById('wakeBar').classList.contains('show'), bodyLen: document.body.innerText.length })",
                triggerReplyScript: "send('pingSmoke', { from: 'index' });",
                expectedReplyAction: "pingSmoke",
                assert: Check);

            // 2. exam-bar.html
            RunSingleScreen(
                tmpCache, "exam-bar.html",
                injectScript: """
                    window.certilabExamBar({
                        app: 'powerpoint',
                        dark: false,
                        mode: 'training',
                        modeLabel: 'Training',
                        projectLabel: 'Dự án 2/7',
                        clockText: '00:12:34',
                        objective: 'MO310.1.1',
                        questionText: 'Tại **Slide 2**, chèn ảnh và đổi bố cục.',
                        hintOpen: false,
                        isFlagged: true,
                        isDone: false,
                        isSkipped: false,
                        tabs: [
                            { index: 0, label: 'Giới thiệu', active: false },
                            { index: 1, label: 'Câu 1 ⚑', active: true }
                        ],
                        summaryBtnLabel: 'Tổng quan (2/7)',
                        hasNextProject: true
                    });
                """,
                domVerifyScript: "JSON.stringify({ errors: window.__smokeErrors || [], docAttr: document.documentElement.getAttribute('data-doc'), proj: document.getElementById('projLbl').textContent, sumBtn: document.getElementById('btnSummary').textContent, finBtn: document.getElementById('btnSubmit').textContent, tabs: document.querySelectorAll('.qtab').length })",
                triggerReplyScript: "document.getElementById('btnSummary').click();",
                expectedReplyAction: "summary",
                assert: Check);

            // 3. report.html
            RunSingleScreen(
                tmpCache, "report.html",
                injectScript: """
                    window.certilabReport({
                        app: 'word',
                        dark: false,
                        title: 'Đề mẫu Word MO-110',
                        mode: 'Testing',
                        finishedAt: '2026-12-27 20:30',
                        score1000: 820,
                        passMark: 700,
                        correctCount: 29,
                        incorrectCount: 6,
                        skippedCount: 0,
                        flaggedCount: 2,
                        webReportUrl: 'https://excel-practice-lms.vercel.app/ket-qua/test',
                        objectives: [{ id: 'MO110.1.1', name: 'Quản lý tài liệu', correct: 29, total: 35, pct: 83 }],
                        tasks: [{ index: 1, project: 'Project 1', objective: 'MO110.1.1', prompt: 'Tạo mục lục', passed: true, skipped: false, flagged: false, earned: 1, max: 1, criteria: [], steps: ['Bước 1'] }]
                    });
                """,
                domVerifyScript: "JSON.stringify({ errors: window.__smokeErrors || [], docAttr: document.documentElement.getAttribute('data-doc'), score: document.getElementById('rScore').textContent.trim(), pill: document.getElementById('rPill').textContent.trim() })",
                triggerReplyScript: "send('retryAll');",
                expectedReplyAction: "retryAll",
                assert: Check);
        }
        finally
        {
            try { Directory.Delete(tmpCache, true); } catch { }
        }

        Console.WriteLine($"\nWEBVIEW SMOKE RESULT: {passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    private static void RunSingleScreen(
        string cacheRoot,
        string htmlFile,
        string injectScript,
        string domVerifyScript,
        string triggerReplyScript,
        string expectedReplyAction,
        Action<string, bool, string> assert)
    {
        var html = AppBrand.LoadUiHtml(htmlFile);
        assert($"{htmlFile}: embedded HTML loaded ({html.Length} chars)", html.Length > 500 && !html.Contains("Không tìm thấy tài nguyên"), "");

        bool readyReceived = false;
        bool replyReceived = false;
        string domJson = "";
        string? fatalErr = null;

        using var form = new Form
        {
            Text = $"Smoke {htmlFile}",
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-2400, -2400),
            Size = new Size(1024, 600),
            ShowInTaskbar = false
        };
        using var web = new WebView2 { Dock = DockStyle.Fill };
        form.Controls.Add(web);

        var timeout = new System.Windows.Forms.Timer { Interval = 20000 };
        timeout.Tick += (_, _) =>
        {
            fatalErr = $"Timeout waiting for {htmlFile} ready/reply handshake";
            timeout.Stop();
            form.Close();
        };

        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        form.Shown += async (_, _) =>
        {
            timeout.Start();
            try
            {
                var subCache = Path.Combine(cacheRoot, Path.GetFileNameWithoutExtension(htmlFile));
                Directory.CreateDirectory(subCache);
                var env = await CoreWebView2Environment.CreateAsync(null, subCache);
                await web.EnsureCoreWebView2Async(env);

                await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(
                    "window.__smokeErrors = []; window.addEventListener('error', e => window.__smokeErrors.push(String(e.message || e)));");

                web.CoreWebView2.WebMessageReceived += (_, e) =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
                        var act = doc.RootElement.TryGetProperty("action", out var a) ? (a.GetString() ?? "") : "";
                        if (act == "ready") { readyReceived = true; readyTcs.TrySetResult(true); }
                        else if (act == expectedReplyAction) { replyReceived = true; replyTcs.TrySetResult(true); }
                    }
                    catch { }
                };

                web.CoreWebView2.NavigateToString(html);

                var completedReady = await Task.WhenAny(readyTcs.Task, Task.Delay(12000));
                if (completedReady != readyTcs.Task)
                    throw new TimeoutException($"Did not receive 'ready' from {htmlFile}");

                await web.CoreWebView2.ExecuteScriptAsync(injectScript);
                await Task.Delay(150);
                var rawDom = await web.CoreWebView2.ExecuteScriptAsync(domVerifyScript);
                domJson = JsonSerializer.Deserialize<string>(rawDom) ?? rawDom;

                await web.CoreWebView2.ExecuteScriptAsync(triggerReplyScript);
                var completedReply = await Task.WhenAny(replyTcs.Task, Task.Delay(5000));
                if (completedReply != replyTcs.Task)
                    throw new TimeoutException($"Did not receive '{expectedReplyAction}' reply from {htmlFile}");
            }
            catch (Exception ex)
            {
                fatalErr = ex.Message;
            }
            finally
            {
                timeout.Stop();
                if (!form.IsDisposed) form.Close();
            }
        };

        Application.Run(form);

        assert($"{htmlFile}: JS -> C# ready handshake", readyReceived && fatalErr == null, fatalErr ?? "");
        assert($"{htmlFile}: C# -> JS render & 0 JS errors",
            fatalErr == null && !string.IsNullOrWhiteSpace(domJson) && domJson.Contains("\"errors\":[]"),
            $"dom={domJson} err={fatalErr}");
        assert($"{htmlFile}: JS -> C# interactive postMessage ('{expectedReplyAction}')",
            replyReceived && fatalErr == null, fatalErr ?? "");
    }
}
