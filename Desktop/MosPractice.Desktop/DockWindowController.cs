using System.Runtime.InteropServices;
using System.Text.Json;

namespace MosPractice.Desktop;

/// <summary>
/// Manages bottom-dock geometry (float / appbar / off), emergency global hotkey,
/// height preference persistence, and safe AppBar release on exit.
/// </summary>
internal sealed class DockWindowController
{
    public const int HotkeyIdResetScreen = 0x4D50;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public static string NormalizeDockMode(string? mode) => (mode ?? "").Trim().ToLowerInvariant() switch
    {
        "appbar" => "appbar",
        "off" => "off",
        _ => "float"
    };

    public static void RegisterEmergencyHotkey(IntPtr hwnd)
    {
        try { RegisterHotKey(hwnd, HotkeyIdResetScreen, MOD_CONTROL | MOD_ALT | MOD_SHIFT, (uint)Keys.M); } catch { }
    }

    public static void EmergencyRelease(Form form, AppBarHelper appBar)
    {
        try { if (!form.IsDisposed && form.IsHandleCreated) UnregisterHotKey(form.Handle, HotkeyIdResetScreen); } catch { }
        try { appBar.Unregister(); } catch { }
    }

    public static int LoadHeightPreference(string prefsPath, int fallback, bool skipIfSimulated)
    {
        if (skipIfSimulated) return fallback;
        try
        {
            if (!File.Exists(prefsPath)) return fallback;
            using var doc = JsonDocument.Parse(File.ReadAllText(prefsPath));
            if (doc.RootElement.TryGetProperty("bottomBarHeight", out var hProp) && hProp.TryGetInt32(out int h))
                return Math.Clamp(h, 160, 300);
        }
        catch { }
        return fallback;
    }

    public static void SaveHeightPreference(string prefsPath, int expandedHeight, bool skipIfSimulated)
    {
        if (skipIfSimulated) return;
        try
        {
            File.WriteAllText(prefsPath, JsonSerializer.Serialize(new { bottomBarHeight = expandedHeight }));
        }
        catch { }
    }

    public static void ApplyPosition(
        Form form,
        AppBarHelper appBar,
        string dockMethod,
        Size? simViewport,
        int targetHeight,
        bool collapsed,
        string reason)
    {
        if (dockMethod == "off")
        {
            appBar.Unregister();
            form.Visible = false;
            return;
        }

        if (simViewport.HasValue)
        {
            var bounds = new Rectangle(0, 0, simViewport.Value.Width, simViewport.Value.Height);
            AppBarHelper.ApplySetWindowPosBottom(form, bounds, targetHeight);
        }
        else if (dockMethod == "appbar")
        {
            appBar.ApplyAppBarBottom(form, targetHeight, collapsed, reason);
        }
        else
        {
            if (appBar.IsRegistered) appBar.Unregister();
            appBar.ApplyFloatBottom(form, targetHeight, collapsed);
        }
    }
}
