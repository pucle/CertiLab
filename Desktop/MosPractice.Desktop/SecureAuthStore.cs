using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace MosPractice.Desktop;

public sealed class SavedAuthSession
{
    public string ServerUrl { get; set; } = "";
    public string Token { get; set; } = "";
    public string UserId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Role { get; set; } = "student";
    public string StudentCode { get; set; } = "";
    public bool IsSignedIn => !string.IsNullOrWhiteSpace(Token) && !string.IsNullOrWhiteSpace(DisplayName);
}

/// <summary>
/// Encrypts and persists user auth session using Windows DPAPI (crypt32.dll CryptProtectData, CurrentUser scope).
/// Zero plaintext tokens on disk and zero external NuGet dependencies.
/// </summary>
public static class SecureAuthStore
{
    private static string AppDir => AppBrand.DataDir;
    private static string LegacyAppDir => AppBrand.LegacyMosPracticeDir;
    private static string LegacyExcelAppDir => AppBrand.LegacyExcelPracticeDir;
    private static string AuthPath => Path.Combine(AppDir, "auth.dpapi");
    private static string ServerTxtPath => Path.Combine(LegacyAppDir, "App", "lms-server.txt");
    private static readonly string[] AuthFileNames = { "auth.dpapi", "auth-session.dat", "auth.dat" };
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] Protect(byte[] plain)
    {
        var inBlob = new DATA_BLOB { cbData = plain.Length, pbData = Marshal.AllocHGlobal(plain.Length) };
        try
        {
            Marshal.Copy(plain, 0, inBlob.pbData, plain.Length);
            if (!CryptProtectData(ref inBlob, "MosPracticeAuth", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException("DPAPI CryptProtectData failed.");
            try
            {
                var res = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, res, 0, outBlob.cbData);
                return res;
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }

    private static byte[] Unprotect(byte[] cipher)
    {
        var inBlob = new DATA_BLOB { cbData = cipher.Length, pbData = Marshal.AllocHGlobal(cipher.Length) };
        try
        {
            Marshal.Copy(cipher, 0, inBlob.pbData, cipher.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException("DPAPI CryptUnprotectData failed.");
            try
            {
                var res = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, res, 0, outBlob.cbData);
                return res;
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally { Marshal.FreeHGlobal(inBlob.pbData); }
    }

    public static string ResolveDefaultServerUrl()
    {
        AppBrand.EnsureDataMigrated();
        foreach (var p in new[]
        {
            Path.Combine(AppDir, "lms-server.txt"),
            Path.Combine(AppDir, "App", "lms-server.txt"),
            Path.Combine(AppContext.BaseDirectory, "lms-server.txt"),
            ServerTxtPath,
            Path.Combine(LegacyAppDir, "lms-server.txt"),
            Path.Combine(LegacyExcelAppDir, "lms-server.txt"),
        })
        {
            try
            {
                if (File.Exists(p))
                {
                    var s = File.ReadAllText(p).Trim().TrimEnd('/');
                    if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        return s;
                }
            }
            catch { }
        }
        return "https://excelpractice.onrender.com";
    }

    public static string TryExtractUserIdFromJwt(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return "";
        try
        {
            var parts = token.Trim().Split('.');
            if (parts.Length < 2) return "";
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            int mod = payload.Length % 4;
            if (mod == 2) payload += "==";
            else if (mod == 3) payload += "=";
            else if (mod == 1) return "";

            var bytes = Convert.FromBase64String(payload);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "";

            foreach (var key in new[] { "id", "sub", "userId", "user_id" })
            {
                if (root.TryGetProperty(key, out var prop))
                {
                    if (prop.ValueKind == JsonValueKind.String)
                    {
                        var val = prop.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val)) return val;
                    }
                    else if (prop.ValueKind == JsonValueKind.Number)
                    {
                        return prop.GetRawText();
                    }
                }
            }
        }
        catch { }
        return "";
    }

    public static SavedAuthSession Load()
    {
        try
        {
            AppBrand.EnsureDataMigrated();
            if (File.Exists(AuthPath))
            {
                var plain = Unprotect(File.ReadAllBytes(AuthPath));
                var session = JsonSerializer.Deserialize<SavedAuthSession>(Encoding.UTF8.GetString(plain));
                if (session != null)
                {
                    if (string.IsNullOrWhiteSpace(session.ServerUrl))
                        session.ServerUrl = ResolveDefaultServerUrl();
                    if (string.IsNullOrWhiteSpace(session.UserId) && !string.IsNullOrWhiteSpace(session.Token))
                    {
                        var extracted = TryExtractUserIdFromJwt(session.Token);
                        if (!string.IsNullOrWhiteSpace(extracted))
                        {
                            session.UserId = extracted;
                            try { Save(session); } catch { }
                        }
                    }
                    return session;
                }
            }
        }
        catch { }
        return new SavedAuthSession { ServerUrl = ResolveDefaultServerUrl() };
    }

    public static void Save(SavedAuthSession session)
    {
        Directory.CreateDirectory(AppDir);
        var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(session));
        var tmp = $"{AuthPath}.{Environment.ProcessId}.tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var cipher = Protect(plain);
            fs.Write(cipher, 0, cipher.Length);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, AuthPath, overwrite: true);
    }

    public static void Logout()
    {
        // Record handled journal entries FIRST so even locked legacy auth files can never resurrect after unlock!
        ExamEngine.ExamLibrary.MarkMigrationItemsHandled("auth:logged_out", "file:auth.dpapi", "file:auth-session.dat", "file:auth.dat");
        foreach (var dir in new[] { AppDir, LegacyAppDir, LegacyExcelAppDir })
        {
            foreach (var name in AuthFileNames)
            {
                try
                {
                    var p = Path.Combine(dir, name);
                    if (File.Exists(p)) File.Delete(p);
                }
                catch { }
            }
        }
        ExamEngine.ExamLibrary.ClearAllLegacyAndCurrentAuthTokens();
    }

    public static async Task<SavedAuthSession> LoginAsync(
        string serverUrl,
        string usernameOrCode,
        string password,
        bool isStudentMssv,
        HttpClient? httpClientOverride = null)
    {
        var baseUrl = serverUrl.Trim().TrimEnd('/');
        var url = $"{baseUrl}/api/lms/auth/login";
        object body = isStudentMssv
            ? new { studentCode = usernameOrCode.Trim() }
            : new { username = usernameOrCode.Trim(), password };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        var client = httpClientOverride ?? Http;
        using var resp = await client.SendAsync(req);
        var raw = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Đăng nhập thất bại ({(int)resp.StatusCode}): {ExtractError(raw)}");

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var u = root.GetProperty("user");
        var tok = root.GetProperty("token").GetString() ?? "";
        var uid = u.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(uid))
            uid = TryExtractUserIdFromJwt(tok);
        var session = new SavedAuthSession
        {
            ServerUrl = baseUrl,
            Token = tok,
            UserId = uid,
            DisplayName = u.TryGetProperty("displayName", out var dnp) ? dnp.GetString() ?? usernameOrCode : usernameOrCode,
            Role = u.TryGetProperty("role", out var rp) ? rp.GetString() ?? "student" : "student",
            StudentCode = u.TryGetProperty("studentCode", out var scp) ? scp.GetString() ?? "" : "",
        };
        Save(session);
        return session;
    }

    public static async Task<JsonDocument> GetAuthedJsonAsync(SavedAuthSession session, string path)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{session.ServerUrl.TrimEnd('/')}{path}");
        if (!string.IsNullOrWhiteSpace(session.Token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        using var resp = await Http.SendAsync(req);
        var raw = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Lỗi tải dữ liệu ({(int)resp.StatusCode}): {ExtractError(raw)}");
        return JsonDocument.Parse(raw);
    }

    public static async Task<string> DownloadAuthedPackageAsync(SavedAuthSession session, string path, string destFile)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{session.ServerUrl.TrimEnd('/')}{path}");
        if (!string.IsNullOrWhiteSpace(session.Token))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        using var resp = await Http.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Không thể tải gói bài ({(int)resp.StatusCode}).");
        Directory.CreateDirectory(Path.GetDirectoryName(destFile)!);
        await using var fs = File.Create(destFile);
        await resp.Content.CopyToAsync(fs);
        return destFile;
    }

    public static async Task<ExamEngine.ApiResponse> SyncResultDetailedAsync(
        SavedAuthSession session,
        string attemptId,
        object payload,
        string examTitle = "",
        int score1000 = 0,
        ExamEngine.ApiClient? clientOverride = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(attemptId))
            return new ExamEngine.ApiResponse(false, 0, "", "Thiếu mã lượt làm bài (attemptId).");

        var baseUrl = ExamEngine.ApiClient.NormalizeBase(
            string.IsNullOrWhiteSpace(session?.ServerUrl) ? ResolveDefaultServerUrl() : session.ServerUrl);
        var path = $"/api/sessions/{Uri.EscapeDataString(attemptId)}/sync-result";

        var resolvedUserId = session?.UserId ?? "";
        if (string.IsNullOrWhiteSpace(resolvedUserId) && !string.IsNullOrWhiteSpace(session?.Token))
        {
            resolvedUserId = TryExtractUserIdFromJwt(session.Token);
            if (!string.IsNullOrWhiteSpace(resolvedUserId) && session != null)
            {
                session.UserId = resolvedUserId;
                try { Save(session); } catch { }
            }
        }

        // If UserId or auth session is unrecoverable, NEVER drop student submission:
        // durably queue as unclaimed sync-result so after re-login Trang chủ surfaces it and verifies exact ownership with server!
        if (session == null || !session.IsSignedIn || string.IsNullOrWhiteSpace(resolvedUserId))
        {
            var reloginIdemKey = $"sync:relogin:{attemptId}";
            var jsonBody = JsonSerializer.Serialize(payload);
            const string reloginMsg = "Cần đăng nhập lại để xác minh chủ tài khoản và đồng bộ điểm lên LMS.";
            ExamEngine.ApiClient.EnqueuePendingPost(
                baseUrl,
                path,
                jsonBody,
                reloginIdemKey,
                userId: "",
                attemptId: attemptId,
                examTitle: examTitle,
                score1000: score1000,
                lastError: reloginMsg,
                initialStatus: "needs_relogin");
            return new ExamEngine.ApiResponse(
                false,
                401,
                "",
                reloginMsg,
                reloginIdemKey,
                QueuedOffline: ExamEngine.ApiClient.IsDurablyQueued(reloginIdemKey));
        }

        var idemKey = $"sync:{resolvedUserId}:{attemptId}";
        var client = clientOverride ?? ExamEngine.ApiClient.Shared;
        return await client.PostJsonAsync(
            baseUrl,
            path,
            payload,
            bearerToken: session.Token,
            idempotencyKey: idemKey,
            queueOnFailure: true,
            ct: ct,
            userId: resolvedUserId,
            attemptId: attemptId,
            examTitle: examTitle,
            score1000: score1000).ConfigureAwait(false);
    }

    public static async Task<bool> SyncResultAsync(SavedAuthSession session, string attemptId, object payload)
    {
        var resp = await SyncResultDetailedAsync(session, attemptId, payload).ConfigureAwait(false);
        return resp.Ok;
    }

    private static string ExtractError(string raw)
    {
        try
        {
            using var d = JsonDocument.Parse(raw);
            if (d.RootElement.TryGetProperty("detail", out var det)) return det.ToString();
        }
        catch { }
        return raw.Length > 140 ? raw[..140] : raw;
    }
}
