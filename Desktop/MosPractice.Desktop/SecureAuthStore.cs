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

    public static async Task<SavedAuthSession> LoginAsync(string serverUrl, string usernameOrCode, string password, bool isStudentMssv)
    {
        var baseUrl = serverUrl.Trim().TrimEnd('/');
        var url = isStudentMssv ? $"{baseUrl}/api/lms/auth/student-login" : $"{baseUrl}/api/lms/auth/login";
        object body = isStudentMssv
            ? new { studentCode = usernameOrCode.Trim() }
            : new { username = usernameOrCode.Trim(), password };

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        using var resp = await Http.SendAsync(req);
        var raw = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Đăng nhập thất bại ({(int)resp.StatusCode}): {ExtractError(raw)}");

        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var u = root.GetProperty("user");
        var session = new SavedAuthSession
        {
            ServerUrl = baseUrl,
            Token = root.GetProperty("token").GetString() ?? "",
            UserId = u.TryGetProperty("id", out var idp) ? idp.GetString() ?? "" : "",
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
        int score1000 = 0)
    {
        if (!session.IsSignedIn || string.IsNullOrWhiteSpace(session.UserId) || string.IsNullOrWhiteSpace(attemptId))
            return new ExamEngine.ApiResponse(false, 0, "", "Chưa đăng nhập hợp lệ hoặc thiếu mã lượt làm.");
        var path = $"/api/sessions/{Uri.EscapeDataString(attemptId)}/sync-result";
        var idemKey = $"sync:{session.UserId}:{attemptId}";
        return await ExamEngine.ApiClient.Shared.PostJsonAsync(
            session.ServerUrl,
            path,
            payload,
            bearerToken: session.Token,
            idempotencyKey: idemKey,
            queueOnFailure: true,
            userId: session.UserId,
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
