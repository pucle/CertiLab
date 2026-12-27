using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MosPractice.Desktop;

public sealed class RecoveryManifest
{
    public string SessionKey { get; set; } = "";
    public string UserId { get; set; } = "";
    public string AttemptId { get; set; } = "";
    public string ExamId { get; set; } = "";
    public string ExamTitle { get; set; } = "";
    public string ExamPath { get; set; } = "";
    public string AppKind { get; set; } = "excel";
    public string Mode { get; set; } = "training";
    public string ProjectId { get; set; } = "";
    public int ProjectIndex { get; set; }
    public int ActiveTab { get; set; } = 1;
    public int ElapsedSeconds { get; set; }
    public int RemainingSeconds { get; set; }
    public string[] FlaggedTasks { get; set; } = Array.Empty<string>();
    public string[] DoneTasks { get; set; } = Array.Empty<string>();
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
    private readonly string _rootDir;
    private int _nextSlot;
    private bool _inProgress;

    public AutoSnapshotManager(string? rootDirOverride = null)
    {
        _rootDir = string.IsNullOrWhiteSpace(rootDirOverride)
            ? Path.Combine(AppBrand.DataDir, "Recovery")
            : rootDirOverride!;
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
            File.WriteAllText(metaTmp, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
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

                // Strict account isolation on shared machines
                if (!string.IsNullOrWhiteSpace(m.UserId))
                {
                    if (string.IsNullOrWhiteSpace(currentUserId) ||
                        !string.Equals(m.UserId, currentUserId, StringComparison.OrdinalIgnoreCase))
                        continue;
                }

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

    public void ClearSession(string sessionKey)
    {
        if (!Directory.Exists(_rootDir)) return;
        var safe = SafeKey(sessionKey);
        foreach (var f in Directory.EnumerateFiles(_rootDir, $"*_{safe}_v*"))
        {
            try { File.Delete(f); } catch { }
        }
    }
}
