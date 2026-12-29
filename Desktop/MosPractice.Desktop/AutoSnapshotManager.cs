using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MosPractice.Desktop;

public sealed class SubmittedProjectSnapshot
{
    public string FileName { get; set; } = "";
    public string Sha256 { get; set; } = "";
}

public sealed class RecoveryManifest
{
    public string SessionKey { get; set; } = "";
    public string UserId { get; set; } = "";
    public string AttemptId { get; set; } = "";
    public string ExamId { get; set; } = "";
    public string ExamTitle { get; set; } = "";
    public string ExamPath { get; set; } = "";
    public string PackageCacheFileName { get; set; } = "";
    public string AppKind { get; set; } = "excel";
    public string Mode { get; set; } = "training";
    public string ProjectId { get; set; } = "";
    public int ProjectIndex { get; set; }
    public int ActiveTab { get; set; } = 1;
    public int ElapsedSeconds { get; set; }
    public int RemainingSeconds { get; set; }
    public string[] ViewedTasks { get; set; } = Array.Empty<string>();
    public string[] FlaggedTasks { get; set; } = Array.Empty<string>();
    public string[] DoneTasks { get; set; } = Array.Empty<string>();
    public string[] SkippedTasks { get; set; } = Array.Empty<string>();
    public Dictionary<string, SubmittedProjectSnapshot> SubmittedProjects { get; set; } = new();
    public string DocumentFileName { get; set; } = "";
    public string DocumentSha256 { get; set; } = "";
    public int Generation { get; set; }
    public int RecoveryCount { get; set; }
    public bool RecoveredAfterCrash { get; set; }
    public string SavedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToString("O");
}

public sealed record SnapshotSaveResult(bool Ok, int Generation, string? Sha256, string? ErrorMessage = null);

/// <summary>
/// Atomic, checksum-verified 3-generation AutoSnapshot & Crash Recovery manager (Prompt 6):
/// - Writes temp file -> verifies SHA-256 -> atomically renames into rotating slot (v1 -> v2 -> v3).
/// - On recovery, reads newest valid generation whose manifest JSON + document SHA-256 both verify;
///   corrupted newest generation transparently falls back to previous valid generation!
/// - Preserves Testing countdown (RemainingSeconds) and AttemptId without resetting timer or creating new attempt.
/// - Account-isolated by UserId for shared lab computers.
/// </summary>
public sealed class AutoSnapshotManager
{
    public const int MaxGenerations = 3;
    public static string? RootDirOverrideForTest { get; set; }
    private readonly string _rootDir;
    private int _nextSlot;
    private bool _inProgress;

    public AutoSnapshotManager(string? rootDirOverride = null)
    {
        var chosen = !string.IsNullOrWhiteSpace(rootDirOverride) ? rootDirOverride : RootDirOverrideForTest;
        _rootDir = string.IsNullOrWhiteSpace(chosen)
            ? Path.Combine(AppBrand.DataDir, "Recovery")
            : chosen!;
    }

    public string RootDir => _rootDir;

    public static string ComputeSha256(string filePath)
    {
        using var sha = SHA256.Create();
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
    }

    private static string SafeKey(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
        return sb.Length > 0 ? sb.ToString() : "default";
    }

    public SnapshotSaveResult SaveAtomicSnapshot(
        string sessionKey,
        string sourceDocPath,
        RecoveryManifest manifest,
        Action<string>? customWriter = null)
    {
        if (_inProgress)
            return new SnapshotSaveResult(false, 0, null, "Đang lưu bản chụp trước đó.");

        _inProgress = true;
        try
        {
            Directory.CreateDirectory(_rootDir);
            var safe = SafeKey(sessionKey);
            int slot = (_nextSlot % MaxGenerations) + 1;

            var ext = Path.GetExtension(sourceDocPath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".xlsx";

            var docName = $"snap_{safe}_v{slot}{ext}";
            var docFinal = Path.Combine(_rootDir, docName);
            var docTmp = docFinal + ".tmp";

            if (customWriter != null)
            {
                customWriter(docTmp);
            }
            else
            {
                using var src = new FileStream(sourceDocPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var dst = new FileStream(docTmp, FileMode.Create, FileAccess.Write, FileShare.None);
                src.CopyTo(dst);
                dst.Flush(true);
            }

            if (!File.Exists(docTmp) || new FileInfo(docTmp).Length == 0)
                throw new IOException("Tệp chụp tạm trống hoặc không tạo được.");

            var sha = ComputeSha256(docTmp);
            File.Move(docTmp, docFinal, overwrite: true);

            manifest.SessionKey = safe;
            manifest.DocumentFileName = docName;
            manifest.DocumentSha256 = sha;
            manifest.Generation = slot;
            manifest.SavedAtUtc = DateTimeOffset.UtcNow.ToString("O");

            var metaFinal = Path.Combine(_rootDir, $"meta_{safe}_v{slot}.json");
            var metaTmp = metaFinal + ".tmp";
            var metaBytes = new UTF8Encoding(false).GetBytes(
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            using (var mfs = new FileStream(metaTmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                mfs.Write(metaBytes, 0, metaBytes.Length);
                mfs.Flush(flushToDisk: true);
            }
            File.Move(metaTmp, metaFinal, overwrite: true);
            _nextSlot++;

            return new SnapshotSaveResult(true, slot, sha);
        }
        catch (IOException ioEx)
        {
            return new SnapshotSaveResult(false, 0, null, $"Không thể lưu bản chụp dự phòng (kiểm tra dung lượng đĩa): {ioEx.Message}");
        }
        catch (UnauthorizedAccessException authEx)
        {
            return new SnapshotSaveResult(false, 0, null, $"Không có quyền ghi vào thư mục sao lưu: {authEx.Message}");
        }
        catch (Exception ex)
        {
            return new SnapshotSaveResult(false, 0, null, $"Tạm bỏ qua bản chụp tự động: {ex.Message}");
        }
        finally
        {
            _inProgress = false;
        }
    }

    /// <summary>
    /// Finds the newest checksum-verified recovery manifest for the given user (account-isolated).
    /// Automatically skips corrupted manifests or documents with mismatched SHA-256 and falls back to earlier slots.
    /// </summary>
    public (RecoveryManifest Manifest, string DocumentPath)? TryFindLatestValid(string? currentUserId)
    {
        if (!Directory.Exists(_rootDir)) return null;

        var candidates = new List<(DateTimeOffset SavedAt, RecoveryManifest Manifest, string DocPath)>();
        foreach (var metaFile in Directory.EnumerateFiles(_rootDir, "meta_*.json"))
        {
            try
            {
                var raw = File.ReadAllText(metaFile, Encoding.UTF8);
                var m = JsonSerializer.Deserialize<RecoveryManifest>(raw);
                if (m == null || string.IsNullOrWhiteSpace(m.DocumentFileName) || string.IsNullOrWhiteSpace(m.DocumentSha256))
                    continue;

                // Strict account isolation on shared machines (Option B: ownerless snapshots never auto-show for any user or guest, and are never deleted)
                if (string.IsNullOrWhiteSpace(m.UserId) ||
                    string.IsNullOrWhiteSpace(currentUserId) ||
                    !string.Equals(m.UserId, currentUserId, StringComparison.OrdinalIgnoreCase))
                    continue;

                var docPath = Path.Combine(_rootDir, m.DocumentFileName);
                if (!File.Exists(docPath)) continue;

                var actualSha = ComputeSha256(docPath);
                if (!string.Equals(actualSha, m.DocumentSha256, StringComparison.OrdinalIgnoreCase))
                    continue; // Corrupted snapshot -> skip and fall back to earlier generation

                var ts = DateTimeOffset.TryParse(m.SavedAtUtc, out var parsed) ? parsed : File.GetLastWriteTimeUtc(metaFile);
                candidates.Add((ts, m, docPath));
            }
            catch
            {
                // Corrupted JSON manifest -> skip and fall back to earlier generation
            }
        }

        var best = candidates.OrderByDescending(c => c.SavedAt).FirstOrDefault();
        return best.Manifest != null ? (best.Manifest, best.DocPath) : null;
    }

    public string CacheExamPackage(string sessionKey, string? sourcePackagePath, string? extractedBaseDir = null)
    {
        try
        {
            Directory.CreateDirectory(_rootDir);
            var safe = SafeKey(sessionKey);
            if (!string.IsNullOrWhiteSpace(sourcePackagePath) && File.Exists(sourcePackagePath))
            {
                var ext = Path.GetExtension(sourcePackagePath).ToLowerInvariant();
                if (ext is ".certilab" or ".mospractice" or ".expractice" or ".zip")
                {
                    var pkgName = $"pkg_{safe}{ext}";
                    var dst = Path.Combine(_rootDir, pkgName);
                    var tmp = dst + ".tmp";
                    using (var src = new FileStream(sourcePackagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var outFs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        src.CopyTo(outFs);
                        outFs.Flush(flushToDisk: true);
                    }
                    File.Move(tmp, dst, overwrite: true);
                    return pkgName;
                }
            }
            if (!string.IsNullOrWhiteSpace(extractedBaseDir) && Directory.Exists(extractedBaseDir)
                && File.Exists(Path.Combine(extractedBaseDir, "exam.json")))
            {
                var pkgName = $"pkg_{safe}.mospractice";
                var dst = Path.Combine(_rootDir, pkgName);
                var tmp = dst + ".tmp";
                if (File.Exists(tmp)) File.Delete(tmp);
                ZipFile.CreateFromDirectory(extractedBaseDir, tmp);
                File.Move(tmp, dst, overwrite: true);
                return pkgName;
            }
        }
        catch { }
        return "";
    }

    public SubmittedProjectSnapshot? SaveSubmittedProject(string sessionKey, string projectId, string submittedFilePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(submittedFilePath) || !File.Exists(submittedFilePath)) return null;
            Directory.CreateDirectory(_rootDir);
            var safe = SafeKey(sessionKey);
            var safeProj = SafeKey(projectId);
            var ext = Path.GetExtension(submittedFilePath);
            if (string.IsNullOrWhiteSpace(ext)) ext = ".xlsx";
            var fileName = $"sub_{safe}_{safeProj}{ext}";
            var finalPath = Path.Combine(_rootDir, fileName);
            var tmpPath = finalPath + ".tmp";
            using (var src = new FileStream(submittedFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true);
            }
            var sha = ComputeSha256(tmpPath);
            File.Move(tmpPath, finalPath, overwrite: true);
            return new SubmittedProjectSnapshot { FileName = fileName, Sha256 = sha };
        }
        catch
        {
            return null;
        }
    }

    public string? TryResolvePackagePath(RecoveryManifest m)
    {
        if (!string.IsNullOrWhiteSpace(m.PackageCacheFileName))
        {
            var cached = Path.Combine(_rootDir, m.PackageCacheFileName);
            if (File.Exists(cached)) return cached;
        }
        if (!string.IsNullOrWhiteSpace(m.ExamPath) && File.Exists(m.ExamPath))
            return m.ExamPath;
        return null;
    }

    public Dictionary<string, string> RestoreSubmittedProjects(RecoveryManifest m, string destWorkRoot)
    {
        var restored = new Dictionary<string, string>();
        if (m.SubmittedProjects == null || m.SubmittedProjects.Count == 0) return restored;
        Directory.CreateDirectory(destWorkRoot);
        foreach (var (projId, entry) in m.SubmittedProjects)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(entry.FileName)) continue;
                var src = Path.Combine(_rootDir, entry.FileName);
                if (!File.Exists(src)) continue;
                if (!string.IsNullOrWhiteSpace(entry.Sha256) &&
                    !string.Equals(ComputeSha256(src), entry.Sha256, StringComparison.OrdinalIgnoreCase))
                    continue;
                var dst = Path.Combine(destWorkRoot, $"submitted_{SafeKey(projId)}{Path.GetExtension(entry.FileName)}");
                File.Copy(src, dst, overwrite: true);
                restored[projId] = dst;
            }
            catch { }
        }
        return restored;
    }

    public void ClearSession(string sessionKey)
    {
        if (!Directory.Exists(_rootDir)) return;
        var safe = SafeKey(sessionKey);
        foreach (var pattern in new[] { $"*_{safe}_v*", $"pkg_{safe}*", $"sub_{safe}_*" })
        {
            foreach (var f in Directory.EnumerateFiles(_rootDir, pattern))
            {
                try { File.Delete(f); } catch { }
            }
        }
    }
}
