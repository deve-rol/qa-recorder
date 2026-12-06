using Microsoft.Win32;
using QARecorder.Core;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace QARecorder.App;

/// <summary>
/// The few Windows calls the interface needs beyond WPF. Everything here is in screen pixels:
/// WPF's own units depend on the monitor a window happens to be on, which is exactly what
/// goes wrong with windows placed on a particular monitor.
/// </summary>
internal static unsafe class Win32
{
    public const int WmHotKey = 0x0312;
    public const int WmDisplayChange = 0x007E;

    private const int ExtendedStyle = -20;
    private const nint ClickThrough = 0x00000020;
    private const nint ToolWindow = 0x00000080;
    private const nint NoActivate = 0x08000000;

    /// <summary>A window that is a parent only for message-only windows (HWND_MESSAGE).</summary>
    public static readonly nint MessageOnlyParent = -3;

    /// <summary>Moves and sizes a window to exact screen pixels, without activating it.</summary>
    public static void Place(nint window, PixelRect rect, bool topmost)
    {
        const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;
        var after = topmost ? (HWND)(nint)(-1) : HWND.NULL;
        _ = SetWindowPos((HWND)window, after, rect.X, rect.Y, rect.Width, rect.Height, SwpNoActivate | (topmost ? 0 : SwpNoZOrder));
    }

    public static PixelRect WindowRect(nint window)
    {
        RECT rect;
        return GetWindowRect((HWND)window, &rect)
            ? new PixelRect(rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top)
            : default;
    }

    /// <summary>
    /// Makes a window a pure decoration: not in Alt+Tab, never takes the keyboard, and (if asked)
    /// lets every click through to what is underneath.
    /// </summary>
    public static void MakeOverlay(nint window, bool clickThrough)
    {
        var style = GetWindowLongPtrW((HWND)window, ExtendedStyle);
        _ = SetWindowLongPtrW((HWND)window, ExtendedStyle, style | ToolWindow | NoActivate | (clickThrough ? ClickThrough : 0));
    }

    /// <summary>
    /// Keeps a window out of screen recordings and screenshots, ours and everybody else's.
    /// Returns whether Windows agreed.
    /// </summary>
    public static bool SetExcludedFromCapture(nint window, bool excluded)
    {
        const uint WdaNone = 0x00, WdaExcludeFromCapture = 0x11;
        return SetWindowDisplayAffinity((HWND)window, excluded ? WdaExcludeFromCapture : WdaNone);
    }

    /// <summary>Whether Windows currently keeps the window out of screen capture.</summary>
    public static bool IsExcludedFromCapture(nint window)
    {
        uint affinity;
        return GetWindowDisplayAffinity((HWND)window, &affinity) && affinity == 0x11;
    }

    /// <summary>Where the mouse pointer is, in screen pixels.</summary>
    public static (int X, int Y) CursorPosition()
    {
        POINT point;
        return GetCursorPos(&point) ? (point.x, point.y) : (0, 0);
    }

    /// <summary>Ctrl+Alt+Shift+<paramref name="key"/> for the whole system. <c>false</c>: another program has it.</summary>
    public static bool RegisterHotKey(nint window, int id, char key)
    {
        const uint ModAlt = 0x0001, ModControl = 0x0002, ModShift = 0x0004, ModNoRepeat = 0x4000;
        return TerraFX.Interop.Windows.Windows.RegisterHotKey((HWND)window, id, ModAlt | ModControl | ModShift | ModNoRepeat, char.ToUpperInvariant(key));
    }

    public static void UnregisterHotKey(nint window, int id)
    {
        _ = TerraFX.Interop.Windows.Windows.UnregisterHotKey((HWND)window, id);
    }

    /// <summary>
    /// Whether this program file carries its own icon (the one Explorer and the taskbar show).
    /// The build puts it into the file as icon number 32512.
    /// </summary>
    public static bool HasOwnIcon() => LoadIconW((HINSTANCE)GetModuleHandleW(null), (char*)32512) != HICON.NULL;

    public static void DestroyIconHandle(nint icon)
    {
        _ = DestroyIcon((HICON)icon);
    }

    /// <summary>
    /// The scaling WPF assumes for a window that does not exist yet (that of the primary monitor
    /// when the program started): 1.5 for 150 %.
    /// </summary>
    public static double SystemScaling() => Math.Max(GetDpiForSystem(), 96u) / 96.0;

    /// <summary>Light or dark windows, as chosen in Windows settings.</summary>
    public static bool AppsUseLightTheme() => ReadPersonalize("AppsUseLightTheme", fallback: true);

    /// <summary>Light or dark taskbar: decides the colour of the idle tray icon.</summary>
    public static bool TaskbarIsLight() => ReadPersonalize("SystemUsesLightTheme", fallback: false);

    private static bool ReadPersonalize(string name, bool fallback)
    {
        try
        {
            return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", name, null) is int value
                ? value != 0
                : fallback;
        }
        catch (Exception)
        {
            return fallback;
        }
    }
}
