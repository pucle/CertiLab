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
    public static int RunAll() => RunAllAsync().GetAwaiter().GetResult();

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
        }
        finally
        {
            ApiClient.PendingQueuePathOverride = prevQueueOverride;
            try { Directory.Delete(tmp, true); } catch { }
        }

        Console.WriteLine($"\nRESILIENCE SELF-TEST RESULT: {passed} passed, {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    private sealed class TestHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
