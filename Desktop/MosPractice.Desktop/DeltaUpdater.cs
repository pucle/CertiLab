using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MosPractice.Desktop;

public sealed record DeltaFileEntry(string Path, string Sha256, long Size, string Kind, string Url);

public sealed record DeltaManifest(
    string Version,
    string MinDeltaVersion,
    bool RequiresFullInstaller,
    string FullInstallerUrl,
    string FullInstallerSha256,
    long FullInstallerSize,
    string PatchArchiveUrl,
    string PatchArchiveSha256,
    long PatchArchiveSize,
    DeltaFileEntry[] Files,
    string[] RemovedFiles);

/// <summary>
/// Hybrid Delta Updater:
/// - Fast path: downloads ONLY changed files (when per-file URLs are provided) or extracts ONLY changed files from CertiLab-AppPatch.zip.
/// - Safe path: stages + SHA-256 verifies all files in %LOCALAPPDATA%\CertiLab\update-staging\<ver>\ before touching the running app.
/// - Atomic swap + Auto-rollback: runs external update-helper.ps1 outside AppDir, backs up overwritten files, handles Excel .xll lock via pending-xll\.
/// - Fallback: returns false on any ineligibility or error so caller falls back seamlessly to CertiLab-Setup.exe /VERYSILENT.
/// </summary>
public static class DeltaUpdater
{
    private const double MaxDeltaSizeRatio = 0.60;
    private static readonly HttpClient MetaHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static string StagingRoot => Path.Combine(AppBrand.DataDir, "update-staging");
    public static string BackupRoot => Path.Combine(AppBrand.DataDir, "update-backup");
    public static string PendingXllDir => Path.Combine(AppBrand.DataDir, "pending-xll");
    public static string UpdateStatePath => Path.Combine(AppBrand.DataDir, "update-state.json");
    public static string SwapHelperPath => Path.Combine(AppBrand.DataDir, "update-helper.ps1");

    public static void TryApplyPendingXllOnStartup()
    {
        try
        {
            if (!Directory.Exists(PendingXllDir)) return;
            var pendingFiles = Directory.GetFiles(PendingXllDir, "*", SearchOption.AllDirectories);
            if (pendingFiles.Length == 0)
            {
                if (File.Exists(UpdateService.PendingExcelRestartFlagPath))
                    File.Delete(UpdateService.PendingExcelRestartFlagPath);
                return;
            }
            if (Process.GetProcessesByName("EXCEL").Length > 0)
                return;

            var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var src in pendingFiles)
            {
                var rel = Path.GetRelativePath(PendingXllDir, src);
                var dst = Path.Combine(installDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(src, dst, overwrite: true);
                File.Delete(src);
                UpdateService.LogUpdate($"Applied pending Excel add-in file: {rel}");
            }
            if (File.Exists(UpdateService.PendingExcelRestartFlagPath))
                File.Delete(UpdateService.PendingExcelRestartFlagPath);
        }
        catch (Exception ex)
        {
            UpdateService.LogUpdate($"TryApplyPendingXllOnStartup warning: {ex.Message}");
        }
    }

    public static void MarkUpdateVerified(string version)
    {
        try
        {
            var payload = new
            {
                status = "verified",
                version,
                verifiedAtUtc = DateTime.UtcNow.ToString("O")
            };
            File.WriteAllText(UpdateStatePath, JsonSerializer.Serialize(payload));
        }
        catch { }
    }

    /// <summary>
    /// Attempts fast delta update. Returns true if helper was launched and caller should exit.
    /// Returns false to fall back to full installer (CertiLab-Setup.exe /VERYSILENT).
    /// </summary>
    public static async Task<bool> TryStartDeltaUpdateAsync(
        UpdateManifestInfo info,
        IProgress<string>? status = null,
        CancellationToken ct = default)
    {
        var manifestUrl = info.DeltaManifestUrl;
        if (string.IsNullOrWhiteSpace(manifestUrl))
            return false;

        var installDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!CanWriteToDirectory(installDir))
        {
            UpdateService.LogUpdate($"Delta skipped: install directory not writable ({installDir})");
            return false;
        }

        try
        {
            status?.Report("Đang kiểm tra gói cập nhật nhanh...");
            var delta = await FetchManifestAsync(manifestUrl, info.LatestVersion, ct);
            if (delta == null)
            {
                UpdateService.LogUpdate("Delta skipped: update-files.json unavailable or invalid.");
                return false;
            }
            if (delta.RequiresFullInstaller)
            {
                UpdateService.LogUpdate($"Delta skipped: requiresFullInstaller=true for v{delta.Version}");
                return false;
            }
            if (!string.IsNullOrWhiteSpace(delta.MinDeltaVersion) &&
                UpdateService.ParseVersion4(UpdateService.CurrentVersion) < UpdateService.ParseVersion4(delta.MinDeltaVersion))
            {
                UpdateService.LogUpdate($"Delta skipped: current v{UpdateService.CurrentVersion} < minDeltaVersion v{delta.MinDeltaVersion}");
                return false;
            }
            if (delta.Files.Length == 0)
            {
                UpdateService.LogUpdate("Delta skipped: manifest has no file entries.");
                return false;
            }

            // Compute diff against local installed files
            var changed = new List<DeltaFileEntry>();
            foreach (var f in delta.Files)
            {
                var safeRel = NormalizeRelPath(f.Path);
                if (safeRel == null) continue;
                var localPath = Path.Combine(installDir, safeRel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(localPath))
                {
                    changed.Add(f with { Path = safeRel });
                    continue;
                }
                var localSha = await ComputeSha256Async(localPath, ct);
                if (!localSha.Equals(f.Sha256, StringComparison.OrdinalIgnoreCase))
                    changed.Add(f with { Path = safeRel });
            }

            var removed = delta.RemovedFiles
                .Select(NormalizeRelPath)
                .Where(p => p != null && File.Exists(Path.Combine(installDir, p!.Replace('/', Path.DirectorySeparatorChar))))
                .Cast<string>()
                .ToArray();

            if (changed.Count == 0 && removed.Length == 0)
            {
                UpdateService.LogUpdate($"Delta: all {delta.Files.Length} files already match v{delta.Version}.");
                return false;
            }

            var changedBytes = changed.Sum(f => Math.Max(0, f.Size));
            var fullSize = delta.FullInstallerSize > 0 ? delta.FullInstallerSize : info.Size;
            var allHaveDirectUrls = changed.Count > 0 && changed.All(f => !string.IsNullOrWhiteSpace(f.Url));

            if (allHaveDirectUrls && fullSize > 0 && changedBytes > fullSize * MaxDeltaSizeRatio)
            {
                UpdateService.LogUpdate($"Delta skipped: changed size ({changedBytes}) > {MaxDeltaSizeRatio:P0} of full installer ({fullSize}).");
                return false;
            }

            var stageDir = Path.Combine(StagingRoot, delta.Version);
            if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true);
            Directory.CreateDirectory(stageDir);

            try
            {
                if (allHaveDirectUrls)
                {
                    // True per-file delta download
                    long doneBytes = 0;
                    for (int i = 0; i < changed.Count; i++)
                    {
                        var f = changed[i];
                        var pct = changedBytes > 0 ? (int)Math.Min(100, doneBytes * 100 / changedBytes) : (i * 100 / changed.Count);
                        status?.Report($"Đang tải cập nhật nhanh {pct}% ({i + 1}/{changed.Count})...");
                        var target = Path.Combine(stageDir, f.Path.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                        await DownloadFileVerifiedAsync(f.Url, target, f.Sha256, ct);
                        doneBytes += Math.Max(0, f.Size);
                    }
                }
                else
                {
                    var patchUrl = !string.IsNullOrWhiteSpace(delta.PatchArchiveUrl)
                        ? delta.PatchArchiveUrl
                        : info.PatchArchiveUrl;
                    if (string.IsNullOrWhiteSpace(patchUrl))
                    {
                        UpdateService.LogUpdate("Delta skipped: no per-file URLs and no patchArchiveUrl.");
                        return false;
                    }
                    var patchSha = !string.IsNullOrWhiteSpace(delta.PatchArchiveSha256)
                        ? delta.PatchArchiveSha256
                        : info.PatchArchiveSha256;

                    status?.Report("Đang tải gói vá nhanh...");
                    var tmpZip = Path.Combine(StagingRoot, $"CertiLab-AppPatch-v{delta.Version}.zip");
                    try
                    {
                        await DownloadFileVerifiedAsync(patchUrl, tmpZip, patchSha, ct);
                        status?.Report($"Đang kiểm tra {changed.Count} tệp thay đổi...");
                        var wanted = changed.ToDictionary(x => x.Path, x => x, StringComparer.OrdinalIgnoreCase);
                        using var zip = ZipFile.OpenRead(tmpZip);
                        foreach (var entry in zip.Entries)
                        {
                            var norm = NormalizeRelPath(entry.FullName);
                            if (norm == null || !wanted.TryGetValue(norm, out var meta)) continue;
                            var target = Path.Combine(stageDir, norm.Replace('/', Path.DirectorySeparatorChar));
                            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                            entry.ExtractToFile(target, overwrite: true);
                            var actualSha = await ComputeSha256Async(target, ct);
                            if (!actualSha.Equals(meta.Sha256, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException($"SHA-256 mismatch in patch for {norm}");
                        }
                        foreach (var req in changed)
                        {
                            var staged = Path.Combine(stageDir, req.Path.Replace('/', Path.DirectorySeparatorChar));
                            if (!File.Exists(staged))
                                throw new FileNotFoundException($"Patch archive missing required file: {req.Path}");
                        }
                    }
                    finally
                    {
                        try { if (File.Exists(tmpZip)) File.Delete(tmpZip); } catch { }
                    }
                }

                // Write swap plan & external helper script outside AppDir
                var backupDir = Path.Combine(BackupRoot, UpdateService.CurrentVersion);
                var planPath = Path.Combine(stageDir, "_swap-plan.json");
                var exeName = Path.GetFileName(Environment.ProcessPath ?? "MosPractice.Desktop.exe");
                var plan = new
                {
                    parentPid = Environment.ProcessId,
                    installDir,
                    stageDir,
                    backupDir,
                    pendingXllDir = PendingXllDir,
                    pendingXllFlag = UpdateService.PendingExcelRestartFlagPath,
                    statePath = UpdateStatePath,
                    logPath = UpdateService.UpdateLogPath,
                    exeName,
                    targetVersion = delta.Version,
                    previousVersion = UpdateService.CurrentVersion,
                    files = changed.Select(f => new { path = f.Path, kind = f.Kind }).ToArray(),
                    removedFiles = removed
                };
                File.WriteAllText(planPath, JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
                File.WriteAllText(SwapHelperPath, BuildSwapHelperScript(), Encoding.UTF8);

                status?.Report($"Đang áp dụng v{delta.Version}...");
                UpdateService.LogUpdate($"Launching delta swap helper: {changed.Count} changed ({changedBytes} bytes), {removed.Length} removed, target=v{delta.Version}");

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{SwapHelperPath}\" -PlanPath \"{planPath}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                Process.Start(psi);
                return true;
            }
            catch
            {
                try { if (Directory.Exists(stageDir)) Directory.Delete(stageDir, recursive: true); } catch { }
                throw;
            }
        }
        catch (Exception ex)
        {
            UpdateService.LogUpdate($"Delta update failed (will fall back to full installer): {ex.Message}");
            return false;
        }
    }

    private static async Task<DeltaManifest?> FetchManifestAsync(string url, string targetVersion, CancellationToken ct)
    {
        var cacheBusted = url.Contains('?') ? $"{url}&v={Uri.EscapeDataString(targetVersion)}" : $"{url}?v={Uri.EscapeDataString(targetVersion)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, cacheBusted);
        req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var resp = await MetaHttp.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var files = new List<DeltaFileEntry>();
        if (r.TryGetProperty("files", out var fp) && fp.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in fp.EnumerateArray())
            {
                var p = el.TryGetProperty("path", out var pp) ? pp.GetString() ?? "" : "";
                var s = el.TryGetProperty("sha256", out var sp) ? sp.GetString() ?? "" : "";
                var sz = el.TryGetProperty("size", out var szp) && szp.TryGetInt64(out var l) ? l : 0;
                var k = el.TryGetProperty("kind", out var kp) ? kp.GetString() ?? "core" : "core";
                var u = el.TryGetProperty("url", out var up) ? up.GetString() ?? "" : "";
                if (!string.IsNullOrWhiteSpace(p) && !string.IsNullOrWhiteSpace(s))
                    files.Add(new DeltaFileEntry(p, s, sz, k, u));
            }
        }
        var removed = r.TryGetProperty("removedFiles", out var rp) && rp.ValueKind == JsonValueKind.Array
            ? rp.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray()
            : Array.Empty<string>();
        return new DeltaManifest(
            Version: r.TryGetProperty("version", out var vp) ? vp.GetString() ?? targetVersion : targetVersion,
            MinDeltaVersion: r.TryGetProperty("minDeltaVersion", out var mv) ? mv.GetString() ?? "" : "",
            RequiresFullInstaller: r.TryGetProperty("requiresFullInstaller", out var rf) && rf.ValueKind == JsonValueKind.True,
            FullInstallerUrl: r.TryGetProperty("fullInstallerUrl", out var fiu) ? fiu.GetString() ?? "" : "",
            FullInstallerSha256: r.TryGetProperty("fullInstallerSha256", out var fis) ? fis.GetString() ?? "" : "",
            FullInstallerSize: r.TryGetProperty("fullInstallerSize", out var fiz) && fiz.TryGetInt64(out var fl) ? fl : 0,
            PatchArchiveUrl: r.TryGetProperty("patchArchiveUrl", out var pau) ? pau.GetString() ?? "" : "",
            PatchArchiveSha256: r.TryGetProperty("patchArchiveSha256", out var pas) ? pas.GetString() ?? "" : "",
            PatchArchiveSize: r.TryGetProperty("patchArchiveSize", out var paz) && paz.TryGetInt64(out var pl) ? pl : 0,
            Files: files.ToArray(),
            RemovedFiles: removed);
    }

    private static async Task DownloadFileVerifiedAsync(string url, string destPath, string expectedSha256, CancellationToken ct)
    {
        using var dl = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        using var resp = await dl.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        await using (var src = await resp.Content.ReadAsStreamAsync(ct))
        await using (var dst = File.Create(destPath))
        {
            await src.CopyToAsync(dst, ct);
        }
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var actual = await ComputeSha256Async(destPath, ct);
            if (!actual.Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(destPath); } catch { }
                throw new InvalidDataException($"SHA-256 mismatch for {Path.GetFileName(destPath)} (expected={expectedSha256}, actual={actual})");
            }
        }
    }

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = File.OpenRead(filePath);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
    }

    private static string? NormalizeRelPath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Replace('\\', '/').Trim().TrimStart('/');
        if (s.Length == 0 || s.Contains("..") || Path.IsPathRooted(s)) return null;
        return s;
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            var probe = Path.Combine(dir, $".write-test-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildSwapHelperScript() => """
param([Parameter(Mandatory=$true)][string]$PlanPath)
$ErrorActionPreference = 'Stop'
$plan = Get-Content $PlanPath -Raw -Encoding UTF8 | ConvertFrom-Json
function Write-Log([string]$msg) {
  try {
    $dir = Split-Path -Parent $plan.logPath
    if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $line = "[{0}] [DELTA-HELPER] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff'), $msg
    Add-Content -Path $plan.logPath -Value $line -Encoding UTF8
  } catch {}
}

Write-Log "Waiting for parent PID $($plan.parentPid)..."
for ($i = 0; $i -lt 60; $i++) {
  if (-not (Get-Process -Id $plan.parentPid -ErrorAction SilentlyContinue)) { break }
  Start-Sleep -Milliseconds 250
}

$backedUp = @()
try {
  if (Test-Path $plan.backupDir) { Remove-Item $plan.backupDir -Recurse -Force }
  New-Item -ItemType Directory -Force -Path $plan.backupDir | Out-Null
  $excelRunning = [bool](Get-Process -Name 'EXCEL' -ErrorAction SilentlyContinue)

  foreach ($item in $plan.files) {
    $rel = $item.path -replace '/', '\'
    $src = Join-Path $plan.stageDir $rel
    $dst = Join-Path $plan.installDir $rel
    if (-not (Test-Path $src)) { throw "Missing staged file: $rel" }

    if ($excelRunning -and $item.kind -eq 'excel_addin') {
      $pend = Join-Path $plan.pendingXllDir $rel
      New-Item -ItemType Directory -Force -Path (Split-Path -Parent $pend) | Out-Null
      Copy-Item -Path $src -Destination $pend -Force
      Set-Content -Path $plan.pendingXllFlag -Value $plan.targetVersion -Encoding UTF8
      Write-Log "Staged locked Excel add-in for next restart: $rel"
      continue
    }

    if (Test-Path $dst) {
      $bak = Join-Path $plan.backupDir $rel
      New-Item -ItemType Directory -Force -Path (Split-Path -Parent $bak) | Out-Null
      Copy-Item -Path $dst -Destination $bak -Force
      $backedUp += $rel
    }
    New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
    Copy-Item -Path $src -Destination $dst -Force
  }

  foreach ($rm in $plan.removedFiles) {
    $rel = $rm -replace '/', '\'
    $dst = Join-Path $plan.installDir $rel
    if (Test-Path $dst) {
      $bak = Join-Path $plan.backupDir $rel
      New-Item -ItemType Directory -Force -Path (Split-Path -Parent $bak) | Out-Null
      Copy-Item -Path $dst -Destination $bak -Force
      $backedUp += $rel
      Remove-Item -Path $dst -Force
      Write-Log "Removed obsolete file: $rel"
    }
  }

  @{ status = 'pending_verify'; version = $plan.targetVersion; previousVersion = $plan.previousVersion; updatedAtUtc = (Get-Date).ToUniversalTime().ToString('o') } |
    ConvertTo-Json | Set-Content -Path $plan.statePath -Encoding UTF8
  Write-Log "Swap complete for v$($plan.targetVersion). Relaunching app..."
} catch {
  Write-Log "SWAP FAILED: $($_.Exception.Message). Rolling back $($backedUp.Count) files..."
  foreach ($rel in $backedUp) {
    try {
      $bak = Join-Path $plan.backupDir $rel
      $dst = Join-Path $plan.installDir $rel
      if (Test-Path $bak) {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
        Copy-Item -Path $bak -Destination $dst -Force
      }
    } catch {}
  }
  Write-Log "Rollback finished."
} finally {
  try { Remove-Item $plan.stageDir -Recurse -Force -ErrorAction SilentlyContinue } catch {}
  $exePath = Join-Path $plan.installDir $plan.exeName
  if (Test-Path $exePath) {
    Start-Process -FilePath $exePath -ArgumentList "--home --post-update-verify $($plan.targetVersion)"
  }
}
""";
}
