using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MosPractice.Desktop;

/// <summary>Minimal contract between DockWebViewBridge and its host Form.</summary>
internal interface IDockBridgeHost
{
    bool IsDisposed { get; }
    object BuildDockStatePayload();
    void SetLegacyWinFormsChromeVisible(bool visible);
    void OnDockBridgeAction(string action, JsonElement payload);
}

/// <summary>
/// Owns the embedded WebView2 instance for ui/exam-bar.html:
/// initialization, bidirectional postMessage dispatch, state pushing, and safe disposal.
/// All calls run on the WinForms STA UI thread.
/// </summary>
internal sealed class DockWebViewBridge : IDisposable
{
    private readonly IDockBridgeHost _host;
    private readonly System.Windows.Forms.Timer _syncTimer = new() { Interval = 350 };
    private WebView2? _web;

    public bool IsActive => _web != null;
    public bool IsReady { get; private set; }

    public DockWebViewBridge(IDockBridgeHost host)
    {
        _host = host;
        _syncTimer.Tick += (_, _) => PushState();
    }

    public async Task InitAsync(Control container)
    {
        try
        {
            var html = AppBrand.LoadUiHtml("exam-bar.html");
            var web = new WebView2 { Dock = DockStyle.Fill };
            container.Controls.Add(web);
            web.BringToFront();
            _web = web;
            _host.SetLegacyWinFormsChromeVisible(false);

            var userDataDir = Path.Combine(AppBrand.DataDir, "WebView2CacheDock");
            Directory.CreateDirectory(userDataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await web.EnsureCoreWebView2Async(env);
            web.CoreWebView2.Settings.AreDevToolsEnabled = false;
            web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
            web.CoreWebView2.WebMessageReceived += OnWebMessage;
            web.CoreWebView2.NavigateToString(html);
        }
        catch
        {
            DisposeWeb(container);
            _host.SetLegacyWinFormsChromeVisible(true);
        }
    }

    private void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.TryGetWebMessageAsString());
            var r = doc.RootElement;
            var act = r.TryGetProperty("action", out var a) ? (a.GetString() ?? "") : "";
            if (act == "ready")
            {
                IsReady = true;
                _syncTimer.Start();
                PushState();
                return;
            }
            _host.OnDockBridgeAction(act, r);
        }
        catch { }
    }

    public void PushState()
    {
        if (!IsReady || _web?.CoreWebView2 == null || _host.IsDisposed) return;
        try
        {
            var payload = _host.BuildDockStatePayload();
            var json = JsonSerializer.Serialize(payload);
            _web.CoreWebView2.ExecuteScriptAsync($"window.certilabExamBar && window.certilabExamBar({json});");
        }
        catch { }
    }

    public void StopSync() => _syncTimer.Stop();

    internal Task<string> ExecuteScriptForTestAsync(string js) =>
        _web?.CoreWebView2 != null ? _web.CoreWebView2.ExecuteScriptAsync(js) : Task.FromResult("");

    internal async Task CapturePreviewForTestAsync(string outputPath)
    {
        if (_web?.CoreWebView2 == null) return;
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await using var fs = File.Create(outputPath);
        await _web.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, fs);
    }

    private void DisposeWeb(Control? container)
    {
        try
        {
            if (_web != null)
            {
                container?.Controls.Remove(_web);
                _web.Dispose();
                _web = null;
            }
        }
        catch { }
        IsReady = false;
    }

    public void Dispose()
    {
        _syncTimer.Stop();
        _syncTimer.Dispose();
        DisposeWeb(_web?.Parent);
    }
}
