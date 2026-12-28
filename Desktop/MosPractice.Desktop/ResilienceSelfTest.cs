using System.Net;
using System.Text;
using System.Text.Json;
using ExamEngine;

namespace MosPractice.Desktop;

/// <summary>
/// Prompt 6 Resilience Acceptance Self-Test (--self-test-resilience):
/// Verifies all 6 mandatory failure & recovery scenarios deterministically:
/// 1. Office unresponsive / killed mid-exam -> safe disk fallback & recovery intact
/// 2. App killed mid-Testing -> recovers exact remainingSec (clock NEVER reset), same AttemptId, recoveredAfterCrash=true
/// 3. Network drop at submit -> queues to pending-sync.jsonl, survives restart, flushes once with exact Idempotency-Key
/// 4. Disk full / read-only target -> graceful Vietnamese error, zero crash
/// 5. Corrupted newest snapshot (bad bytes / mismatched SHA-256) -> falls back to valid generation v2
/// 6. Two accounts on shared lab PC -> strict userId isolation for both Recovery & PendingSync queue
/// </summary>
internal static class ResilienceSelfTest
{
    public static int RunAll() => Task.Run(RunAllAsync).GetAwaiter().GetResult();

    private static async Task<int> RunAllAsync()
    {
        Console.WriteLine("=== Prompt 6 Resilience & Crash-Recovery Self-Test (6 Scenarios) ===");
        int passed = 0, failed = 0;

        void Assert(string name, bool cond, string detail = "")
        {
            if (cond) { passed++; Console.WriteLine($"  [PASS] {name}"); }
            else { failed++; Console.WriteLine($"  [FAIL] {name}" + (detail.Length > 0 ? $" — {detail}" : "")); }
        }

        var tmp = Path.Combine(Path.GetTempPath(), "CertiLabResilience_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmp);
        var prevQueueOverride = ApiClient.PendingQueuePathOverride;

        try
        {
            var recDir = Path.Combine(tmp, "Recovery");
            var queueFile = Path.Combine(tmp, "pending-sync.jsonl");
            ApiClient.PendingQueuePathOverride = queueFile;
            var mgr = new AutoSnapshotManager(recDir);

            // Create real starter workbook to snapshot
            var workDoc = Path.Combine(tmp, "p1.xlsx");
            File.WriteAllBytes(workDoc, Encoding.UTF8.GetBytes("DOC_V1_INITIAL_STATE"));

            // --- Scenario 1 & 2: Kill Office / Kill App mid-Testing -> exact remainingSec & AttemptId preserved ---
            var s1 = mgr.SaveAtomicSnapshot("att_test_99", workDoc, new RecoveryManifest
            {
                UserId = "user_A",
                AttemptId = "att_test_99",
                ExamId = "mo210-sample-1",
                ExamTitle = "MO-210 Testing",
                AppKind = "excel",
                Mode = "testing",
                ProjectId = "p1",
                ProjectIndex = 1,
                ActiveTab = 3,
                ElapsedSeconds = 1120,
                RemainingSeconds = 1880,
                FlaggedTasks = new[] { "p1:t2" },
                DoneTasks = new[] { "p1:t1" }
            });
            Assert("1. Atomic snapshot v1 saved with SHA-256", s1.Ok && s1.Generation == 1 && !string.IsNullOrWhiteSpace(s1.Sha256));

            // Simulate Office killed (customWriter throws COM error) -> does not crash, previous snapshot stays valid!
            var sOfficeKilled = mgr.SaveAtomicSnapshot("att_test_99", workDoc, new RecoveryManifest
            {
                UserId = "user_A", AttemptId = "att_test_99", Mode = "testing", RemainingSeconds = 1875
            }, customWriter: _ => throw new IOException("RPC_E_DISCONNECTED: Office process terminated"));
            Assert("1b. Office crash mid-snapshot handled safely without corrupting v1", !sOfficeKilled.Ok && !string.IsNullOrWhiteSpace(sOfficeKilled.ErrorMessage));

            // Save valid v2 (Testing clock ticked down to 1835s)
            File.WriteAllBytes(workDoc, Encoding.UTF8.GetBytes("DOC_V2_AFTER_EDIT_SAFE"));
            var s2 = mgr.SaveAtomicSnapshot("att_test_99", workDoc, new RecoveryManifest
            {
                UserId = "user_A",
                AttemptId = "att_test_99",
                ExamId = "mo210-sample-1",
                ExamTitle = "MO-210 Testing",
                AppKind = "excel",
                Mode = "testing",
                ProjectId = "p1",
                ProjectIndex = 1,
                ActiveTab = 4,
                ElapsedSeconds = 1165,
                RemainingSeconds = 1835,
                DoneTasks = new[] { "p1:t1", "p1:t2" }
            });
            Assert("2. Snapshot v2 saved with updated Testing remainingSec=1835", s2.Ok && s2.Generation == 2);

            // Simulate new process after App kill: read recovery with fresh AutoSnapshotManager
            var mgrAfterRestart = new AutoSnapshotManager(recDir);
            var recOk = mgrAfterRestart.TryFindLatestValid("user_A");
            Assert("2b. Crash recovery preserves Testing remainingSec=1835 & AttemptId='att_test_99' (no clock reset)",
                recOk.HasValue
                && recOk.Value.Manifest.AttemptId == "att_test_99"
                && recOk.Value.Manifest.RemainingSeconds == 1835
                && recOk.Value.Manifest.ActiveTab == 4);

            // --- Scenario 5: Corrupted newest snapshot (v3) -> falls back to valid v2 ---
            File.WriteAllBytes(workDoc, Encoding.UTF8.GetBytes("DOC_V3_WILL_CORRUPT"));
            var s3 = mgr.SaveAtomicSnapshot("att_test_99", workDoc, new RecoveryManifest
            {
                UserId = "user_A",
                AttemptId = "att_test_99",
                Mode = "testing",
                RemainingSeconds = 1790,
                ActiveTab = 5
            });
            Assert("5a. Snapshot v3 created (3-generation rotation)", s3.Ok && s3.Generation == 3);
            // Corrupt v3 document bytes on disk (SHA-256 mismatch!)
            var v3DocPath = Path.Combine(recDir, "snap_att_test_99_v3.xlsx");
            File.WriteAllBytes(v3DocPath, Encoding.UTF8.GetBytes("CORRUPTED_GARBAGE_BYTES"));
            var recFallback = mgrAfterRestart.TryFindLatestValid("user_A");
            Assert("5b. Corrupted v3 skipped automatically -> fell back to valid v2 (remainingSec=1835)",
                recFallback.HasValue && recFallback.Value.Manifest.Generation == 2 && recFallback.Value.Manifest.RemainingSeconds == 1835);

            // --- Scenario 4: Disk full / invalid path -> graceful error, zero crash ---
            var blockedPath = Path.Combine(tmp, "not_a_directory_file");
            File.WriteAllText(blockedPath, "blocker");
            var mgrBlocked = new AutoSnapshotManager(blockedPath); // cannot CreateDirectory where a file exists
            var sDiskErr = mgrBlocked.SaveAtomicSnapshot("att_disk", workDoc, new RecoveryManifest { UserId = "user_A" });
            Assert("4. Disk error / unwritable path handled gracefully without crash",
                !sDiskErr.Ok && !string.IsNullOrWhiteSpace(sDiskErr.ErrorMessage));

            // --- Scenario 6a: Shared PC account isolation for Recovery ---
            var recForUserB = mgrAfterRestart.TryFindLatestValid("user_B");
            Assert("6a. Shared PC: user_B does NOT see user_A's crash recovery snapshot", !recForUserB.HasValue);

            // --- Scenario 3 & 6b: Network drop at submit -> durable offline queue -> shared PC isolation -> flush with Idempotency-Key ---
            const string mockBase = "https://mock-resilience.local";
            using var deadHandler = new TestHttpHandler(_ => throw new HttpRequestException("Simulated network drop"));
            using var deadClient = new ApiClient(deadHandler)
            {
                PerAttemptTimeout = TimeSpan.FromMilliseconds(150),
                RetryDelay = TimeSpan.FromMilliseconds(50),
                MaxWakeDuration = TimeSpan.FromMilliseconds(250)
            };
            var offlineResp = await deadClient.PostJsonAsync(
                mockBase,
                "/api/sessions/att_test_99/sync-result",
                new { score1000 = 840, recoveredAfterCrash = true, recoveryCount = 1 },
                bearerToken: "tok_A",
                idempotencyKey: "sync:user_A:att_test_99",
                queueOnFailure: true,
                userId: "user_A",
                attemptId: "att_test_99",
                examTitle: "MO-210 Testing",
                score1000: 840);
            Assert("3a. Network drop at submit queues durably (QueuedOffline=true)", !offlineResp.Ok && offlineResp.QueuedOffline);
            Assert("3b. Queue file persists across restart for user_A (count=1)", ApiClient.GetPendingItems("user_A").Count == 1);
            Assert("6b. Shared PC: user_B sees 0 pending items from user_A", ApiClient.GetPendingItems("user_B").Count == 0);

            // Deterministic mock backend (zero Windows URLACL/firewall/proxy flakiness) verifying exact flush + Idempotency-Key + user_B isolation
            int serverPostCount = 0;
            string receivedIdemKey = "";
            string receivedAuth = "";
            string receivedBody = "";
            using var liveHandler = new TestHttpHandler(req =>
            {
                var p = req.RequestUri?.AbsolutePath ?? "";
                if (p == "/health")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };

                Interlocked.Increment(ref serverPostCount);
                receivedIdemKey = req.Headers.TryGetValues("Idempotency-Key", out var ik) ? (ik.FirstOrDefault() ?? "") : "";
                receivedAuth = req.Headers.Authorization?.ToString() ?? "";
                receivedBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
            });

            using var liveClient = new ApiClient(liveHandler)
            {
                PerAttemptTimeout = TimeSpan.FromSeconds(2),
                RetryDelay = TimeSpan.FromMilliseconds(100),
                MaxWakeDuration = TimeSpan.FromSeconds(4)
            };
            // User B tries to flush -> MUST NOT send User A's item!
            var flushB = await liveClient.FlushPendingPostsDetailedAsync("tok_B", "user_B", forceNow: true);
            Assert("6c. Shared PC: flushing as user_B sends 0 of user_A's items",
                flushB.Sent == 0 && serverPostCount == 0,
                $"sent={flushB.Sent} serverPosts={serverPostCount}");

            // User A logs in and clicks "Đồng bộ ngay" -> sends exactly once with exact Idempotency-Key & tok_A & recovery metadata!
            var flushA = await liveClient.FlushPendingPostsDetailedAsync("tok_A", "user_A", forceNow: true);
            Assert("3c. Flushing as user_A sends 1 item with exact Idempotency-Key & token",
                flushA.Sent == 1 && flushA.Remaining == 0 && serverPostCount == 1
                && receivedIdemKey == "sync:user_A:att_test_99"
                && receivedAuth == "Bearer tok_A"
                && receivedBody.Contains("recoveredAfterCrash"),
                $"sent={flushA.Sent} rem={flushA.Remaining} err={flushA.LastError} posts={serverPostCount} idem={receivedIdemKey} auth={receivedAuth}");
            Assert("3d. Queue is clean after successful flush", ApiClient.GetPendingItems("user_A").Count == 0);

            // --- Blocker #2A: Enqueue during active async flush MUST NOT lose newly added items ---
            ApiClient.EnqueuePendingPost(mockBase, "/api/sessions/att_b2_first/sync-result", "{\"score1000\":710}",
                "sync:user_A:att_b2_first", userId: "user_A", attemptId: "att_b2_first", examTitle: "Exam First", score1000: 710);

            var postEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releasePost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var slowFlushHandler = new AsyncTestHttpHandler(async req =>
            {
                if ((req.RequestUri?.AbsolutePath ?? "") == "/health")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };

                postEntered.TrySetResult();
                await releasePost.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
            });
            using var slowFlushClient = new ApiClient(slowFlushHandler);
            var inFlightFlush = slowFlushClient.FlushPendingPostsDetailedAsync("tok_A", "user_A", forceNow: true);
            await postEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Student submits a second exam offline while the first flush is awaiting network response!
            ApiClient.EnqueuePendingPost(mockBase, "/api/sessions/att_b2_second/sync-result", "{\"score1000\":880}",
                "sync:user_A:att_b2_second", userId: "user_A", attemptId: "att_b2_second", examTitle: "Exam Second", score1000: 880);

            releasePost.TrySetResult();
            var b2aFlushRes = await inFlightFlush;
            var afterB2a = ApiClient.GetPendingItems("user_A");
            Assert("B2.1 Selective post-flush delete preserves item enqueued mid-flush",
                b2aFlushRes.Sent == 1 && afterB2a.Count == 1 && afterB2a[0].AttemptId == "att_b2_second",
                $"sent={b2aFlushRes.Sent} remainingCount={afterB2a.Count}");

            // Clean up att_b2_second and test B2.2: two concurrent in-process flushes only run 1 flush
            int b2InProcPosts = 0;
            using var inProcRaceHandler = new AsyncTestHttpHandler(async req =>
            {
                if ((req.RequestUri?.AbsolutePath ?? "") == "/health")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };
                Interlocked.Increment(ref b2InProcPosts);
                await Task.Delay(250);
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
            });
            using var raceClient = new ApiClient(inProcRaceHandler);
            // Ensure att_b2_second is in queue (re-enqueue if B2.1 bug wiped it during RED run)
            ApiClient.EnqueuePendingPost(mockBase, "/api/sessions/att_b2_second/sync-result", "{\"score1000\":880}",
                "sync:user_A:att_b2_second", userId: "user_A", attemptId: "att_b2_second", examTitle: "Exam Second", score1000: 880);
            await Task.WhenAll(
                raceClient.FlushPendingPostsDetailedAsync("tok_A", "user_A", forceNow: true),
                raceClient.FlushPendingPostsDetailedAsync("tok_A", "user_A", forceNow: true));
            Assert("B2.2 Concurrent in-process flushes allow only 1 active flush (posts=1)",
                b2InProcPosts == 1 && ApiClient.GetPendingItems("user_A").Count == 0,
                $"inProcPosts={b2InProcPosts}");

            // --- Blocker #2B: Cross-process mutual exclusion across TWO real OS processes ---
            ApiClient.EnqueuePendingPost(mockBase, "/api/sessions/att_b2_xproc/sync-result", "{\"score1000\":910}",
                "sync:user_A:att_b2_xproc", userId: "user_A", attemptId: "att_b2_xproc", examTitle: "CrossProc Exam", score1000: 910);
            var hitLog = Path.Combine(tmp, "xproc_hits.log");
            var exePath = Environment.ProcessPath!;
            var childStartInfo = new System.Diagnostics.ProcessStartInfo(exePath)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            childStartInfo.ArgumentList.Add("--self-test-flush-proc");
            childStartInfo.ArgumentList.Add(queueFile);
            childStartInfo.ArgumentList.Add(hitLog);
            childStartInfo.ArgumentList.Add("450");

            using var parentXProcHandler = new AsyncTestHttpHandler(async req =>
            {
                if ((req.RequestUri?.AbsolutePath ?? "") == "/health")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };
                AppendHitLine(hitLog, "PARENT_POST");
                await Task.Delay(450);
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
            });
            using var parentXProcClient = new ApiClient(parentXProcHandler);

            using var childProc = System.Diagnostics.Process.Start(childStartInfo)!;
            // Give child ~80ms so both processes overlap on the flush window
            await Task.Delay(80);
            var parentFlushTask = parentXProcClient.FlushPendingPostsDetailedAsync("tok_A", "user_A", forceNow: true);
            await Task.WhenAll(parentFlushTask, childProc.WaitForExitAsync());

            var xprocHits = File.Exists(hitLog)
                ? File.ReadAllLines(hitLog).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray()
                : Array.Empty<string>();
            Assert("B2.3 Cross-process flush lock ensures at most 1 flush across 2 OS processes",
                xprocHits.Length == 1 && ApiClient.GetPendingItems("user_A").Count == 0,
                $"xprocHits={xprocHits.Length} ({string.Join(",", xprocHits)}) rem={ApiClient.GetPendingItems("user_A").Count}");

            // --- Blocker #3: Multi-project submitted snapshots, Project >= 2 restore, LMS package restore after %TEMP% wipe, and RemainingSeconds == 0 ---
            var b3RecDir = Path.Combine(tmp, "RecoveryB3");
            AutoSnapshotManager.RootDirOverrideForTest = b3RecDir;
            try
            {
                var lmsDlDir = Path.Combine(tmp, "LmsEphemeralDownload");
                Directory.CreateDirectory(lmsDlDir);
                var starterP1 = Path.Combine(lmsDlDir, "p1_starter.xlsx");
                var starterP2 = Path.Combine(lmsDlDir, "p2_starter.xlsx");
                WorkbookBuilder.Build(WorkbookSpec.FromJson("""{"sheets":[{"name":"Sales","blocks":[{"at":"A1","rows":[["Val"],[0]]}]}]}"""), starterP1);
                WorkbookBuilder.Build(WorkbookSpec.FromJson("""{"sheets":[{"name":"Report","blocks":[{"at":"A1","rows":[["Val"],[0]]}]}]}"""), starterP2);

                var examJsonB3 = """
                {
                  "id": "b3-multi-lms",
                  "title": "Blocker 3 Multi-Project LMS Exam",
                  "app": "excel",
                  "durationMinutes": 50,
                  "passingScore": 700,
                  "projects": [
                    {
                      "id": "p1",
                      "title": "Project 1",
                      "template": "starter/p1_starter.xlsx",
                      "tasks": [
                        {
                          "id": "t1",
                          "text": "Set Sales!A2 to 150",
                          "checks": [{ "type": "cellValue", "sheet": "Sales", "cell": "A2", "expected": "150", "points": 5 }]
                        }
                      ]
                    },
                    {
                      "id": "p2",
                      "title": "Project 2",
                      "template": "starter/p2_starter.xlsx",
                      "tasks": [
                        {
                          "id": "t2",
                          "text": "Set Report!A2 to 250",
                          "checks": [{ "type": "cellValue", "sheet": "Report", "cell": "A2", "expected": "250", "points": 5 }]
                        }
                      ]
                    }
                  ]
                }
                """;
                var lmsPkgFile = Path.Combine(lmsDlDir, "session_att_b3_lms.mospractice");
                using (var z = System.IO.Compression.ZipFile.Open(lmsPkgFile, System.IO.Compression.ZipArchiveMode.Create))
                {
                    using (var sw = new StreamWriter(z.CreateEntry("exam.json").Open(), new UTF8Encoding(false)))
                        sw.Write(examJsonB3);
                    using (var sw = new StreamWriter(z.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
                        sw.Write("""{"attemptId":"att_b3_lms","mode":"testing","app":"excel"}""");
                    using (var e1 = z.CreateEntry("starter/p1_starter.xlsx").Open())
                    using (var f1 = File.OpenRead(starterP1)) f1.CopyTo(e1);
                    using (var e2 = z.CreateEntry("starter/p2_starter.xlsx").Open())
                    using (var f2 = File.OpenRead(starterP2)) f2.CopyTo(e2);
                }

                string oldWorkRoot;
                string oldExtractDir;
                using (var formBeforeCrash = new BottomExamBarForm(null, "testing", "excel", false, "off", new System.Drawing.Size(1366, 768)))
                {
                    formBeforeCrash.SuppressOfficeLaunchForSelfTest = true;
                    var loadedPkg = MosPackageLoader.Load(lmsPkgFile, "testing");
                    oldExtractDir = loadedPkg.BaseDir;
                    oldWorkRoot = formBeforeCrash.WorkRootForTest;
                    formBeforeCrash.LoadExamPackage(loadedPkg with { AttemptId = "att_b3_lms", Mode = "testing" }, initialElapsedSec: 1200);
                    formBeforeCrash.SetTestSessionContext("user_A", remainingSec: 1800);

                    // Solve Project 1 -> Submit Project 1 (advances to Project 2)
                    var p1Work = formBeforeCrash.ProjectWorkFilesForTest["p1"];
                    WorkbookBuilder.Build(WorkbookSpec.FromJson("""{"sheets":[{"name":"Sales","blocks":[{"at":"A1","rows":[["Val"],[150]]}]}]}"""), p1Work);
                    formBeforeCrash.SubmitCurrentProjectHeadlessForTest();

                    // Solve Project 2 -> Clock ticks down to 0 seconds right when crash snapshot runs!
                    var p2Work = formBeforeCrash.ProjectWorkFilesForTest["p2"];
                    WorkbookBuilder.Build(WorkbookSpec.FromJson("""{"sheets":[{"name":"Report","blocks":[{"at":"A1","rows":[["Val"],[250]]}]}]}"""), p2Work);
                    formBeforeCrash.SetTestSessionContext("user_A", remainingSec: 0);
                    formBeforeCrash.TriggerAutoSnapshotForTest();
                }

                // Simulate OS crash + %TEMP% cleanup wiping original LMS download, extracted package dir, and old _workRoot!
                try { Directory.Delete(lmsDlDir, true); } catch { }
                try { if (Directory.Exists(oldExtractDir)) Directory.Delete(oldExtractDir, true); } catch { }
                try { if (Directory.Exists(oldWorkRoot)) Directory.Delete(oldWorkRoot, true); } catch { }

                var b3Mgr = new AutoSnapshotManager(b3RecDir);
                var b3Rec = b3Mgr.TryFindLatestValid("user_A");
                using (var formAfterCrash = new BottomExamBarForm(null, "testing", "excel", false, "off", new System.Drawing.Size(1366, 768)))
                {
                    formAfterCrash.SuppressOfficeLaunchForSelfTest = true;
                    formAfterCrash.SetTestSessionContext("user_A", remainingSec: 3000);
                    if (b3Rec.HasValue)
                        formAfterCrash.RestoreFromRecovery(b3Rec.Value.Manifest, b3Rec.Value.DocumentPath);

                    Assert("B3.1 LMS .mospractice package recovers even after %TEMP% download & extract dir wiped",
                        formAfterCrash.CurrentExamForTest != null && formAfterCrash.CurrentExamForTest.Id == "b3-multi-lms",
                        $"exam={(formAfterCrash.CurrentExamForTest?.Id ?? "null")}");

                    bool onProj2 = formAfterCrash.CurrentProjIdxForTest == 1
                        && formAfterCrash.ProjectWorkFilesForTest.ContainsKey("p2")
                        && File.Exists(formAfterCrash.ProjectWorkFilesForTest["p2"]);
                    Assert("B3.2 Restores active Project 2 work file (index=1) instead of leaving Project 1 starter",
                        onProj2,
                        $"projIdx={formAfterCrash.CurrentProjIdxForTest} keys={string.Join(",", formAfterCrash.ProjectWorkFilesForTest.Keys)}");

                    int recoveredScore = formAfterCrash.CurrentExamForTest != null ? formAfterCrash.EvaluateAllForTest().Score1000 : -1;
                    Assert("B3.3 Previously submitted Project 1 snapshot + recovered Project 2 both score 1000/1000",
                        recoveredScore == 1000,
                        $"score1000={recoveredScore}");

                    Assert("B3.4 Testing RemainingSeconds == 0 stays 0 on recovery (never resets to 3000)",
                        formAfterCrash.RemainingSecForTest == 0,
                        $"remainingSec={formAfterCrash.RemainingSecForTest}");
                }
            }
            finally
            {
                AutoSnapshotManager.RootDirOverrideForTest = null;
            }

            // --- Blocker #4: Ownerless Recovery (Option B passive isolation) & Ownerless Queue (Option A only for sync-result) ---
            var b4RecDir = Path.Combine(tmp, "RecoveryB4");
            var b4Mgr = new AutoSnapshotManager(b4RecDir);
            var b4SnapRes = b4Mgr.SaveAtomicSnapshot("att_ownerless_snap", workDoc, new RecoveryManifest
            {
                UserId = "", // Ownerless legacy / guest crash snapshot
                AttemptId = "att_ownerless_snap",
                Mode = "testing",
                RemainingSeconds = 1200
            });
            var b4SnapFilesBefore = Directory.GetFiles(b4RecDir).Length;
            Assert("B4.1 Ownerless recovery snapshot never auto-shows for any account or guest, and is not deleted",
                b4SnapRes.Ok
                && !b4Mgr.TryFindLatestValid("user_B").HasValue
                && !b4Mgr.TryFindLatestValid("").HasValue
                && !b4Mgr.TryFindLatestValid(null).HasValue
                && Directory.GetFiles(b4RecDir).Length == b4SnapFilesBefore);

            // Seed 3 ownerless queue items (UserId == ""):
            // - sync-result owned by user_B on server (200)
            // - sync-result owned by someone else / ownerless on server (403)
            // - non-sync-result endpoint (/api/attempts/start)
            ApiClient.EnqueuePendingPost(mockBase, "/api/sessions/att_unclaimed_mine/sync-result", "{\"score1000\":810}",
                "unclaimed:mine", userId: "", attemptId: "att_unclaimed_mine", examTitle: "Unclaimed Mine", score1000: 810);
            ApiClient.EnqueuePendingPost(mockBase, "/api/sessions/att_unclaimed_other/sync-result", "{\"score1000\":790}",
                "unclaimed:other", userId: "", attemptId: "att_unclaimed_other", examTitle: "Unclaimed Other", score1000: 790);
            ApiClient.EnqueuePendingPost(mockBase, "/api/attempts/start", "{\"examId\":\"mo210\"}",
                "unclaimed:non_sync", userId: "", attemptId: "", examTitle: "Non Sync", score1000: 0);

            int b4AutoPosts = 0;
            using var b4AutoHandler = new TestHttpHandler(req =>
            {
                if ((req.RequestUri?.AbsolutePath ?? "") == "/health")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };
                Interlocked.Increment(ref b4AutoPosts);
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
            });
            using var b4AutoClient = new ApiClient(b4AutoHandler);
            var b4AutoFlushUser = await b4AutoClient.FlushPendingPostsDetailedAsync("tok_B", "user_B", forceNow: true);
            var b4AutoFlushAnon = await b4AutoClient.FlushPendingPostsAsync("tok_B");
            var rawLinesAfterAuto = File.Exists(queueFile) ? File.ReadAllLines(queueFile).Count(l => !string.IsNullOrWhiteSpace(l)) : 0;
            Assert("B4.2 Ownerless queue items never auto-show, never auto-flush for any account, and are not deleted",
                ApiClient.GetPendingItems("user_B").Count == 0
                && ApiClient.GetPendingItems("").Count == 0
                && ApiClient.GetPendingItems(null).Count == 0
                && b4AutoFlushUser.Sent == 0
                && b4AutoFlushAnon == 0
                && b4AutoPosts == 0
                && rawLinesAfterAuto == 3,
                $"pendingForB={ApiClient.GetPendingItems("user_B").Count} autoPosts={b4AutoPosts} rawLines={rawLinesAfterAuto}");

            // Option A verification: explicit ClaimUnclaimedSyncResultsAsync ONLY sends /sync-result items,
            // removes the 200-OK item owned by user_B, keeps 403 item isolated with UserId=="", and never touches non-sync-result items!
            var b4ClaimPaths = new List<string>();
            using var b4ClaimHandler = new TestHttpHandler(req =>
            {
                var p = req.RequestUri?.AbsolutePath ?? "";
                if (p == "/health")
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };
                lock (b4ClaimPaths) b4ClaimPaths.Add(p);
                if (p.Contains("att_unclaimed_mine", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                { Content = new StringContent("{\"detail\":\"Forbidden\"}", Encoding.UTF8, "application/json") };
            });
            using var b4ClaimClient = new ApiClient(b4ClaimHandler);
            Assert("B4.3a GetUnclaimedSyncResultCount counts only /sync-result ownerless items (2 of 3)",
                ApiClient.GetUnclaimedSyncResultCount() == 2);
            var claimRes = await b4ClaimClient.ClaimUnclaimedSyncResultsAsync("tok_B", "user_B");
            var remainingRaw = File.Exists(queueFile) ? File.ReadAllLines(queueFile).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray() : Array.Empty<string>();
            Assert("B4.3b Option A claims owned sync-result (200), keeps 403 sync-result & non-sync-result isolated without UserId mutation",
                claimRes.Sent == 1
                && claimRes.Remaining == 1
                && claimRes.Failed == 1
                && b4ClaimPaths.Count == 2
                && !b4ClaimPaths.Any(p => p.Contains("/api/attempts/start", StringComparison.Ordinal))
                && remainingRaw.Length == 2
                && remainingRaw.Any(l => l.Contains("att_unclaimed_other") && l.Contains("\"userId\":\"\""))
                && remainingRaw.Any(l => l.Contains("/api/attempts/start") && l.Contains("\"userId\":\"\"")),
                $"sent={claimRes.Sent} rem={claimRes.Remaining} paths={string.Join(",", b4ClaimPaths)} rawLen={remainingRaw.Length}");

            // -----------------------------------------------------------------
            // BLOCKER #6 REPRODUCTION SUITE:
            // One-time %LOCALAPPDATA% migration, history.jsonl deduplicated merge,
            // newer-file & corrupt-JSON guard, non-resurrection after delete,
            // 3-dir Logout (CertiLab + MosPractice + ExcelPractice), and unified CertiLab DataDir.
            // -----------------------------------------------------------------
            var prevAppDataOverride = ExamLibrary.LocalAppDataRootOverride;
            var b6Root = Path.Combine(tmp, "b6_appdata");
            try
            {
                ExamLibrary.LocalAppDataRootOverride = b6Root;
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();

                // B6.1: ExamLibrary.DataDir (shared by Core & Excel-DNA Add-in) must write to CertiLab
                var examLibDir = ExamLibrary.DataDir;
                Assert("B6.1 ExamLibrary.DataDir points to %LOCALAPPDATA%\\CertiLab (shared with Excel-DNA Add-in)",
                    string.Equals(Path.GetFileName(examLibDir.TrimEnd('\\', '/')), "CertiLab", StringComparison.OrdinalIgnoreCase),
                    $"actual={examLibDir}");

                // Setup B6.2 + B6.3 + B6.4 in a fresh sandboxed root (no pre-existing .migration-v2.done marker)
                var b6MigRoot = Path.Combine(tmp, "b6_mig_appdata");
                ExamLibrary.LocalAppDataRootOverride = b6MigRoot;
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();
                var dirCerti = Path.Combine(b6MigRoot, "CertiLab");
                var dirMos = Path.Combine(b6MigRoot, "MosPractice");
                var dirExcel = Path.Combine(b6MigRoot, "ExcelPractice");
                Directory.CreateDirectory(dirCerti);
                Directory.CreateDirectory(dirMos);
                Directory.CreateDirectory(dirExcel);

                // History files across all 3 directories (with duplicate + corrupt JSON line)
                File.WriteAllLines(Path.Combine(dirCerti, "history.jsonl"), new[]
                {
                    "{\"at\":\"2026-12-27T10:00:00Z\",\"app\":\"excel\",\"title\":\"Exam C1\",\"mode\":\"training\",\"score1000\":800,\"passed\":true}",
                    "{corrupt_line_in_certilab",
                    "{\"at\":\"2026-12-27T11:00:00Z\",\"app\":\"word\",\"title\":\"Exam C2\",\"mode\":\"testing\",\"score1000\":900,\"passed\":true}"
                });
                File.WriteAllLines(Path.Combine(dirMos, "history.jsonl"), new[]
                {
                    "{\"at\":\"2026-12-25T09:00:00Z\",\"app\":\"excel\",\"title\":\"Exam M1\",\"mode\":\"training\",\"score1000\":700,\"passed\":true}",
                    "{\"at\":\"2026-12-27T10:00:00Z\",\"app\":\"excel\",\"title\":\"Exam C1\",\"mode\":\"training\",\"score1000\":800,\"passed\":true}",
                    "{corrupt_line_in_mos",
                    "{\"at\":\"2026-12-26T09:30:00Z\",\"app\":\"powerpoint\",\"title\":\"Exam M2\",\"mode\":\"testing\",\"score1000\":750,\"passed\":true}"
                });
                File.WriteAllLines(Path.Combine(dirExcel, "history.jsonl"), new[]
                {
                    "{\"at\":\"2026-12-20T08:00:00Z\",\"app\":\"excel\",\"title\":\"Exam E0\",\"mode\":\"training\",\"score1000\":650,\"passed\":false}"
                });

                // Newer vs older JSON files + corrupt newer legacy file
                var tOld = new DateTime(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
                var tNew = new DateTime(2026, 12, 28, 0, 0, 0, DateTimeKind.Utc);

                var certiSession = Path.Combine(dirCerti, "saved-session.json");
                var mosSession = Path.Combine(dirMos, "saved-session.json");
                File.WriteAllText(certiSession, "{\"examId\":\"new-certilab\"}");
                File.SetLastWriteTimeUtc(certiSession, tNew);
                File.WriteAllText(mosSession, "{\"examId\":\"old-mos\"}");
                File.SetLastWriteTimeUtc(mosSession, tOld);

                var certiPrefs = Path.Combine(dirCerti, "desktop-prefs.json");
                var mosPrefs = Path.Combine(dirMos, "desktop-prefs.json");
                File.WriteAllText(certiPrefs, "{\"uiLang\":\"vi\"}");
                File.SetLastWriteTimeUtc(certiPrefs, tOld);
                File.WriteAllText(mosPrefs, "{\"uiLang\":\"en\"}");
                File.SetLastWriteTimeUtc(mosPrefs, tNew);

                var certiSettings = Path.Combine(dirCerti, "settings.json");
                var mosSettings = Path.Combine(dirMos, "settings.json");
                File.WriteAllText(certiSettings, "{\"Language\":\"vi\"}");
                File.SetLastWriteTimeUtc(certiSettings, tOld);
                File.WriteAllText(mosSettings, "{corrupt_newer_settings_json");
                File.SetLastWriteTimeUtc(mosSettings, tNew);

                AppBrand.EnsureDataMigrated();

                var mergedHistLines = File.ReadAllLines(Path.Combine(dirCerti, "history.jsonl"))
                    .Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
                var recentLoaded = CertiLabWebHomeForm.LoadRecentHistory();
                Assert("B6.2 Merges history.jsonl across CertiLab/MosPractice/ExcelPractice (deduped, skips corrupt lines, preserves source files)",
                    mergedHistLines.Length == 5
                    && recentLoaded.Count == 5
                    && File.Exists(Path.Combine(dirMos, "history.jsonl"))
                    && File.Exists(Path.Combine(dirExcel, "history.jsonl")),
                    $"mergedLines={mergedHistLines.Length} recentLoaded={recentLoaded.Count}");

                var markerPath = Path.Combine(dirCerti, ".migration-v2.done");
                var afterSession = File.ReadAllText(certiSession);
                var afterPrefs = File.ReadAllText(certiPrefs);
                var afterSettings = File.ReadAllText(certiSettings);
                Assert("B6.3 Preserves newer target JSON, upgrades older target from newer valid legacy, rejects corrupt newer legacy & writes marker",
                    afterSession.Contains("new-certilab", StringComparison.Ordinal)
                    && afterPrefs.Contains("\"en\"", StringComparison.Ordinal)
                    && afterSettings.Contains("\"vi\"", StringComparison.Ordinal)
                    && File.Exists(markerPath),
                    $"session={afterSession} prefs={afterPrefs} settings={afterSettings} marker={File.Exists(markerPath)}");

                // B6.4: Delete saved-session.json in CertiLab, simulate app restart -> must NOT resurrect from MosPractice!
                File.Delete(certiSession);
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();
                AppBrand.EnsureDataMigrated();
                Assert("B6.4 One-time marker prevents deleted/flushed files from resurrecting on app restart",
                    !File.Exists(certiSession) && File.Exists(mosSession),
                    $"certiSessionExists={File.Exists(certiSession)}");

                // B6.5: Logout must clear auth in ALL THREE dirs (CertiLab, MosPractice, ExcelPractice);
                // reopening app must stay logged out even if legacy dirs had auth.dpapi / auth-session.dat / settings.json LmsToken!
                var b6LogoutRoot = Path.Combine(tmp, "b6_logout_appdata");
                ExamLibrary.LocalAppDataRootOverride = b6LogoutRoot;
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();

                var loCerti = Path.Combine(b6LogoutRoot, "CertiLab");
                var loMos = Path.Combine(b6LogoutRoot, "MosPractice");
                var loExcel = Path.Combine(b6LogoutRoot, "ExcelPractice");
                Directory.CreateDirectory(loCerti);
                Directory.CreateDirectory(loMos);
                Directory.CreateDirectory(loExcel);

                SecureAuthStore.Save(new SavedAuthSession
                {
                    ServerUrl = "https://certilab.example",
                    Token = "jwt_secret_123",
                    UserId = "u_123",
                    DisplayName = "Student One",
                    Role = "student"
                });
                var dpapiBytes = File.ReadAllBytes(Path.Combine(loCerti, "auth.dpapi"));
                foreach (var d in new[] { loCerti, loMos, loExcel })
                {
                    File.WriteAllBytes(Path.Combine(d, "auth.dpapi"), dpapiBytes);
                    File.WriteAllBytes(Path.Combine(d, "auth-session.dat"), dpapiBytes);
                    File.WriteAllBytes(Path.Combine(d, "auth.dat"), dpapiBytes);
                    File.WriteAllText(Path.Combine(d, "settings.json"), "{\"LmsUrl\":\"https://certilab.example\",\"LmsToken\":\"addin_tok_123\",\"Language\":\"vi\"}");
                }

                AppBrand.EnsureDataMigrated();
                var beforeLogout = SecureAuthStore.Load();
                SecureAuthStore.Logout();

                // Simulate full app reopen
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();
                AppBrand.EnsureDataMigrated();
                var afterReopen = SecureAuthStore.Load();
                var (_, addinTokAfterLogout, _) = ExamLibrary.GetLms();
                bool anyLegacyAuthFileLeft = new[] { loCerti, loMos, loExcel }.Any(d =>
                    File.Exists(Path.Combine(d, "auth.dpapi"))
                    || File.Exists(Path.Combine(d, "auth-session.dat"))
                    || File.Exists(Path.Combine(d, "auth.dat"))
                    || File.ReadAllText(Path.Combine(d, "settings.json")).Contains("addin_tok_123", StringComparison.Ordinal));

                Assert("B6.5 Logout invalidates auth across CertiLab/MosPractice/ExcelPractice; reopening app stays signed out",
                    beforeLogout.IsSignedIn
                    && !afterReopen.IsSignedIn
                    && string.IsNullOrEmpty(addinTokAfterLogout)
                    && !anyLegacyAuthFileLeft,
                    $"before={beforeLogout.IsSignedIn} after={afterReopen.IsSignedIn} addinTok='{addinTokAfterLogout}' anyLegacyLeft={anyLegacyAuthFileLeft}");

                // -----------------------------------------------------------------
                // COMMIT 2 SUITE:
                // - Queue lock contention: never read/write queue unlocked; spool aside & merge once lock frees.
                // - Journaled cross-process migration: PID temp files, only seal .migration-v2.done when ALL items succeed,
                //   and Logout / ClearSavedSession record journal entries even while legacy files are locked!
                // -----------------------------------------------------------------
                var c2QueueFile = Path.Combine(tmp, "c2_queue", "pending-sync.jsonl");
                Directory.CreateDirectory(Path.GetDirectoryName(c2QueueFile)!);
                File.WriteAllText(c2QueueFile, "");
                ApiClient.PendingQueuePathOverride = c2QueueFile;

                using (var heldRwLock = new FileStream(c2QueueFile + ".rw.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                using (var heldQueueExcl = new FileStream(c2QueueFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    ApiClient.EnqueuePendingPost(
                        mockBase,
                        "/api/sessions/att_c2_spool/sync-result",
                        "{\"score1000\":925}",
                        "idem-c2-spool-1",
                        userId: "user_C2",
                        attemptId: "att_c2_spool",
                        examTitle: "Spool Exam C2",
                        score1000: 925);
                }
                var afterSpoolDrain = ApiClient.GetPendingItems("user_C2");
                var spoolDir = Path.Combine(Path.GetDirectoryName(c2QueueFile)!, "pending-spool");
                int leftoverSpool = Directory.Exists(spoolDir) ? Directory.GetFiles(spoolDir, "spool_*.json").Length : 0;
                Assert("C2.1 Queue lock contention spools submission without touching locked queue and merges cleanly after unlock",
                    afterSpoolDrain.Count == 1
                    && afterSpoolDrain[0].IdempotencyKey == "idem-c2-spool-1"
                    && afterSpoolDrain[0].Score1000 == 925
                    && leftoverSpool == 0,
                    $"count={afterSpoolDrain.Count} leftoverSpool={leftoverSpool}");

                // C2.2: Locked legacy history.jsonl blocks .migration-v2.done; ClearSavedSession records journal so deleted session never resurrects
                var c2PartRoot = Path.Combine(tmp, "c2_partial_mig");
                ExamLibrary.LocalAppDataRootOverride = c2PartRoot;
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();
                var c2PartCerti = Path.Combine(c2PartRoot, "CertiLab");
                var c2PartMos = Path.Combine(c2PartRoot, "MosPractice");
                Directory.CreateDirectory(c2PartMos);
                File.WriteAllLines(Path.Combine(c2PartMos, "history.jsonl"), new[]
                {
                    "{\"at\":\"2026-12-21T08:00:00Z\",\"app\":\"excel\",\"title\":\"Locked H1\",\"mode\":\"training\",\"score1000\":810,\"passed\":true}",
                    "{\"at\":\"2026-12-22T08:00:00Z\",\"app\":\"word\",\"title\":\"Locked H2\",\"mode\":\"testing\",\"score1000\":840,\"passed\":true}"
                });
                File.WriteAllText(Path.Combine(c2PartMos, "saved-session.json"), "{\"examId\":\"mos-sess-c2\"}");
                File.WriteAllText(Path.Combine(c2PartMos, "desktop-prefs.json"), "{\"uiLang\":\"en\"}");

                bool markerWhileLocked;
                bool sessionMigratedFirstPass;
                using (var lockedHist = new FileStream(Path.Combine(c2PartMos, "history.jsonl"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    AppBrand.EnsureDataMigrated();
                    markerWhileLocked = File.Exists(Path.Combine(c2PartCerti, ExamLibrary.MigrationMarkerFileName));
                    sessionMigratedFirstPass = File.Exists(Path.Combine(c2PartCerti, "saved-session.json"));
                    // User finishes/clears saved session before second migration run
                    ExamSessionController.ClearSavedSession(Path.Combine(c2PartCerti, "saved-session.json"));
                }
                // Now MosPractice\history.jsonl is unlocked -> simulate app restart
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();
                AppBrand.EnsureDataMigrated();
                var c2HistLines = File.Exists(Path.Combine(c2PartCerti, "history.jsonl"))
                    ? File.ReadAllLines(Path.Combine(c2PartCerti, "history.jsonl")).Where(l => !string.IsNullOrWhiteSpace(l)).ToArray()
                    : Array.Empty<string>();
                Assert("C2.2 Locked file defers .migration-v2.done; retry migrates unlocked history without resurrecting cleared saved-session",
                    !markerWhileLocked
                    && sessionMigratedFirstPass
                    && c2HistLines.Length == 2
                    && File.Exists(Path.Combine(c2PartCerti, ExamLibrary.MigrationMarkerFileName))
                    && !File.Exists(Path.Combine(c2PartCerti, "saved-session.json")),
                    $"markerWhileLocked={markerWhileLocked} sessFirst={sessionMigratedFirstPass} histLines={c2HistLines.Length} markerAfter={File.Exists(Path.Combine(c2PartCerti, ExamLibrary.MigrationMarkerFileName))} sessResurrected={File.Exists(Path.Combine(c2PartCerti, "saved-session.json"))}");

                // C2.3: Legacy auth.dpapi & settings.json locked -> Logout() -> unlock -> restart & EnsureDataMigrated -> STILL NOT SIGNED IN!
                var c2LoRoot = Path.Combine(tmp, "c2_locked_logout");
                ExamLibrary.LocalAppDataRootOverride = c2LoRoot;
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();
                var c2LoCerti = Path.Combine(c2LoRoot, "CertiLab");
                var c2LoMos = Path.Combine(c2LoRoot, "MosPractice");
                Directory.CreateDirectory(c2LoMos);
                File.WriteAllBytes(Path.Combine(c2LoMos, "auth.dpapi"), dpapiBytes);
                File.WriteAllText(Path.Combine(c2LoMos, "settings.json"), "{\"LmsUrl\":\"https://certilab.example\",\"LmsToken\":\"locked_tok_999\",\"Language\":\"vi\"}");

                using (var lockAuth = new FileStream(Path.Combine(c2LoMos, "auth.dpapi"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var lockSet = new FileStream(Path.Combine(c2LoMos, "settings.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    AppBrand.EnsureDataMigrated();
                    SecureAuthStore.Logout();
                }
                // Legacy auth files are now unlocked on disk! Simulate full app restart:
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();
                AppBrand.EnsureDataMigrated();
                var afterLockedLogout = SecureAuthStore.Load();
                var (_, addinTokLockedLogout, _) = ExamLibrary.GetLms();
                Assert("C2.3 Legacy auth locked -> Logout -> unlock -> restart remains signed out (journal prevents auth resurrection)",
                    !afterLockedLogout.IsSignedIn
                    && string.IsNullOrEmpty(addinTokLockedLogout)
                    && !File.Exists(Path.Combine(c2LoCerti, "auth.dpapi")),
                    $"isSignedIn={afterLockedLogout.IsSignedIn} addinTok='{addinTokLockedLogout}' authExists={File.Exists(Path.Combine(c2LoCerti, "auth.dpapi"))}");

                // C2.4: Two OS processes running EnsureDataMigrated simultaneously use cross-process lock & PID temp files cleanly
                var c2MpRoot = Path.Combine(tmp, "c2_multiproc_mig");
                var c2MpMos = Path.Combine(c2MpRoot, "MosPractice");
                Directory.CreateDirectory(Path.Combine(c2MpMos, "Exams"));
                File.WriteAllLines(Path.Combine(c2MpMos, "history.jsonl"),
                    Enumerable.Range(1, 30).Select(i => $"{{\"at\":\"2026-12-20T10:{i:00}:00Z\",\"app\":\"excel\",\"title\":\"MP {i}\",\"mode\":\"training\",\"score1000\":800,\"passed\":true}}"));
                for (int i = 1; i <= 5; i++)
                    File.WriteAllText(Path.Combine(c2MpMos, "Exams", $"e{i}.json"), $"{{\"id\":\"e{i}\"}}");

                ExamLibrary.LocalAppDataRootOverride = c2MpRoot;
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();
                var selfExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MosPractice.Desktop.exe");
                using var childMig = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(selfExe, $"--self-test-migrate-proc \"{c2MpRoot}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                AppBrand.EnsureDataMigrated();
                childMig?.WaitForExit(10000);
                var c2MpCerti = Path.Combine(c2MpRoot, "CertiLab");
                var mpHistCount = File.Exists(Path.Combine(c2MpCerti, "history.jsonl"))
                    ? File.ReadAllLines(Path.Combine(c2MpCerti, "history.jsonl")).Count(l => !string.IsNullOrWhiteSpace(l))
                    : 0;
                var leftoverTmpCount = Directory.Exists(c2MpCerti)
                    ? Directory.GetFiles(c2MpCerti, "*.tmp", SearchOption.AllDirectories).Length
                    : -1;
                Assert("C2.4 Two concurrent OS processes migrate cleanly with 30/30 history entries and 0 leftover .tmp files",
                    (childMig == null || childMig.ExitCode == 0)
                    && mpHistCount == 30
                    && File.Exists(Path.Combine(c2MpCerti, ExamLibrary.MigrationMarkerFileName))
                    && leftoverTmpCount == 0,
                    $"childExit={childMig?.ExitCode} mpHist={mpHistCount} leftoverTmp={leftoverTmpCount}");

                // -----------------------------------------------------------------
                // COMMIT 3 SUITE:
                // - Empty UserId recovered from JWT on Load(); if unrecoverable, SyncResultDetailedAsync still queues durably,
                //   surfaces on Trang chủ after re-login, and only sends when server confirms exact owner!
                // - Recovery cleared ONLY when server confirmed 200 OR item is verified durably on disk.
                // - 403/404/422 responses keep item in queue with status="needs_attention" and zero infinite auto-retries.
                // -----------------------------------------------------------------
                var c3AuthRoot = Path.Combine(tmp, "c3_jwt_appdata");
                ExamLibrary.LocalAppDataRootOverride = c3AuthRoot;
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();

                static string B64Url(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                var fakeJwt = $"{B64Url("{\"alg\":\"HS256\"}")}.{B64Url("{\"id\":\"u_jwt_recovered_77\",\"role\":\"student\"}")}.fakesig";
                SecureAuthStore.Save(new SavedAuthSession
                {
                    ServerUrl = mockBase,
                    Token = fakeJwt,
                    UserId = "", // Simulates legacy auth.dpapi missing UserId
                    DisplayName = "Học sinh nâng cấp",
                    Role = "student"
                });
                var c3Loaded = SecureAuthStore.Load();
                Assert("C3.1 Empty UserId in migrated auth.dpapi is automatically recovered from JWT payload on Load()",
                    c3Loaded.IsSignedIn && c3Loaded.UserId == "u_jwt_recovered_77",
                    $"isSignedIn={c3Loaded.IsSignedIn} userId='{c3Loaded.UserId}'");

                // C3.2: Unrecoverable UserId (non-JWT/opaque broken token) -> queues durably -> visible on Trang chủ after re-login -> only owner (200) sends!
                var c3QueueFile = Path.Combine(tmp, "c3_queue", "pending-sync.jsonl");
                Directory.CreateDirectory(Path.GetDirectoryName(c3QueueFile)!);
                ApiClient.PendingQueuePathOverride = c3QueueFile;

                var brokenAuth = new SavedAuthSession
                {
                    ServerUrl = mockBase,
                    Token = "opaque_non_jwt_token",
                    UserId = "",
                    DisplayName = "HS Mất UID"
                };
                var c3RelogResp = await SecureAuthStore.SyncResultDetailedAsync(
                    brokenAuth,
                    "att_c3_relogin_mine",
                    new { score1000 = 860, earnedPoints = 8.6, maxPoints = 10.0, elapsedSeconds = 120 },
                    examTitle: "MOS Excel Đề 1",
                    score1000: 860);

                var authUserB = new SavedAuthSession { ServerUrl = mockBase, Token = "tok_B", UserId = "user_B", DisplayName = "HS B" };
                var authUserA = new SavedAuthSession { ServerUrl = mockBase, Token = "tok_A", UserId = "user_A", DisplayName = "HS A" };
                var homeBannerForB_Before = CertiLabWebHomeForm.GetHomeUnclaimedSyncBanner(authUserB);

                using var c3OwnerHandler = new TestHttpHandler(req =>
                {
                    var p = req.RequestUri?.AbsolutePath ?? "";
                    if (p == "/health")
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };
                    var authHdr = req.Headers.Authorization?.Parameter ?? "";
                    if (p.Contains("att_c3_relogin_mine", StringComparison.Ordinal) && authHdr == "tok_A")
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
                    return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    { Content = new StringContent("{\"detail\":\"Forbidden\"}", Encoding.UTF8, "application/json") };
                });
                using var c3OwnerClient = new ApiClient(c3OwnerHandler);
                var claimByB = await c3OwnerClient.ClaimUnclaimedSyncResultsAsync(authUserB.Token, authUserB.UserId);
                var homeBannerForB_AfterReject = CertiLabWebHomeForm.GetHomeUnclaimedSyncBanner(authUserB);
                var homeBannerForA_AfterLogin = CertiLabWebHomeForm.GetHomeUnclaimedSyncBanner(authUserA);
                var claimByA = await c3OwnerClient.ClaimUnclaimedSyncResultsAsync(authUserA.Token, authUserA.UserId);

                Assert("C3.2 Unrecoverable UserId queues durably, shows on Trang chủ after login, blocks non-owner (403) & syncs when true owner logs in (200)",
                    c3RelogResp.QueuedOffline
                    && homeBannerForB_Before.Count == 1
                    && claimByB.Sent == 0
                    && homeBannerForB_AfterReject.Count == 0
                    && homeBannerForA_AfterLogin.Count == 1
                    && claimByA.Sent == 1
                    && ApiClient.GetUnclaimedSyncResultCount() == 0,
                    $"queued={c3RelogResp.QueuedOffline} bannerB1={homeBannerForB_Before.Count} claimB={claimByB.Sent} bannerB2={homeBannerForB_AfterReject.Count} bannerA={homeBannerForA_AfterLogin.Count} claimA={claimByA.Sent}");

                // C3.3: Recovery is NEVER cleared unless server confirmed 200 OR item is verified durably on disk!
                var c3RecDir = Path.Combine(tmp, "c3_recovery");
                var c3Mgr = new AutoSnapshotManager(c3RecDir);
                var c3Doc = Path.Combine(tmp, "c3_work.xlsx");
                File.WriteAllText(c3Doc, "student-precious-work");
                c3Mgr.SaveAtomicSnapshot("att_c3_keep", c3Doc, new RecoveryManifest
                {
                    UserId = "user_A",
                    AttemptId = "att_c3_keep",
                    ExamId = "mo210-sample-1",
                    ExamTitle = "Keep Recovery Test",
                    Mode = "testing",
                    RemainingSeconds = 600
                });
                var notQueuedResp = new ApiResponse(false, 500, "", "Disk error", "idem-never-written", QueuedOffline: false);
                var fakeQueuedResp = new ApiResponse(false, 500, "", "Lied flag", "idem-never-written", QueuedOffline: true);
                bool clearedOnFailure = BottomExamBarForm.ClearRecoveryIfSafe(c3Mgr, "att_c3_keep", "att_c3_keep", notQueuedResp);
                bool clearedOnFakeFlag = BottomExamBarForm.ClearRecoveryIfSafe(c3Mgr, "att_c3_keep", "att_c3_keep", fakeQueuedResp);
                bool stillRecoverableBeforeDurable = c3Mgr.TryFindLatestValid("user_A").HasValue;

                ApiClient.EnqueuePendingPost(mockBase, "/api/sessions/att_c3_keep/sync-result", "{\"score1000\":770}",
                    "idem-durably-written", userId: "user_A", attemptId: "att_c3_keep", score1000: 770);
                var realQueuedResp = new ApiResponse(false, 503, "", "Queued", "idem-durably-written", QueuedOffline: true);
                bool clearedAfterDurable = BottomExamBarForm.ClearRecoveryIfSafe(c3Mgr, "att_c3_keep", "att_c3_keep", realQueuedResp);
                bool goneAfterDurable = !c3Mgr.TryFindLatestValid("user_A").HasValue;

                Assert("C3.3 Recovery preserved when neither server 200 nor durable disk queue succeeded; cleared once durably queued",
                    !clearedOnFailure
                    && !clearedOnFakeFlag
                    && stillRecoverableBeforeDurable
                    && clearedAfterDurable
                    && goneAfterDurable,
                    $"cFail={clearedOnFailure} cFake={clearedOnFakeFlag} kept={stillRecoverableBeforeDurable} cDur={clearedAfterDurable} gone={goneAfterDurable}");

                // C3.4: 403 / 404 / 422 responses retain submission with status="needs_attention" and do NOT retry infinitely
                int c3FourXxPosts = 0;
                using var c3FourXxHandler = new TestHttpHandler(req =>
                {
                    var p = req.RequestUri?.AbsolutePath ?? "";
                    if (p == "/health")
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };
                    Interlocked.Increment(ref c3FourXxPosts);
                    var code = p.Contains("403") ? HttpStatusCode.Forbidden
                             : p.Contains("404") ? HttpStatusCode.NotFound
                             : (HttpStatusCode)422;
                    return new HttpResponseMessage(code)
                    { Content = new StringContent("{\"detail\":\"permanent 4xx\"}", Encoding.UTF8, "application/json") };
                });
                using var c3FourXxClient = new ApiClient(c3FourXxHandler);
                var r403 = await c3FourXxClient.PostJsonAsync(mockBase, "/api/sessions/att_403/sync-result", new { score1000 = 700 },
                    "tok_4xx", "idem-403", queueOnFailure: true, userId: "user_4xx", attemptId: "att_403", score1000: 700);
                var r404 = await c3FourXxClient.PostJsonAsync(mockBase, "/api/sessions/att_404/sync-result", new { score1000 = 710 },
                    "tok_4xx", "idem-404", queueOnFailure: true, userId: "user_4xx", attemptId: "att_404", score1000: 710);
                var r422 = await c3FourXxClient.PostJsonAsync(mockBase, "/api/sessions/att_422/sync-result", new { score1000 = 720 },
                    "tok_4xx", "idem-422", queueOnFailure: true, userId: "user_4xx", attemptId: "att_422", score1000: 720);

                int postsBeforeAutoFlush = c3FourXxPosts;
                for (int k = 0; k < 5; k++)
                    await c3FourXxClient.FlushPendingPostsDetailedAsync("tok_4xx", "user_4xx", forceNow: false);
                int autoRetryPosts = c3FourXxPosts - postsBeforeAutoFlush;
                var items4xx = ApiClient.GetPendingItems("user_4xx");

                Assert("C3.4 403/404/422 keep items durably with status='needs_attention' and 0 background infinite retries",
                    r403.QueuedOffline && r404.QueuedOffline && r422.QueuedOffline
                    && items4xx.Count == 3
                    && items4xx.All(x => x.Status == "needs_attention")
                    && autoRetryPosts == 0,
                    $"q=({r403.QueuedOffline},{r404.QueuedOffline},{r422.QueuedOffline}) count={items4xx.Count} statuses={string.Join(",", items4xx.Select(x => x.Status))} autoRetries={autoRetryPosts}");

                // -----------------------------------------------------------------
                // COMMIT 4 REPRODUCTION SUITE (#7 Double-Submit / Fault Re-enable / Close While Waiting):
                // - C4.1: Double-clicking "Nộp bài" (or click + timer 00:00 race) disables button while in-flight,
                //         posts at most ONCE, and appends at most ONE history.jsonl record.
                // - C4.2: If submission throws an exception or fails, the Submit button MUST be re-enabled.
                // - C4.3: Closing the app/form while waiting on a slow server cancels the wait without
                //         ObjectDisposedException AND keeps the student's work in PendingQueue OR Recovery!
                // -----------------------------------------------------------------
                var c4AppData = Path.Combine(tmp, "c4_appdata");
                var c4Queue = Path.Combine(c4AppData, "CertiLab", "pending-sync.jsonl");
                var c4RecDir = Path.Combine(tmp, "c4_recovery");
                Directory.CreateDirectory(Path.GetDirectoryName(c4Queue)!);
                ExamLibrary.LocalAppDataRootOverride = c4AppData;
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();
                ApiClient.PendingQueuePathOverride = c4Queue;
                AutoSnapshotManager.RootDirOverrideForTest = c4RecDir;
                try
                {
                    var c4Starter = Path.Combine(tmp, "c4_p1.xlsx");
                    WorkbookBuilder.Build(WorkbookSpec.FromJson("""{"sheets":[{"name":"Sales","blocks":[{"at":"A1","rows":[["Val"],[150]]}]}]}"""), c4Starter);
                    var c4ExamJson = """
                    {
                      "id": "c4-submit-race",
                      "title": "Commit 4 Submit Guard Exam",
                      "app": "excel",
                      "durationMinutes": 50,
                      "passingScore": 700,
                      "projects": [
                        {
                          "id": "p1",
                          "title": "Project 1",
                          "template": "p1.xlsx",
                          "tasks": [
                            {
                              "id": "t1",
                              "text": "Set Sales!A2 to 150",
                              "checks": [{ "type": "cellValue", "sheet": "Sales", "cell": "A2", "expected": "150", "points": 5 }]
                            }
                          ]
                        }
                      ]
                    }
                    """;
                    var c4PkgFile = Path.Combine(tmp, "c4_session.mospractice");
                    using (var z = System.IO.Compression.ZipFile.Open(c4PkgFile, System.IO.Compression.ZipArchiveMode.Create))
                    {
                        using (var sw = new StreamWriter(z.CreateEntry("exam.json").Open(), new UTF8Encoding(false)))
                            sw.Write(c4ExamJson);
                        using (var sw = new StreamWriter(z.CreateEntry("manifest.json").Open(), new UTF8Encoding(false)))
                            sw.Write("""{"attemptId":"att_c4_double","mode":"testing","app":"excel"}""");
                        using (var e1 = z.CreateEntry("p1.xlsx").Open())
                        using (var f1 = File.OpenRead(c4Starter)) f1.CopyTo(e1);
                    }

                    // C4.1: Double-submit race + button disabled while in-flight
                    int c4DoublePosts = 0;
                    var c4EnteredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var c4ReleaseTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var c4SlowOkHandler = new AsyncTestHttpHandler(async req =>
                    {
                        if ((req.RequestUri?.AbsolutePath ?? "") == "/health")
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };
                        Interlocked.Increment(ref c4DoublePosts);
                        c4EnteredTcs.TrySetResult();
                        await c4ReleaseTcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
                    });
                    using var c4SlowOkClient = new ApiClient(c4SlowOkHandler);

                    bool disabledWhileInFlight;
                    var prevSyncCtx = SynchronizationContext.Current;
                    using (var fDouble = new BottomExamBarForm(null, "testing", "excel", false, "off", new System.Drawing.Size(1366, 768)))
                    {
                        SynchronizationContext.SetSynchronizationContext(null);
                        try
                        {
                            fDouble.SuppressOfficeLaunchForSelfTest = true;
                            fDouble.SuppressReportDialogForSelfTest = true;
                            fDouble.ApiClientOverrideForTest = c4SlowOkClient;
                            var pkg = MosPackageLoader.Load(c4PkgFile, "testing");
                            fDouble.LoadExamPackage(pkg with { AttemptId = "att_c4_double", Mode = "testing" });
                            fDouble.SetTestAuthForTest(new SavedAuthSession
                            {
                                ServerUrl = mockBase,
                                Token = "tok_c4",
                                UserId = "user_c4",
                                DisplayName = "HS C4"
                            });

                            var sub1 = fDouble.TriggerFinalSubmitForTestAsync();
                            var sub2 = fDouble.TriggerFinalSubmitForTestAsync();
                            await Task.WhenAny(c4EnteredTcs.Task, Task.Delay(1000)).ConfigureAwait(false);
                            disabledWhileInFlight = !fDouble.IsSubmitEnabledForTest;
                            c4ReleaseTcs.TrySetResult();
                            await Task.WhenAll(sub1, sub2).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                        }
                        finally { SynchronizationContext.SetSynchronizationContext(prevSyncCtx); }
                    }
                    var c4HistPath = Path.Combine(c4AppData, "CertiLab", "history.jsonl");
                    int c4HistLines = File.Exists(c4HistPath)
                        ? File.ReadAllLines(c4HistPath).Count(l => !string.IsNullOrWhiteSpace(l))
                        : 0;
                    Assert("C4.1 Double-submit disables Submit button while in-flight, sends 1 HTTP POST & writes 1 history entry",
                        disabledWhileInFlight && c4DoublePosts == 1 && c4HistLines == 1,
                        $"disabledInFlight={disabledWhileInFlight} posts={c4DoublePosts} histLines={c4HistLines}");

                    // C4.2: Exception during submission MUST NOT crash UI with unhandled exception AND MUST re-enable Submit button
                    bool reenabledAfterFault = false;
                    bool noUnhandledFault = false;
                    using (var fFault = new BottomExamBarForm(null, "testing", "excel", false, "off", new System.Drawing.Size(1366, 768)))
                    {
                        fFault.SuppressOfficeLaunchForSelfTest = true;
                        fFault.SuppressReportDialogForSelfTest = true;
                        var pkg = MosPackageLoader.Load(c4PkgFile, "testing");
                        fFault.LoadExamPackage(pkg with { AttemptId = "att_c4_fault", Mode = "testing" });
                        fFault.BeforeFinalEvalFaultForTest = () => throw new InvalidOperationException("Simulated grading/IO fault");
                        try
                        {
                            await fFault.TriggerFinalSubmitForTestAsync();
                            noUnhandledFault = true;
                        }
                        catch
                        {
                            noUnhandledFault = false;
                        }
                        reenabledAfterFault = fFault.IsSubmitEnabledForTest;
                    }
                    Assert("C4.2 Exception during submission is handled without unhandled UI crash and re-enables Submit button",
                        noUnhandledFault && reenabledAfterFault,
                        $"noUnhandled={noUnhandledFault} submitEnabled={reenabledAfterFault}");

                    // C4.3: Closing form while waiting on slow server (cold wake) -> cancels wait promptly, no ObjectDisposedException & work preserved in Queue OR Recovery!
                    var c4WakeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    using var c4HangingWakeHandler = new AsyncTestHttpHandler(async (req, ct) =>
                    {
                        c4WakeEntered.TrySetResult();
                        await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                        return new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };
                    });
                    using var c4HangingClient = new ApiClient(c4HangingWakeHandler)
                    {
                        PerAttemptTimeout = TimeSpan.FromSeconds(2),
                        RetryDelay = TimeSpan.FromMilliseconds(100),
                        MaxWakeDuration = TimeSpan.FromSeconds(2)
                    };

                    bool reportAttemptedAfterClose = false;
                    bool settledPromptlyOnClose = false;
                    bool preservedInQueueOrRecovery = false;
                    Task inFlightSubmit;
                    using (var fClose = new BottomExamBarForm(null, "testing", "excel", false, "off", new System.Drawing.Size(1366, 768)))
                    {
                        SynchronizationContext.SetSynchronizationContext(null);
                        fClose.SuppressOfficeLaunchForSelfTest = true;
                        fClose.SuppressReportDialogForSelfTest = true;
                        fClose.OnReportDialogAttemptedForTest = () => reportAttemptedAfterClose = true;
                        fClose.ApiClientOverrideForTest = c4HangingClient;
                        var pkg = MosPackageLoader.Load(c4PkgFile, "testing");
                        fClose.LoadExamPackage(pkg with { AttemptId = "att_c4_close_mid_wait", Mode = "testing" });
                        fClose.SetTestAuthForTest(new SavedAuthSession
                        {
                            ServerUrl = "https://mock-cold-wake-c4.local",
                            Token = "tok_c4",
                            UserId = "user_c4",
                            DisplayName = "HS C4"
                        });
                        fClose.TriggerAutoSnapshotForTest(); // Student has active recovery snapshot

                        inFlightSubmit = fClose.TriggerFinalSubmitForTestAsync();
                        await Task.WhenAny(c4WakeEntered.Task, Task.Delay(600)).ConfigureAwait(false);
                        fClose.SimulateFormClosingForTest();
                    }
                    var completed = await Task.WhenAny(inFlightSubmit, Task.Delay(600)).ConfigureAwait(false);
                    settledPromptlyOnClose = completed == inFlightSubmit;
                    if (settledPromptlyOnClose)
                        await inFlightSubmit.ConfigureAwait(false);

                    int queuedCount = ApiClient.GetPendingItems("user_c4").Count(x => x.AttemptId == "att_c4_close_mid_wait");
                    bool hasRec = new AutoSnapshotManager(c4RecDir).TryFindLatestValid("user_c4").HasValue;
                    preservedInQueueOrRecovery = queuedCount >= 1 || hasRec;

                    Assert("C4.3 Closing app while awaiting server cancels wait promptly, skips report dialog on disposed form, and preserves submission in Queue or Recovery",
                        settledPromptlyOnClose && !reportAttemptedAfterClose && preservedInQueueOrRecovery && queuedCount >= 1,
                        $"settledPromptly={settledPromptlyOnClose} reportAfterClose={reportAttemptedAfterClose} queued={queuedCount} hasRec={hasRec}");

                    // C6.1: MSSV login MUST call /api/lms/auth/login (NOT non-existent /api/lms/auth/student-login -> 404)
                    string c6LoginPath = "";
                    string c6LoginBody = "";
                    using var c6Handler = new TestHttpHandler(req =>
                    {
                        c6LoginPath = req.RequestUri?.AbsolutePath ?? "";
                        c6LoginBody = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
                        if (c6LoginPath == "/api/lms/auth/login" && c6LoginBody.Contains("SV202601"))
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(
                                    """{"token":"tok_mssv_ok","user":{"id":"stu_cls1_SV202601","displayName":"Nguyen A","role":"student","studentCode":"SV202601"}}""",
                                    Encoding.UTF8,
                                    "application/json")
                            };
                        }
                        return new HttpResponseMessage(HttpStatusCode.NotFound)
                        {
                            Content = new StringContent("""{"detail":"Not Found"}""", Encoding.UTF8, "application/json")
                        };
                    });
                    using var c6Http = new HttpClient(c6Handler);
                    bool c6Ok = false;
                    string c6Err = "";
                    try
                    {
                        var c6Sess = await SecureAuthStore.LoginAsync(mockBase, "SV202601", "", isStudentMssv: true, httpClientOverride: c6Http);
                        c6Ok = c6Sess.IsSignedIn && c6Sess.UserId == "stu_cls1_SV202601";
                    }
                    catch (Exception ex)
                    {
                        c6Err = ex.Message;
                    }
                    Assert("C6.1 MSSV login calls /api/lms/auth/login with {studentCode} contract (never /api/lms/auth/student-login)",
                        c6Ok && c6LoginPath == "/api/lms/auth/login" && c6LoginBody.Contains("\"studentCode\""),
                        $"path='{c6LoginPath}' ok={c6Ok} err='{c6Err}'");

                    // F1.1: Corrupt spool file is quarantined to .corrupt instead of silently deleted
                    var f1SpoolDir = Path.Combine(Path.GetDirectoryName(c4Queue)!, "pending-spool");
                    Directory.CreateDirectory(f1SpoolDir);
                    var f1BadSpool = Path.Combine(f1SpoolDir, "spool_99999999999999999999_bad.json");
                    File.WriteAllText(f1BadSpool, "{not-valid-json-corrupt-spool");
                    _ = ApiClient.GetPendingItems("user_c4"); // triggers DrainSpoolIntoQueueLocked()
                    bool badGoneFromSpool = !File.Exists(f1BadSpool);
                    bool badQuarantined = File.Exists(f1BadSpool + ".corrupt")
                        && File.ReadAllText(f1BadSpool + ".corrupt").Contains("not-valid-json-corrupt-spool");
                    Assert("F1.1 Corrupt spool file is quarantined to .corrupt instead of silently deleted",
                        badGoneFromSpool && badQuarantined,
                        $"gone={badGoneFromSpool} quarantined={badQuarantined}");
                }
                finally
                {
                    AutoSnapshotManager.RootDirOverrideForTest = null;
                }
            }
            finally
            {
                ExamLibrary.LocalAppDataRootOverride = prevAppDataOverride;
                ExamLibrary.ResetMigrationCacheForTesting();
                AppBrand.ResetMigrationCacheForTesting();
            }
        }
        finally
        {
            ApiClient.PendingQueuePathOverride = prevQueueOverride;
            try { Directory.Delete(tmp, true); } catch { }
        }

        Console.WriteLine($"\nRESILIENCE SELF-TEST RESULT: {passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    public static int RunChildFlushWorker(string queueFile, string hitLogFile, int holdMs)
    {
        ApiClient.PendingQueuePathOverride = queueFile;
        using var handler = new AsyncTestHttpHandler(async req =>
        {
            if ((req.RequestUri?.AbsolutePath ?? "") == "/health")
                return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"status\":\"ok\"}", Encoding.UTF8, "application/json") };
            AppendHitLine(hitLogFile, "CHILD_POST");
            await Task.Delay(holdMs);
            return new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"ok\":true}", Encoding.UTF8, "application/json") };
        });
        using var client = new ApiClient(handler);
        client.FlushPendingPostsDetailedAsync("tok_A", "user_A", forceNow: true).GetAwaiter().GetResult();
        return 0;
    }

    public static int RunChildMigrateWorker(string appDataRoot)
    {
        ExamLibrary.LocalAppDataRootOverride = appDataRoot;
        ExamLibrary.ResetMigrationCacheForTesting();
        AppBrand.ResetMigrationCacheForTesting();
        AppBrand.EnsureDataMigrated();
        return 0;
    }

    private static void AppendHitLine(string path, string line)
    {
        for (int i = 0; i < 20; i++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
                return;
            }
            catch (IOException) { Thread.Sleep(10); }
        }
    }

    private sealed class TestHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class AsyncTestHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        public AsyncTestHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
            => _responder = (req, _) => responder(req);
        public AsyncTestHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
            => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _responder(request, cancellationToken);
    }
}
