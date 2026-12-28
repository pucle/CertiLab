using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace ExamEngine;

public sealed record BackendWakeStatus(
    bool IsAwake,
    int ElapsedSeconds,
    int Attempt,
    string Message,
    bool Failed = false,
    bool IsOffline = false);

public sealed record ApiResponse(
    bool Ok,
    int StatusCode,
    string Body,
    string? Error = null,
    string IdempotencyKey = "",
    bool QueuedOffline = false);

public sealed class PendingSyncItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string UserId { get; set; } = "";
    public string AttemptId { get; set; } = "";
    public string ExamTitle { get; set; } = "";
    public int Score1000 { get; set; }
    public string BaseUrl { get; set; } = "";
    public string Path { get; set; } = "";
    public string Body { get; set; } = "{}";
    public string IdempotencyKey { get; set; } = "";
    public string Status { get; set; } = "pending"; // pending | syncing | failed
    public int RetryCount { get; set; }
    public DateTimeOffset NextRetryUtc { get; set; } = DateTimeOffset.UtcNow;
    public string LastError { get; set; } = "";
    public string QueuedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O");
}

public sealed record SyncFlushResult(int Sent, int Remaining, int Failed, string? LastError = null);

/// <summary>
/// ApiClient dùng chung duy nhất cho cả ứng dụng Desktop và Add-in Excel-DNA.
/// - EnsureBackendAwakeAsync(): ping GET /health (timeout 10s/lần, nghỉ 3s, tổng tối đa 120s).
/// - Chỉ coi là đã dậy khi JSON hợp lệ có {"status":"ok"} (không chỉ dựa vào HTTP 200).
/// - Nhiều request cùng lúc dùng chung một Task, không ping trùng.
/// - Tự kiểm tra lại khi rảnh trên 10 phút.
/// - Request sau khi dậy dùng timeout 30s. GET được phép thử lại 1 lần; POST KHÔNG tự gửi lại mù quáng và luôn gắn Idempotency-Key.
/// - Hỗ trợ lưu hàng đợi cục bộ khi offline và tự đồng bộ lại sau.
/// </summary>
public sealed class ApiClient : IDisposable
{
    public static ApiClient Shared { get; } = new();

    public TimeSpan PerAttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(3);
    public TimeSpan MaxWakeDuration { get; set; } = TimeSpan.FromSeconds(120);
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan IdleRecheckThreshold { get; set; } = TimeSpan.FromMinutes(10);

    public bool OfflineMode { get; set; }
    public event Action<BackendWakeStatus>? WakeStatusChanged;
    public event Action? PendingQueueChanged;

    private readonly HttpClient _http;
    private readonly object _wakeLock = new();
    private static readonly object QueueFileLock = new();
    private static readonly SemaphoreSlim InProcessFlushGate = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastAwakeUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<bool>> _inFlightWake = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _pingCounts = new(StringComparer.OrdinalIgnoreCase);

    public static string? PendingQueuePathOverride { get; set; }

    private static string PendingQueuePath =>
        !string.IsNullOrWhiteSpace(PendingQueuePathOverride)
            ? PendingQueuePathOverride!
            : Path.Combine(ExamLibrary.DataDir, "pending-sync.jsonl");

    private static string PendingSpoolDir =>
        Path.Combine(Path.GetDirectoryName(PendingQueuePath) ?? AppContext.BaseDirectory, "pending-spool");

    public ApiClient(HttpMessageHandler? handler = null)
    {
        _http = handler != null
            ? new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }
            : new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    }

    public int GetPingCount(string baseUrl)
        => _pingCounts.TryGetValue(NormalizeBase(baseUrl), out var n) ? n : 0;

    public bool IsLikelyAwake(string baseUrl)
    {
        var key = NormalizeBase(baseUrl);
        return _lastAwakeUtc.TryGetValue(key, out var t) && (DateTimeOffset.UtcNow - t) < IdleRecheckThreshold;
    }

    public static string NormalizeBase(string baseUrl) => (baseUrl ?? "").Trim().TrimEnd('/');

    public void MarkSuccessfulActivity(string baseUrl)
    {
        var key = NormalizeBase(baseUrl);
        if (key.Length > 0) _lastAwakeUtc[key] = DateTimeOffset.UtcNow;
    }

    /// <summary>Gọi ngầm ngay khi mở app (không chặn UI).</summary>
    public void WarmUpInBackground(string baseUrl)
    {
        if (OfflineMode || string.IsNullOrWhiteSpace(baseUrl)) return;
        _ = Task.Run(async () =>
        {
            try { await EnsureBackendAwakeAsync(baseUrl).ConfigureAwait(false); }
            catch { }
        });
    }

    /// <summary>
    /// Đảm bảo backend đã dậy. Gọi đồng thời nhiều nơi sẽ dùng chung đúng một Task.
    /// </summary>
    public Task<bool> EnsureBackendAwakeAsync(
        string baseUrl,
        IProgress<BackendWakeStatus>? progress = null,
        CancellationToken ct = default)
    {
        var key = NormalizeBase(baseUrl);
        if (string.IsNullOrEmpty(key) || OfflineMode)
        {
            var st = new BackendWakeStatus(false, 0, 0, "Đang dùng chế độ offline.", IsOffline: true);
            Emit(st, progress);
            return Task.FromResult(false);
        }

        if (IsLikelyAwake(key))
        {
            var st = new BackendWakeStatus(true, 0, 0, "Máy chủ đã sẵn sàng.");
            Emit(st, progress);
            return Task.FromResult(true);
        }

        lock (_wakeLock)
        {
            if (_inFlightWake.TryGetValue(key, out var existing) && !existing.IsCompleted)
                return existing;

            var task = WakeLoopAsync(key, progress, ct);
            _inFlightWake[key] = task;
            return task;
        }
    }

    private async Task<bool> WakeLoopAsync(string baseUrl, IProgress<BackendWakeStatus>? progress, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        int attempt = 0;
        try
        {
            while (sw.Elapsed < MaxWakeDuration && !ct.IsCancellationRequested)
            {
                attempt++;
                _pingCounts.AddOrUpdate(baseUrl, 1, (_, v) => v + 1);
                var elapsed = (int)Math.Floor(sw.Elapsed.TotalSeconds);
                Emit(new BackendWakeStatus(
                    false, elapsed, attempt,
                    $"Đang khởi động máy chủ, có thể mất khoảng 1 phút ({elapsed}s)"), progress);

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(PerAttemptTimeout);
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/health");
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    using var resp = await _http.SendAsync(req, attemptCts.Token).ConfigureAwait(false);
                    var body = await resp.Content.ReadAsStringAsync(attemptCts.Token).ConfigureAwait(false);

                    // Chỉ coi là đã dậy khi nhận đúng JSON {"status":"ok"} (không chỉ dựa vào HTTP 200)
                    if (resp.IsSuccessStatusCode && IsValidHealthOkJson(body))
                    {
                        _lastAwakeUtc[baseUrl] = DateTimeOffset.UtcNow;
                        Emit(new BackendWakeStatus(true, (int)sw.Elapsed.TotalSeconds, attempt, "Máy chủ đã sẵn sàng."), progress);
                        return true;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    // Timeout 10s / 502 / 503 / mất mạng tạm thời -> tiếp tục chờ thử lại
                }

                var remaining = MaxWakeDuration - sw.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                var delay = remaining < RetryDelay ? remaining : RetryDelay;
                try { await Task.Delay(delay, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }

            Emit(new BackendWakeStatus(
                false, (int)Math.Floor(sw.Elapsed.TotalSeconds), attempt,
                "Không thể kết nối máy chủ sau khi chờ. Bạn có thể bấm Thử lại hoặc Dùng offline.",
                Failed: true), progress);
            return false;
        }
        finally
        {
            lock (_wakeLock)
            {
                _inFlightWake.TryRemove(baseUrl, out _);
            }
        }
    }

    public static bool IsValidHealthOkJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            return doc.RootElement.TryGetProperty("status", out var s)
                && s.ValueKind == JsonValueKind.String
                && string.Equals(s.GetString(), "ok", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void Emit(BackendWakeStatus st, IProgress<BackendWakeStatus>? progress)
    {
        try { progress?.Report(st); } catch { }
        try { WakeStatusChanged?.Invoke(st); } catch { }
    }

    /// <summary>GET có chờ backend dậy + timeout 30s + tự thử lại 1 lần khi lỗi tạm thời.</summary>
    public async Task<ApiResponse> GetAsync(
        string baseUrl,
        string pathAndQuery,
        string? bearerToken = null,
        IProgress<BackendWakeStatus>? progress = null,
        CancellationToken ct = default)
    {
        var key = NormalizeBase(baseUrl);
        if (!await EnsureBackendAwakeAsync(key, progress, ct).ConfigureAwait(false))
            return new ApiResponse(false, 0, "", "Máy chủ chưa sẵn sàng.");

        var url = key + (pathAndQuery.StartsWith('/') ? pathAndQuery : "/" + pathAndQuery);
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(RequestTimeout);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(bearerToken))
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                using var resp = await _http.SendAsync(req, reqCts.Token).ConfigureAwait(false);
                var body = await resp.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
                if ((int)resp.StatusCode is 502 or 503 or 504 && attempt == 1)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                    continue;
                }
                MarkSuccessfulActivity(key);
                return new ApiResponse(resp.IsSuccessStatusCode, (int)resp.StatusCode, body,
                    resp.IsSuccessStatusCode ? null : $"HTTP {(int)resp.StatusCode}");
            }
            catch (Exception ex) when (attempt == 1 && !ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                _ = ex;
            }
            catch (Exception ex)
            {
                return new ApiResponse(false, 0, "", ex.Message);
            }
        }
        return new ApiResponse(false, 0, "", "Không thể tải dữ liệu từ máy chủ.");
    }

    /// <summary>
    /// POST có chờ backend dậy + timeout 30s + Idempotency-Key.
    /// KHÔNG tự gửi lại mù quáng để tránh lưu trùng trên server.
    /// </summary>
    public async Task<ApiResponse> PostJsonAsync(
        string baseUrl,
        string pathAndQuery,
        object payload,
        string? bearerToken = null,
        string? idempotencyKey = null,
        bool queueOnFailure = false,
        IProgress<BackendWakeStatus>? progress = null,
        CancellationToken ct = default,
        string? userId = null,
        string? attemptId = null,
        string? examTitle = null,
        int score1000 = 0)
    {
        var key = NormalizeBase(baseUrl);
        var idemKey = string.IsNullOrWhiteSpace(idempotencyKey) ? Guid.NewGuid().ToString("N") : idempotencyKey!;
        var jsonBody = JsonSerializer.Serialize(payload);

        if (!await EnsureBackendAwakeAsync(key, progress, ct).ConfigureAwait(false))
        {
            if (queueOnFailure)
            {
                EnqueuePendingPost(key, pathAndQuery, jsonBody, idemKey, userId, attemptId, examTitle, score1000, "Máy chủ chưa phản hồi / đang offline");
                NotifyQueueChanged();
                return new ApiResponse(false, 0, "", "Đã lưu bài cục bộ, sẽ tự đồng bộ khi có mạng.", idemKey, QueuedOffline: true);
            }
            return new ApiResponse(false, 0, "", "Máy chủ chưa sẵn sàng.", idemKey);
        }

        var url = key + (pathAndQuery.StartsWith('/') ? pathAndQuery : "/" + pathAndQuery);
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        reqCts.CancelAfter(RequestTimeout);
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
            };
            req.Headers.TryAddWithoutValidation("Idempotency-Key", idemKey);
            if (!string.IsNullOrWhiteSpace(bearerToken))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

            using var resp = await _http.SendAsync(req, reqCts.Token).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
            MarkSuccessfulActivity(key);
            if (!resp.IsSuccessStatusCode && queueOnFailure && ((int)resp.StatusCode >= 500 || (int)resp.StatusCode == 401 || (int)resp.StatusCode == 429))
            {
                var errMsg = (int)resp.StatusCode == 401
                    ? "Phiên đăng nhập đã hết hạn — đăng nhập lại để đồng bộ."
                    : $"Lỗi máy chủ tạm thời (HTTP {(int)resp.StatusCode})";
                EnqueuePendingPost(key, pathAndQuery, jsonBody, idemKey, userId, attemptId, examTitle, score1000, errMsg);
                NotifyQueueChanged();
                return new ApiResponse(false, (int)resp.StatusCode, body, errMsg, idemKey, QueuedOffline: true);
            }
            return new ApiResponse(resp.IsSuccessStatusCode, (int)resp.StatusCode, body,
                resp.IsSuccessStatusCode ? null : $"HTTP {(int)resp.StatusCode}", idemKey);
        }
        catch (Exception ex)
        {
            if (queueOnFailure)
            {
                EnqueuePendingPost(key, pathAndQuery, jsonBody, idemKey, userId, attemptId, examTitle, score1000, ex.Message);
                NotifyQueueChanged();
                return new ApiResponse(false, 0, "", "Đã lưu bài cục bộ, sẽ tự đồng bộ khi có mạng.", idemKey, QueuedOffline: true);
            }
            return new ApiResponse(false, 0, "", ex.Message, idemKey);
        }
    }

    private void NotifyQueueChanged()
    {
        try { PendingQueueChanged?.Invoke(); } catch { }
    }

    private static FileStream? TryAcquireCrossProcessLock(string lockPath, int maxWaitMs)
    {
        var dir = Path.GetDirectoryName(lockPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (maxWaitMs <= 0 || sw.ElapsedMilliseconds >= maxWaitMs)
                    return null;
                Thread.Sleep(10);
            }
        }
    }

    private static (bool Acquired, T Value) TryWithQueueRwLock<T>(Func<T> action, T fallback = default!, int maxWaitMs = 1500)
    {
        lock (QueueFileLock)
        {
            using var rw = TryAcquireCrossProcessLock(PendingQueuePath + ".rw.lock", maxWaitMs);
            if (rw == null)
                return (false, fallback);
            DrainSpoolIntoQueueLocked();
            return (true, action());
        }
    }

    private static void WriteToSpoolAtomic(PendingSyncItem it)
    {
        var dir = PendingSpoolDir;
        Directory.CreateDirectory(dir);
        var baseName = $"spool_{DateTimeOffset.UtcNow.UtcTicks:D20}_{Environment.ProcessId}_{Guid.NewGuid():N}.json";
        var finalPath = Path.Combine(dir, baseName);
        var tmpPath = finalPath + $".{Environment.ProcessId}.tmp";
        var json = JsonSerializer.Serialize(new
        {
            id = it.Id,
            userId = it.UserId,
            attemptId = it.AttemptId,
            examTitle = it.ExamTitle,
            score1000 = it.Score1000,
            baseUrl = it.BaseUrl,
            path = it.Path,
            body = it.Body,
            idempotencyKey = it.IdempotencyKey,
            status = it.Status,
            retryCount = it.RetryCount,
            nextRetryUtc = it.NextRetryUtc.ToString("O"),
            lastError = it.LastError,
            queuedAtUtc = it.QueuedAtUtc
        });
        var bytes = new UTF8Encoding(false).GetBytes(json);
        using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmpPath, finalPath, overwrite: true);
    }

    private static PendingSyncItem? TryParseQueueJsonElement(JsonElement r)
    {
        if (r.ValueKind != JsonValueKind.Object) return null;
        return new PendingSyncItem
        {
            Id = r.TryGetProperty("id", out var idp) ? (idp.GetString() ?? Guid.NewGuid().ToString("N")[..12]) : Guid.NewGuid().ToString("N")[..12],
            UserId = r.TryGetProperty("userId", out var up) ? (up.GetString() ?? "") : "",
            AttemptId = r.TryGetProperty("attemptId", out var ap) ? (ap.GetString() ?? "") : "",
            ExamTitle = r.TryGetProperty("examTitle", out var tp) ? (tp.GetString() ?? "") : "",
            Score1000 = r.TryGetProperty("score1000", out var sp) && sp.TryGetInt32(out var sv) ? sv : 0,
            BaseUrl = r.TryGetProperty("baseUrl", out var bp) ? (bp.GetString() ?? "") : "",
            Path = r.TryGetProperty("path", out var pp) ? (pp.GetString() ?? "") : "",
            Body = r.TryGetProperty("body", out var bodyp) ? (bodyp.GetString() ?? "{}") : "{}",
            IdempotencyKey = r.TryGetProperty("idempotencyKey", out var ik) ? (ik.GetString() ?? Guid.NewGuid().ToString("N")) : Guid.NewGuid().ToString("N"),
            Status = r.TryGetProperty("status", out var stp) ? (stp.GetString() ?? "pending") : "pending",
            RetryCount = r.TryGetProperty("retryCount", out var rc) && rc.TryGetInt32(out var rcv) ? rcv : 0,
            NextRetryUtc = r.TryGetProperty("nextRetryUtc", out var nr) && DateTimeOffset.TryParse(nr.GetString(), out var nrv) ? nrv : DateTimeOffset.UtcNow,
            LastError = r.TryGetProperty("lastError", out var le) ? (le.GetString() ?? "") : "",
            QueuedAtUtc = r.TryGetProperty("queuedAtUtc", out var qa) ? (qa.GetString() ?? DateTimeOffset.UtcNow.ToString("O")) : DateTimeOffset.UtcNow.ToString("O"),
        };
    }

    private static List<PendingSyncItem> ReadSpoolSnapshotSafe()
    {
        var list = new List<PendingSyncItem>();
        var dir = PendingSpoolDir;
        if (!Directory.Exists(dir)) return list;
        foreach (var f in Directory.EnumerateFiles(dir, "spool_*.json").OrderBy(x => x, StringComparer.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(f, Encoding.UTF8));
                var parsed = TryParseQueueJsonElement(doc.RootElement);
                if (parsed != null) list.Add(parsed);
            }
            catch { }
        }
        return list;
    }

    private static void DrainSpoolIntoQueueLocked()
    {
        var dir = PendingSpoolDir;
        if (!Directory.Exists(dir)) return;
        string[] spoolFiles;
        try
        {
            spoolFiles = Directory.GetFiles(dir, "spool_*.json")
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray();
        }
        catch { return; }
        if (spoolFiles.Length == 0) return;

        try
        {
            var items = ReadQueueInternal();
            var consumed = new List<string>(spoolFiles.Length);
            bool modified = false;
            foreach (var sf in spoolFiles)
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(sf, Encoding.UTF8));
                    var parsed = TryParseQueueJsonElement(doc.RootElement);
                    if (parsed != null && !items.Any(x => string.Equals(x.IdempotencyKey, parsed.IdempotencyKey, StringComparison.Ordinal)))
                    {
                        items.Add(parsed);
                        modified = true;
                    }
                    consumed.Add(sf);
                }
                catch (IOException)
                {
                    // Another writer is still finishing this spool file -> leave for next pass
                }
                catch
                {
                    consumed.Add(sf);
                }
            }
            if (modified)
                WriteQueueAtomicInternal(items);
            foreach (var sf in consumed)
            {
                try { File.Delete(sf); } catch { }
            }
        }
        catch
        {
            // Main queue file temporarily locked by external scanner -> keep spool files intact for next pass!
        }
    }

    private static List<PendingSyncItem> ReadQueueInternal()
    {
        var items = new List<PendingSyncItem>();
        var path = PendingQueuePath;
        if (!File.Exists(path)) return items;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var parsed = TryParseQueueJsonElement(doc.RootElement);
                if (parsed != null) items.Add(parsed);
            }
            catch { }
        }
        return items;
    }

    private static void WriteQueueAtomicInternal(List<PendingSyncItem> items)
    {
        var path = PendingQueuePath;
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        if (items.Count == 0)
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        var tmp = path + $".{Environment.ProcessId}.tmp";
        var sb = new StringBuilder();
        foreach (var it in items)
        {
            sb.AppendLine(JsonSerializer.Serialize(new
            {
                id = it.Id,
                userId = it.UserId,
                attemptId = it.AttemptId,
                examTitle = it.ExamTitle,
                score1000 = it.Score1000,
                baseUrl = it.BaseUrl,
                path = it.Path,
                body = it.Body,
                idempotencyKey = it.IdempotencyKey,
                status = it.Status,
                retryCount = it.RetryCount,
                nextRetryUtc = it.NextRetryUtc.ToString("O"),
                lastError = it.LastError,
                queuedAtUtc = it.QueuedAtUtc
            }));
        }
        var bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static TimeSpan ComputeBackoff(int retryCount) => retryCount switch
    {
        <= 1 => TimeSpan.FromSeconds(5),
        2 => TimeSpan.FromSeconds(15),
        3 => TimeSpan.FromSeconds(45),
        4 => TimeSpan.FromSeconds(120),
        _ => TimeSpan.FromSeconds(300)
    };

    public static bool IsSyncResultPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var clean = path.Split('?', 2)[0].Trim().TrimEnd('/');
        if (!clean.StartsWith("/api/sessions/", StringComparison.OrdinalIgnoreCase)
            || !clean.EndsWith("/sync-result", StringComparison.OrdinalIgnoreCase))
            return false;
        var middle = clean["/api/sessions/".Length..^"/sync-result".Length].Trim('/');
        return middle.Length > 0 && !middle.Contains('/');
    }

    public static int GetUnclaimedSyncResultCount()
    {
        try
        {
            var res = TryWithQueueRwLock(
                () => ReadQueueInternal().Count(x => string.IsNullOrWhiteSpace(x.UserId) && IsSyncResultPath(x.Path)),
                fallback: -1,
                maxWaitMs: 500);
            if (res.Acquired) return res.Value;
            return ReadSpoolSnapshotSafe().Count(x => string.IsNullOrWhiteSpace(x.UserId) && IsSyncResultPath(x.Path));
        }
        catch { return 0; }
    }

    public static List<PendingSyncItem> GetPendingItems(string? currentUserId = null)
    {
        // Blocker #4: Ownerless items (UserId == "") NEVER auto-display for any account or guest
        if (string.IsNullOrWhiteSpace(currentUserId))
            return new List<PendingSyncItem>();
        try
        {
            var res = TryWithQueueRwLock(() =>
            {
                var all = ReadQueueInternal();
                return all.Where(x =>
                    !string.IsNullOrWhiteSpace(x.UserId) &&
                    string.Equals(x.UserId, currentUserId, StringComparison.OrdinalIgnoreCase)).ToList();
            }, fallback: null, maxWaitMs: 600);
            if (res.Acquired && res.Value != null)
                return res.Value;

            // Do NOT read pending-sync.jsonl without holding .rw.lock; surface spooled items until lock frees
            return ReadSpoolSnapshotSafe()
                .Where(x => !string.IsNullOrWhiteSpace(x.UserId) && string.Equals(x.UserId, currentUserId, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch { return new List<PendingSyncItem>(); }
    }

    public static void EnqueuePendingPost(
        string baseUrl,
        string pathAndQuery,
        string jsonBody,
        string idempotencyKey,
        string? userId = null,
        string? attemptId = null,
        string? examTitle = null,
        int score1000 = 0,
        string? lastError = null)
    {
        var newItem = new PendingSyncItem
        {
            UserId = userId ?? "",
            AttemptId = attemptId ?? "",
            ExamTitle = examTitle ?? "",
            Score1000 = score1000,
            BaseUrl = baseUrl,
            Path = pathAndQuery,
            Body = jsonBody,
            IdempotencyKey = idempotencyKey,
            Status = "pending",
            RetryCount = 0,
            NextRetryUtc = DateTimeOffset.UtcNow,
            LastError = lastError ?? "",
            QueuedAtUtc = DateTimeOffset.UtcNow.ToString("O")
        };

        try
        {
            var res = TryWithQueueRwLock(() =>
            {
                var items = ReadQueueInternal();
                if (items.Any(x => string.Equals(x.IdempotencyKey, idempotencyKey, StringComparison.Ordinal)))
                    return true;
                items.Add(newItem);
                WriteQueueAtomicInternal(items);
                return true;
            }, fallback: false, maxWaitMs: 500);

            if (!res.Acquired || !res.Value)
            {
                // Lock busy -> NEVER touch pending-sync.jsonl unlocked AND NEVER drop student work: write to isolated spool!
                WriteToSpoolAtomic(newItem);
            }
        }
        catch
        {
            // Main queue file locked or failed -> write to isolated PID+GUID spool file so work is never lost!
            try { WriteToSpoolAtomic(newItem); } catch { }
        }
    }

    public async Task<int> FlushPendingPostsAsync(string? bearerToken = null, CancellationToken ct = default)
    {
        var r = await FlushPendingPostsDetailedAsync(bearerToken, currentUserId: null, forceNow: true, ct: ct).ConfigureAwait(false);
        return r.Sent;
    }

    public async Task<SyncFlushResult> FlushPendingPostsDetailedAsync(
        string? bearerToken,
        string? currentUserId,
        bool forceNow = false,
        CancellationToken ct = default)
    {
        if (OfflineMode)
        {
            var rem = GetPendingItems(currentUserId).Count;
            return new SyncFlushResult(0, rem, 0, "Đang ở chế độ offline.");
        }

        // Blocker #4: Never auto-flush ownerless items or when no user is signed in
        if (string.IsNullOrWhiteSpace(currentUserId))
        {
            return new SyncFlushResult(0, 0, 0);
        }

        // 1. Strict single-flush mutual exclusion across threads AND across OS processes (Desktop + Add-in)
        if (!await InProcessFlushGate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return new SyncFlushResult(0, GetPendingItems(currentUserId).Count, 0, "Đang đồng bộ ở luồng khác.");
        }

        try
        {
            using var xprocFlushLock = TryAcquireCrossProcessLock(PendingQueuePath + ".flush.lock", maxWaitMs: 0);
            if (xprocFlushLock == null)
            {
                return new SyncFlushResult(0, GetPendingItems(currentUserId).Count, 0, "Đang đồng bộ ở tiến trình khác.");
            }

            var snapLock = TryWithQueueRwLock(ReadQueueInternal, fallback: null, maxWaitMs: 1500);
            if (!snapLock.Acquired || snapLock.Value == null)
            {
                return new SyncFlushResult(0, GetPendingItems(currentUserId).Count, 0, "Tệp hàng đợi đang bận ở tiến trình khác — sẽ tự thử lại.");
            }
            List<PendingSyncItem> snapshot = snapLock.Value;
            if (snapshot.Count == 0) return new SyncFlushResult(0, 0, 0);

            var sentKeys = new HashSet<string>(StringComparer.Ordinal);
            var sentIds = new HashSet<string>(StringComparer.Ordinal);
            var failedUpdates = new Dictionary<string, (int RetryCount, string Status, string LastError, DateTimeOffset NextRetryUtc)>(StringComparer.Ordinal);

            int sent = 0, failed = 0;
            string? lastErr = null;
            var now = DateTimeOffset.UtcNow;

            foreach (var item in snapshot)
            {
                // Strict account isolation: ONLY send items explicitly owned by currentUserId (ownerless items stay isolated)
                bool belongsToCurrentUser = !string.IsNullOrWhiteSpace(item.UserId)
                    && string.Equals(item.UserId, currentUserId, StringComparison.OrdinalIgnoreCase);
                if (!belongsToCurrentUser)
                    continue;

                if (!forceNow && item.NextRetryUtc > now)
                    continue;

                try
                {
                    var payloadObj = JsonSerializer.Deserialize<JsonElement>(item.Body);
                    var resp = await PostJsonAsync(item.BaseUrl, item.Path, payloadObj, bearerToken, item.IdempotencyKey, queueOnFailure: false, ct: ct).ConfigureAwait(false);
                    if (resp.Ok)
                    {
                        sent++;
                        if (!string.IsNullOrEmpty(item.IdempotencyKey)) sentKeys.Add(item.IdempotencyKey);
                        if (!string.IsNullOrEmpty(item.Id)) sentIds.Add(item.Id);
                        continue;
                    }
                    failed++;
                    int nextRetry = item.RetryCount + 1;
                    string nextStatus = resp.StatusCode == 401 ? "failed" : "pending";
                    string errText = resp.StatusCode == 401
                        ? "Phiên đăng nhập hết hạn — vui lòng đăng nhập lại."
                        : (resp.Error ?? $"HTTP {resp.StatusCode}");
                    failedUpdates[item.IdempotencyKey] = (nextRetry, nextStatus, errText, DateTimeOffset.UtcNow + ComputeBackoff(nextRetry));
                    lastErr = errText;
                }
                catch (Exception ex)
                {
                    failed++;
                    int nextRetry = item.RetryCount + 1;
                    failedUpdates[item.IdempotencyKey] = (nextRetry, "failed", ex.Message, DateTimeOffset.UtcNow + ComputeBackoff(nextRetry));
                    lastErr = ex.Message;
                }
            }

            // 2. Re-read current queue from disk ONLY when holding .rw.lock and ONLY remove items actually sent
            var postFlush = TryWithQueueRwLock(() =>
            {
                var fresh = ReadQueueInternal();
                var merged = new List<PendingSyncItem>(fresh.Count);
                foreach (var cur in fresh)
                {
                    if ((!string.IsNullOrEmpty(cur.IdempotencyKey) && sentKeys.Contains(cur.IdempotencyKey))
                        || (!string.IsNullOrEmpty(cur.Id) && sentIds.Contains(cur.Id)))
                    {
                        continue; // Successfully synced -> remove ONLY this item
                    }
                    if (!string.IsNullOrEmpty(cur.IdempotencyKey) && failedUpdates.TryGetValue(cur.IdempotencyKey, out var upd))
                    {
                        cur.RetryCount = upd.RetryCount;
                        cur.Status = upd.Status;
                        cur.LastError = upd.LastError;
                        cur.NextRetryUtc = upd.NextRetryUtc;
                    }
                    merged.Add(cur);
                }
                WriteQueueAtomicInternal(merged);
                return merged.Count(x =>
                    !string.IsNullOrWhiteSpace(x.UserId) &&
                    string.Equals(x.UserId, currentUserId, StringComparison.OrdinalIgnoreCase));
            }, fallback: -1, maxWaitMs: 3000);
            int remainingForUser = postFlush.Acquired ? postFlush.Value : GetPendingItems(currentUserId).Count;

            NotifyQueueChanged();
            return new SyncFlushResult(sent, remainingForUser, failed, lastErr);
        }
        finally
        {
            InProcessFlushGate.Release();
        }
    }

    /// <summary>
    /// Option A (Blocker #4): Explicitly checks and claims ownerless legacy queue items ONLY for /api/sessions/{id}/sync-result.
    /// Server verifies exact attempt ownership (returns 403 if owned by another user or ownerless on server); rejected items remain isolated on disk.
    /// </summary>
    public async Task<SyncFlushResult> ClaimUnclaimedSyncResultsAsync(
        string? bearerToken,
        string? claimingUserId,
        CancellationToken ct = default)
    {
        if (OfflineMode || string.IsNullOrWhiteSpace(bearerToken) || string.IsNullOrWhiteSpace(claimingUserId))
            return new SyncFlushResult(0, GetUnclaimedSyncResultCount(), 0, "Cần đăng nhập trực tuyến để kiểm tra và nhận lại bài.");

        if (!await InProcessFlushGate.WaitAsync(0, ct).ConfigureAwait(false))
            return new SyncFlushResult(0, GetUnclaimedSyncResultCount(), 0, "Đang đồng bộ ở luồng khác.");

        try
        {
            using var xprocFlushLock = TryAcquireCrossProcessLock(PendingQueuePath + ".flush.lock", maxWaitMs: 0);
            if (xprocFlushLock == null)
                return new SyncFlushResult(0, GetUnclaimedSyncResultCount(), 0, "Đang đồng bộ ở tiến trình khác.");

            var snapLock = TryWithQueueRwLock(ReadQueueInternal, fallback: null, maxWaitMs: 1500);
            if (!snapLock.Acquired || snapLock.Value == null)
                return new SyncFlushResult(0, GetUnclaimedSyncResultCount(), 0, "Tệp hàng đợi đang bận ở tiến trình khác — hãy thử lại sau vài giây.");
            List<PendingSyncItem> snapshot = snapLock.Value;
            var candidates = snapshot
                .Where(x => string.IsNullOrWhiteSpace(x.UserId) && IsSyncResultPath(x.Path))
                .ToList();
            if (candidates.Count == 0)
                return new SyncFlushResult(0, 0, 0);

            var claimedKeys = new HashSet<string>(StringComparer.Ordinal);
            var claimedIds = new HashSet<string>(StringComparer.Ordinal);
            int sent = 0, rejected = 0;
            string? lastErr = null;

            foreach (var item in candidates)
            {
                try
                {
                    var payloadObj = JsonSerializer.Deserialize<JsonElement>(item.Body);
                    var resp = await PostJsonAsync(item.BaseUrl, item.Path, payloadObj, bearerToken, item.IdempotencyKey, queueOnFailure: false, ct: ct).ConfigureAwait(false);
                    if (resp.Ok)
                    {
                        sent++;
                        if (!string.IsNullOrEmpty(item.IdempotencyKey)) claimedKeys.Add(item.IdempotencyKey);
                        if (!string.IsNullOrEmpty(item.Id)) claimedIds.Add(item.Id);
                    }
                    else
                    {
                        rejected++;
                        lastErr = resp.StatusCode == 403
                            ? "Phiên thuộc tài khoản khác — giữ cách ly an toàn."
                            : (resp.Error ?? $"HTTP {resp.StatusCode}");
                    }
                }
                catch (Exception ex)
                {
                    rejected++;
                    lastErr = ex.Message;
                }
            }

            var postClaim = TryWithQueueRwLock(() =>
            {
                var fresh = ReadQueueInternal();
                var merged = new List<PendingSyncItem>(fresh.Count);
                foreach (var cur in fresh)
                {
                    if (string.IsNullOrWhiteSpace(cur.UserId) && IsSyncResultPath(cur.Path)
                        && ((!string.IsNullOrEmpty(cur.IdempotencyKey) && claimedKeys.Contains(cur.IdempotencyKey))
                            || (!string.IsNullOrEmpty(cur.Id) && claimedIds.Contains(cur.Id))))
                    {
                        continue; // Verified owner by server -> remove claimed item
                    }
                    merged.Add(cur); // Keep 403 / non-sync-result / newly added items untouched with UserId == ""
                }
                WriteQueueAtomicInternal(merged);
                return merged.Count(x => string.IsNullOrWhiteSpace(x.UserId) && IsSyncResultPath(x.Path));
            }, fallback: -1, maxWaitMs: 3000);
            int remainingUnclaimed = postClaim.Acquired ? postClaim.Value : GetUnclaimedSyncResultCount();

            NotifyQueueChanged();
            return new SyncFlushResult(sent, remainingUnclaimed, rejected, lastErr);
        }
        finally
        {
            InProcessFlushGate.Release();
        }
    }

    public void Dispose() => _http.Dispose();
}
