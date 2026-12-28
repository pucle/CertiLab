using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ExamEngine;

public record LibraryEntry(string FilePath, string Title, bool BuiltIn, bool Registered, bool InDefaultDir);

/// <summary>Thư viện đề: đề có sẵn (cạnh add-in), thư mục mặc định của người dùng và các file đề đã nhập từ nơi khác.</summary>
public static class ExamLibrary
{
    public class ExamSettings
    {
        public List<string> ExamFiles { get; set; } = new();
        /// <summary>auto | light | dark | green</summary>
        public string Theme { get; set; } = "auto";
        /// <summary>vi | en</summary>
        public string Language { get; set; } = "vi";
        public string StudentName { get; set; } = "";
        public string LmsUrl { get; set; } = "";
        public string LmsToken { get; set; } = "";
        public string LmsClass { get; set; } = "";
        /// <summary>Khoá công khai (PEM) của giáo viên được tin cậy để xác thực chữ ký đề.</summary>
        public List<string> TrustedKeys { get; set; } = new();
        public bool RequireSigned { get; set; }
        public string StudentId { get; set; } = "";
        public string StudentClass { get; set; } = "";
    }

    /// <summary>Địa chỉ Server LMS/Live mặc định biên dịch sẵn trong mã nguồn (có thể ghi đè qua settings/lms-server.txt/biến môi trường).</summary>
    public const string DefaultServerUrl = "http://localhost:8000";

    public const string MigrationMarkerFileName = ".migration-v2.done";
    public const string MigrationJournalFileName = ".migration-v2.journal.json";
    public const string MigrationLockFileName = ".migration-v2.lock";
    private static readonly object MigrationSync = new();
    static bool _migratedLegacyDataDir;

    /// <summary>Chỉ dùng trong self-test để cô lập thư mục %LOCALAPPDATA% giả lập, không đụng dữ liệu thật trên máy.</summary>
    public static string? LocalAppDataRootOverride { get; set; }

    public static string ResolveLocalAppDataRoot() =>
        !string.IsNullOrWhiteSpace(LocalAppDataRootOverride)
            ? LocalAppDataRootOverride!
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static void ResetMigrationCacheForTesting() => _migratedLegacyDataDir = false;

    public static string LegacyMosPracticeDataDir =>
        Path.Combine(ResolveLocalAppDataRoot(), "MosPractice");

    public static string LegacyDataDir =>
        Path.Combine(ResolveLocalAppDataRoot(), "ExcelPractice");

    private static readonly string[] SingleMigratedFiles =
    {
        "desktop-prefs.json",
        "saved-session.json",
        "history.json",
        "stats.json",
        "resume.json",
        "live_session.json",
        "settings.json",
        "update-prefs.json",
        "auth.dpapi",
        "auth-session.dat",
        "auth.dat",
        "lms-server.txt",
        "web-url.txt",
        "preferred-app.txt",
    };

    private static readonly string[] MigratedSubDirs =
    {
        "Exams",
        "Inbox",
        "History",
        "PendingExamSubmissions",
        "sessions",
        "live",
        "Recovery",
    };

    private enum CandidateStatus { Missing, Locked, CorruptOrEmpty, Valid }

    private static FileStream? TryAcquireMigrationLock(string targetDir, int maxWaitMs = 4000)
    {
        Directory.CreateDirectory(targetDir);
        var lockPath = Path.Combine(targetDir, MigrationLockFileName);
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
                Thread.Sleep(15);
            }
        }
    }

    private static void WriteTextAtomicPid(string dstPath, string content)
    {
        var dir = Path.GetDirectoryName(dstPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{dstPath}.{Environment.ProcessId}.tmp";
        var bytes = new UTF8Encoding(false).GetBytes(content);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, dstPath, overwrite: true);
    }

    private static HashSet<string> LoadJournalUnderLock(string targetDir)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var journalPath = Path.Combine(targetDir, MigrationJournalFileName);
        if (File.Exists(journalPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(journalPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("handled", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        var s = el.GetString();
                        if (!string.IsNullOrWhiteSpace(s)) set.Add(s);
                    }
                }
            }
            catch { }
        }

        // Drain any lock-free sidecar tombstones recorded while .migration-v2.lock was held by another process
        try
        {
            var sidecars = Directory.GetFiles(targetDir, ".migration-v2.handled.*.json");
            if (sidecars.Length > 0)
            {
                foreach (var sc in sidecars)
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(sc, Encoding.UTF8));
                        if (doc.RootElement.TryGetProperty("handled", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in arr.EnumerateArray())
                            {
                                var s = el.GetString();
                                if (!string.IsNullOrWhiteSpace(s)) set.Add(s);
                            }
                        }
                        File.Delete(sc);
                    }
                    catch { }
                }
                SaveJournalUnderLock(targetDir, set);
            }
        }
        catch { }

        return set;
    }

    private static void SaveJournalUnderLock(string targetDir, HashSet<string> set)
    {
        var journalPath = Path.Combine(targetDir, MigrationJournalFileName);
        var payload = JsonSerializer.Serialize(new
        {
            version = 2,
            updatedAtUtc = DateTime.UtcNow.ToString("O"),
            handled = set.OrderBy(x => x, StringComparer.Ordinal).ToArray()
        });
        WriteTextAtomicPid(journalPath, payload);
    }

    /// <summary>
    /// Ghi nhận các hạng mục đã được người dùng xử lý chủ động (ví dụ Logout hoặc xóa phiên saved-session.json),
    /// kể cả khi tệp cũ đang bị khóa chưa chuyển xong, để lần chuyển tiếp theo không bao giờ khôi phục lại chúng.
    /// </summary>
    public static void MarkMigrationItemsHandled(params string[] itemKeys)
    {
        if (itemKeys == null || itemKeys.Length == 0) return;
        try
        {
            var target = Path.Combine(ResolveLocalAppDataRoot(), "CertiLab");
            Directory.CreateDirectory(target);
            if (File.Exists(Path.Combine(target, MigrationMarkerFileName)))
                return;

            lock (MigrationSync)
            {
                using var xproc = TryAcquireMigrationLock(target, maxWaitMs: 1500);
                if (xproc != null)
                {
                    if (File.Exists(Path.Combine(target, MigrationMarkerFileName)))
                        return;
                    var journal = LoadJournalUnderLock(target);
                    bool added = false;
                    foreach (var k in itemKeys)
                        if (!string.IsNullOrWhiteSpace(k) && journal.Add(k))
                            added = true;
                    if (added)
                        SaveJournalUnderLock(target, journal);
                }
                else
                {
                    var sidecar = Path.Combine(target, $".migration-v2.handled.{Environment.ProcessId}_{Guid.NewGuid():N}.json");
                    WriteTextAtomicPid(sidecar, JsonSerializer.Serialize(new { handled = itemKeys }));
                }
            }
        }
        catch { }
    }

    public static string DataDir
    {
        get
        {
            var dir = Path.Combine(ResolveLocalAppDataRoot(), "CertiLab");
            Directory.CreateDirectory(dir);
            EnsureDataMigrated();
            return dir;
        }
    }

    /// <summary>
    /// Chuyển dữ liệu người dùng từ %LOCALAPPDATA%\MosPractice và \ExcelPractice sang \CertiLab:
    /// - Khóa liên tiến trình (.migration-v2.lock) + mọi tệp tạm gắn PID.
    /// - Sổ tiến độ từng mục (.migration-v2.journal.json): tệp bị khóa sẽ chờ lượt sau, CHỈ ghi .migration-v2.done khi TẤT CẢ thành công.
    /// - Các mục đã chuyển xong hoặc đã bị người dùng xóa / đăng xuất tuyệt đối không bao giờ sống lại.
    /// </summary>
    public static void EnsureDataMigrated()
    {
        if (_migratedLegacyDataDir) return;
        lock (MigrationSync)
        {
            if (_migratedLegacyDataDir) return;
            try
            {
                var target = Path.Combine(ResolveLocalAppDataRoot(), "CertiLab");
                Directory.CreateDirectory(target);
                var markerPath = Path.Combine(target, MigrationMarkerFileName);
                if (File.Exists(markerPath))
                {
                    _migratedLegacyDataDir = true;
                    return;
                }

                using var xprocLock = TryAcquireMigrationLock(target, maxWaitMs: 4000);
                if (xprocLock == null)
                    return;

                if (File.Exists(markerPath))
                {
                    _migratedLegacyDataDir = true;
                    return;
                }

                var journal = LoadJournalUnderLock(target);
                bool allSucceeded = true;
                bool journalChanged = false;
                bool loggedOutFlag = journal.Contains("auth:logged_out");
                var legacyRoots = new[] { LegacyMosPracticeDataDir, LegacyDataDir };

                // 1. Merge JSONL files (oldest -> newest -> current CertiLab)
                foreach (var (jKey, fName, isHist) in new[]
                {
                    ("jsonl:history.jsonl", "history.jsonl", true),
                    ("jsonl:pending-sync.jsonl", "pending-sync.jsonl", false),
                })
                {
                    if (journal.Contains(jKey)) continue;
                    if (MergeJsonlFiles(new[] { LegacyDataDir, LegacyMosPracticeDataDir, target }, Path.Combine(target, fName), isHist))
                    {
                        journal.Add(jKey);
                        journalChanged = true;
                    }
                    else
                    {
                        allSucceeded = false;
                    }
                }

                // 2. Migrate single config / session / auth files, keeping newest valid copy
                foreach (var fileName in SingleMigratedFiles)
                {
                    var fKey = $"file:{fileName}";
                    bool isAuthBinary = fileName is "auth.dpapi" or "auth-session.dat" or "auth.dat";
                    if (loggedOutFlag && isAuthBinary)
                    {
                        foreach (var dir in new[] { target, LegacyMosPracticeDataDir, LegacyDataDir })
                        {
                            var p = Path.Combine(dir, fileName);
                            if (!File.Exists(p)) continue;
                            try { File.Delete(p); }
                            catch { allSucceeded = false; }
                        }
                        if (journal.Add(fKey)) journalChanged = true;
                        continue;
                    }

                    if (journal.Contains(fKey)) continue;

                    string? bestSrc = null;
                    DateTime bestSrcUtc = DateTime.MinValue;
                    bool anyLocked = false;
                    foreach (var root in legacyRoots)
                    {
                        if (!Directory.Exists(root)) continue;
                        var candidate = Path.Combine(root, fileName);
                        var st = InspectCandidateFile(candidate);
                        if (st == CandidateStatus.Locked)
                        {
                            anyLocked = true;
                            break;
                        }
                        if (st != CandidateStatus.Valid) continue;
                        var mtime = File.GetLastWriteTimeUtc(candidate);
                        if (bestSrc == null || mtime > bestSrcUtc)
                        {
                            bestSrc = candidate;
                            bestSrcUtc = mtime;
                        }
                    }

                    if (anyLocked)
                    {
                        allSucceeded = false;
                        continue;
                    }

                    bool stepOk = true;
                    if (bestSrc != null)
                    {
                        var dst = Path.Combine(target, fileName);
                        var dstSt = InspectCandidateFile(dst);
                        if (dstSt == CandidateStatus.Locked)
                        {
                            allSucceeded = false;
                            continue;
                        }
                        bool dstValid = dstSt == CandidateStatus.Valid;
                        DateTime dstUtc = dstValid ? File.GetLastWriteTimeUtc(dst) : DateTime.MinValue;
                        if (!dstValid || bestSrcUtc > dstUtc)
                        {
                            stepOk = CopyFileAtomicPreserveTime(bestSrc, dst, bestSrcUtc);
                        }
                    }

                    if (!stepOk)
                    {
                        allSucceeded = false;
                        continue;
                    }

                    if (loggedOutFlag && string.Equals(fileName, "settings.json", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!ScrubAllSettingsAuthTokensStrict())
                        {
                            allSucceeded = false;
                            continue;
                        }
                    }

                    journal.Add(fKey);
                    journalChanged = true;
                }

                // 3. Migrate subdirectories recursively without deleting legacy sources
                foreach (var sub in MigratedSubDirs)
                {
                    foreach (var root in legacyRoots)
                    {
                        var srcSub = Path.Combine(root, sub);
                        if (!Directory.Exists(srcSub)) continue;
                        if (!CopyDirectoryJournaled(srcSub, Path.Combine(target, sub), sub, journal, ref journalChanged))
                            allSucceeded = false;
                    }
                }

                // 4. Write persistent .migration-v2.done ONLY when 100% of items succeeded!
                if (allSucceeded)
                {
                    WriteTextAtomicPid(markerPath, JsonSerializer.Serialize(new
                    {
                        version = 2,
                        completedAtUtc = DateTime.UtcNow.ToString("O")
                    }));
                    var journalPath = Path.Combine(target, MigrationJournalFileName);
                    try { if (File.Exists(journalPath)) File.Delete(journalPath); } catch { }
                    _migratedLegacyDataDir = true;
                }
                else if (journalChanged)
                {
                    SaveJournalUnderLock(target, journal);
                }
            }
            catch
            {
                // Leave marker absent so next startup can safely complete remaining items.
            }
        }
    }

    private static CandidateStatus InspectCandidateFile(string path)
    {
        if (!File.Exists(path)) return CandidateStatus.Missing;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length <= 0) return CandidateStatus.CorruptOrEmpty;
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                using var sr = new StreamReader(fs, Encoding.UTF8);
                var raw = sr.ReadToEnd();
                try
                {
                    using var _ = JsonDocument.Parse(raw);
                }
                catch
                {
                    return CandidateStatus.CorruptOrEmpty;
                }
            }
            return CandidateStatus.Valid;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CandidateStatus.Locked;
        }
        catch
        {
            return CandidateStatus.CorruptOrEmpty;
        }
    }

    private static bool CopyFileAtomicPreserveTime(string src, string dst, DateTime srcUtc)
    {
        var tmp = $"{dst}.{Environment.ProcessId}.mig.tmp";
        try
        {
            var dir = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                inFs.CopyTo(outFs);
                outFs.Flush(flushToDisk: true);
            }
            File.Move(tmp, dst, overwrite: true);
            try { File.SetLastWriteTimeUtc(dst, srcUtc); } catch { }
            return true;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    private static bool CopyDirectoryJournaled(
        string srcDir,
        string dstDir,
        string relPrefix,
        HashSet<string> journal,
        ref bool journalChanged)
    {
        bool ok = true;
        try
        {
            Directory.CreateDirectory(dstDir);
            foreach (var f in Directory.EnumerateFiles(srcDir))
            {
                var name = Path.GetFileName(f);
                var jKey = $"sub:{relPrefix}/{name}";
                if (journal.Contains(jKey)) continue;

                var st = InspectCandidateFile(f);
                if (st == CandidateStatus.Locked)
                {
                    ok = false;
                    continue;
                }
                if (st != CandidateStatus.Valid)
                {
                    journal.Add(jKey);
                    journalChanged = true;
                    continue;
                }

                var srcUtc = File.GetLastWriteTimeUtc(f);
                var dstF = Path.Combine(dstDir, name);
                var dstSt = InspectCandidateFile(dstF);
                if (dstSt == CandidateStatus.Locked)
                {
                    ok = false;
                    continue;
                }
                bool dstValid = dstSt == CandidateStatus.Valid;
                DateTime dstUtc = dstValid ? File.GetLastWriteTimeUtc(dstF) : DateTime.MinValue;
                if (!dstValid || srcUtc > dstUtc)
                {
                    if (!CopyFileAtomicPreserveTime(f, dstF, srcUtc))
                    {
                        ok = false;
                        continue;
                    }
                }
                journal.Add(jKey);
                journalChanged = true;
            }
            foreach (var sub in Directory.EnumerateDirectories(srcDir))
            {
                var subName = Path.GetFileName(sub);
                if (!CopyDirectoryJournaled(sub, Path.Combine(dstDir, subName), $"{relPrefix}/{subName}", journal, ref journalChanged))
                    ok = false;
            }
        }
        catch
        {
            ok = false;
        }
        return ok;
    }

    private static bool MergeJsonlFiles(string[] orderedDirs, string dstFile, bool isHistory)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<(string SortKey, int Order, string RawLine)>();
        bool anySourceExisted = false;
        int order = 0;

        foreach (var dir in orderedDirs)
        {
            var p = Path.Combine(dir, Path.GetFileName(dstFile));
            if (!File.Exists(p)) continue;
            anySourceExisted = true;
            var lines = new List<string>();
            try
            {
                using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs, Encoding.UTF8);
                string? line;
                while ((line = sr.ReadLine()) != null) lines.Add(line);
            }
            catch
            {
                return false;
            }

            foreach (var raw in lines)
            {
                var trimmed = raw.Trim();
                if (trimmed.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var r = doc.RootElement;
                    if (r.ValueKind != JsonValueKind.Object) continue;

                    string dedupeKey;
                    string sortKey = "";
                    if (isHistory)
                    {
                        var at = r.TryGetProperty("at", out var a) ? (a.GetString() ?? "") : "";
                        var app = r.TryGetProperty("app", out var ap) ? (ap.GetString() ?? "") : "";
                        var title = r.TryGetProperty("title", out var t) ? (t.GetString() ?? "") : "";
                        var mode = r.TryGetProperty("mode", out var m) ? (m.GetString() ?? "") : "";
                        var sc = r.TryGetProperty("score1000", out var s) && s.TryGetInt32(out var sv) ? sv.ToString() : "";
                        sortKey = at;
                        dedupeKey = !string.IsNullOrEmpty(at) || !string.IsNullOrEmpty(title)
                            ? $"{at}|{app.ToLowerInvariant()}|{title}|{mode.ToLowerInvariant()}|{sc}"
                            : trimmed;
                    }
                    else
                    {
                        var ik = r.TryGetProperty("idempotencyKey", out var ip) ? (ip.GetString() ?? "")
                               : r.TryGetProperty("IdempotencyKey", out var ip2) ? (ip2.GetString() ?? "") : "";
                        dedupeKey = !string.IsNullOrEmpty(ik) ? ik : trimmed;
                    }

                    if (seen.Add(dedupeKey))
                    {
                        entries.Add((sortKey, order++, trimmed));
                    }
                }
                catch { }
            }
        }

        if (!anySourceExisted) return true;

        if (isHistory)
        {
            entries = entries
                .OrderBy(e => e.SortKey, StringComparer.Ordinal)
                .ThenBy(e => e.Order)
                .ToList();
        }

        var tmp = $"{dstFile}.{Environment.ProcessId}.mig.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
            var sb = new StringBuilder();
            foreach (var e in entries) sb.AppendLine(e.RawLine);
            var bytes = new UTF8Encoding(false).GetBytes(sb.ToString());
            using (var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                outFs.Write(bytes, 0, bytes.Length);
                outFs.Flush(flushToDisk: true);
            }
            File.Move(tmp, dstFile, overwrite: true);
            return true;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    private static bool ScrubAllSettingsAuthTokensStrict()
    {
        bool allOk = true;
        var root = ResolveLocalAppDataRoot();
        foreach (var folder in new[] { "CertiLab", "MosPractice", "ExcelPractice" })
        {
            var settingsFile = Path.Combine(root, folder, "settings.json");
            if (!File.Exists(settingsFile)) continue;
            try
            {
                string raw;
                using (var fs = new FileStream(settingsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                    raw = sr.ReadToEnd();

                var node = JsonNode.Parse(raw) as JsonObject;
                if (node == null) continue;
                bool changed = false;
                foreach (var key in node.Select(kv => kv.Key).ToList())
                {
                    if (string.Equals(key, "LmsToken", StringComparison.OrdinalIgnoreCase))
                    {
                        var cur = node[key]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(cur))
                        {
                            node[key] = "";
                            changed = true;
                        }
                    }
                }
                if (changed)
                {
                    WriteTextAtomicPid(settingsFile, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                allOk = false;
            }
            catch { }
        }
        return allOk;
    }

    /// <summary>
    /// Xóa LmsToken trong settings.json ở CẢ 3 thư mục (CertiLab, MosPractice, ExcelPractice) khi người dùng đăng xuất,
    /// đồng thời ghi nhận vào journal để kể cả khi tệp cũ đang bị khóa thì lúc mở khóa cũng không bao giờ sống lại.
    /// </summary>
    public static void ClearAllLegacyAndCurrentAuthTokens()
    {
        MarkMigrationItemsHandled("auth:logged_out", "file:auth.dpapi", "file:auth-session.dat", "file:auth.dat");
        ScrubAllSettingsAuthTokensStrict();
    }
    public static string DefaultDir => Path.Combine(DataDir, "Exams");
    static string SettingsPath => Path.Combine(DataDir, "settings.json");

    /// <summary>
    /// Chuẩn hoá địa chỉ máy chủ: bỏ khoảng trắng, dấu "/" cuối và đuôi "/api" (hay bị dán thừa), thêm https:// nếu thiếu.
    /// Ví dụ "excel-api.onrender.com/api/" thành "https://excel-api.onrender.com".
    /// </summary>
    public static string NormalizeServerUrl(string? url)
    {
        var u = (url ?? "").Trim().Trim('"');
        if (u.Length == 0) return "";
        if (!u.Contains("://")) u = (u.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) || u.StartsWith("127.") ? "http://" : "https://") + u;
        u = u.TrimEnd('/');
        if (u.EndsWith("/api", StringComparison.OrdinalIgnoreCase)) u = u[..^4].TrimEnd('/');
        return u;
    }

    static bool IsLocalAddress(string url) =>
        url.Contains("://localhost", StringComparison.OrdinalIgnoreCase) || url.Contains("://127.", StringComparison.OrdinalIgnoreCase);

    static string? ReadServerFile(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        try
        {
            var txt = Path.Combine(dir, "lms-server.txt");
            if (!File.Exists(txt)) return null;
            var u = NormalizeServerUrl(File.ReadAllText(txt));
            return u.Length > 0 ? u : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Mọi địa chỉ máy chủ có thể dùng, theo thứ tự ưu tiên: đã lưu (settings.json), biến môi trường EXCELPRACTICE_SERVER_URL,
    /// file lms-server.txt (cạnh add-in, trong gói cài), mặc định biên dịch sẵn. Đã chuẩn hoá và loại trùng.
    /// </summary>
    public static List<string> ServerCandidates(string? baseDir = null)
    {
        var list = new List<string>();
        void Add(string? u) { var n = NormalizeServerUrl(u); if (n.Length > 0 && !list.Contains(n, StringComparer.OrdinalIgnoreCase)) list.Add(n); }
        Add(GetLms().url);
        Add(Environment.GetEnvironmentVariable("MOSPRACTICE_SERVER_URL"));
        Add(Environment.GetEnvironmentVariable("EXCELPRACTICE_SERVER_URL"));
        foreach (var dir in new[] { baseDir, AppContext.BaseDirectory, DataDir, Path.Combine(LegacyMosPracticeDataDir, "App"), LegacyMosPracticeDataDir, LegacyDataDir }) Add(ReadServerFile(dir));
        Add(DefaultServerUrl);
        return list;
    }

    /// <summary>True nếu máy này chưa có địa chỉ máy chủ thật (chỉ có localhost hoặc không có gì) và cần hỏi người dùng.</summary>
    public static bool NeedsServerSetup(string? baseDir = null) => ServerCandidates(baseDir).All(IsLocalAddress);

    /// <summary>Địa chỉ ưu tiên cao nhất (không kiểm tra kết nối). Dùng khi chỉ cần điền sẵn vào ô nhập.</summary>
    public static string ResolveServerUrl(string? baseDir = null) => ServerCandidates(baseDir).First();

    /// <summary>
    /// Tìm địa chỉ máy chủ ĐANG HOẠT ĐỘNG: thử địa chỉ người dùng vừa nhập (nếu có), rồi lần lượt các địa chỉ ứng viên.
    /// Địa chỉ cũ/sai còn lưu trong settings.json (localhost, địa chỉ trang web...) sẽ bị bỏ qua và được thay bằng địa chỉ đúng
    /// lấy từ gói cài. Địa chỉ chạy được sẽ được lưu lại. Trả về (url, null) nếu thành công, ngược lại (null, lý do).
    /// </summary>
    public static async Task<(string? url, string? problem)> FindWorkingServerAsync(string? baseDir, string? preferred = null)
    {
        var tryList = new List<string>();
        var pref = NormalizeServerUrl(preferred);
        if (pref.Length > 0) tryList.Add(pref);
        foreach (var c in ServerCandidates(baseDir)) if (!tryList.Contains(c, StringComparer.OrdinalIgnoreCase)) tryList.Add(c);

        string? firstProblem = null;
        for (int i = 0; i < tryList.Count; i++)
        {
            var url = tryList[i];
            // Địa chỉ đầu tiên được thử kỹ hơn (máy chủ Render có thể đang ngủ), các địa chỉ sau thử nhanh.
            var problem = await LiveHttpClient.CheckServerAsync(url, i == 0 ? 4 : 1);
            if (problem == null)
            {
                var (_, tok, cls) = GetLms();
                if (!string.Equals(GetLms().url, url, StringComparison.OrdinalIgnoreCase)) SetLms(url, tok, cls);
                return (url, null);
            }
            firstProblem ??= problem;
        }
        var hint = tryList.All(IsLocalAddress)
            ? " Máy này chưa được cấu hình địa chỉ máy chủ của lớp: hãy cài lại bằng gói cài do giáo viên cung cấp (có file lms-server.txt) hoặc nhập địa chỉ ở mục Nâng cao."
            : "";
        return (null, (firstProblem ?? "Không kết nối được máy chủ.") + hint);
    }

    public static (string url, string token, string classCode) GetLms() { var s = LoadSettings(); return (s.LmsUrl ?? "", s.LmsToken ?? "", s.LmsClass ?? ""); }

    public static void SetLms(string url, string token, string classCode)
    {
        var s = LoadSettings();
        s.LmsUrl = NormalizeServerUrl(url); s.LmsToken = token.Trim(); s.LmsClass = classCode.Trim();
        SaveSettings(s);
    }

    public static List<string> GetTrustedKeys() => LoadSettings().TrustedKeys ?? new();
    public static bool GetRequireSigned() => LoadSettings().RequireSigned;

    public static void AddTrustedKey(string publicPem)
    {
        var s = LoadSettings();
        s.TrustedKeys ??= new();
        if (!s.TrustedKeys.Contains(publicPem.Trim())) s.TrustedKeys.Add(publicPem.Trim());
        SaveSettings(s);
    }

    public static StudentInfo GetStudent()
    {
        var s = LoadSettings();
        return new StudentInfo { Name = s.StudentName ?? "", Id = s.StudentId ?? "", ClassName = s.StudentClass ?? "" };
    }

    public static void SetStudent(StudentInfo st)
    {
        var s = LoadSettings();
        s.StudentName = st.Name; s.StudentId = st.Id; s.StudentClass = st.ClassName;
        SaveSettings(s);
    }

    public static string GetLanguage() => LoadSettings().Language is { Length: > 0 } l ? l : "vi";

    public static void SetLanguage(string lang)
    {
        var s = LoadSettings();
        s.Language = lang;
        SaveSettings(s);
    }

    public static string GetTheme() => LoadSettings().Theme is { Length: > 0 } t ? t : "auto";

    public static void SetTheme(string theme)
    {
        var s = LoadSettings();
        s.Theme = theme;
        SaveSettings(s);
    }

    public static void EnsureDefaultDir() => Directory.CreateDirectory(DefaultDir);

    static ExamSettings LoadSettings()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return JsonSerializer.Deserialize<ExamSettings>(File.ReadAllText(SettingsPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new ExamSettings();
        }
        catch { }
        return new ExamSettings();
    }

    static void SaveSettings(ExamSettings s)
    {
        Directory.CreateDirectory(DataDir);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
    }

    static string Full(string p) => Path.GetFullPath(p);

    static bool SameDir(string a, string? b) =>
        b != null && string.Equals(Full(a).TrimEnd('\\', '/'), Full(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Ghi nhớ một file đề (ở bất kỳ thư mục nào) để lần sau vẫn hiện trong danh sách.</summary>
    public static void AddFile(string path)
    {
        var full = Full(path);
        var s = LoadSettings();
        if (!s.ExamFiles.Any(f => string.Equals(Full(f), full, StringComparison.OrdinalIgnoreCase)))
        {
            s.ExamFiles.Add(full);
            SaveSettings(s);
        }
    }

    public static void RemoveFile(string path)
    {
        var full = Full(path);
        var s = LoadSettings();
        s.ExamFiles.RemoveAll(f => string.Equals(Full(f), full, StringComparison.OrdinalIgnoreCase));
        SaveSettings(s);
    }

    /// <summary>Xoá file đề và các file mẫu .xlsx kèm theo (chỉ dùng cho đề nằm trong thư mục mặc định).</summary>
    public static void DeleteExamFiles(string path)
    {
        var dir = Path.GetDirectoryName(Full(path))!;
        try
        {
            var ex = Exam.Load(path);
            foreach (var p in ex.Projects)
            {
                var t = Path.Combine(dir, p.Template);
                if (File.Exists(t)) File.Delete(t);
            }
        }
        catch { }
        if (File.Exists(path)) File.Delete(path);
        RemoveFile(path);
    }

    public static List<LibraryEntry> List(string? builtInDir)
    {
        var settings = LoadSettings();
        var registered = new HashSet<string>(settings.ExamFiles.Select(Full), StringComparer.OrdinalIgnoreCase);

        var paths = new List<string>();
        void AddDir(string? d) { if (d != null && Directory.Exists(d)) paths.AddRange(Directory.GetFiles(d, "*.json")); }
        AddDir(builtInDir);
        AddDir(DefaultDir);
        paths.AddRange(settings.ExamFiles.Where(File.Exists));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<LibraryEntry>();
        foreach (var p in paths)
        {
            var full = Full(p);
            if (!seen.Add(full)) continue;
            try
            {
                var ex = Exam.Load(full);
                if (ex.Projects.Count == 0) continue;
                var dir = Path.GetDirectoryName(full) ?? "";
                var title = string.IsNullOrWhiteSpace(ex.TitleL()) ? Path.GetFileNameWithoutExtension(full) : ex.TitleL();
                list.Add(new LibraryEntry(full, title, SameDir(dir, builtInDir), registered.Contains(full), SameDir(dir, DefaultDir)));
            }
            catch { /* không phải file đề hợp lệ */ }
        }
        return list.OrderBy(e => e.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Copy file kể cả khi Excel đang mở nó (cho phép đọc chung).</summary>
    public static void CopyShared(string src, string dst)
    {
        if (string.Equals(Full(src), Full(dst), StringComparison.OrdinalIgnoreCase)) return;
        using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    public static bool SamePath(string a, string b) =>
        string.Equals(Full(a), Full(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Biến chuỗi bất kỳ thành tên file an toàn.</summary>
    public static string Sanitize(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var chars = s.Trim().Select(ch => bad.Contains(ch) || ch == ' ' ? '_' : ch).ToArray();
        var r = new string(chars);
        return r.Length == 0 ? "exam" : r;
    }
}
