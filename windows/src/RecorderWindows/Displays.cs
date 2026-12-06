using System.Runtime.InteropServices;
using QARecorder.Core;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace QARecorder.Win;

public static unsafe class Displays
{
    /// <summary>ERROR_SUCCESS: what the display configuration calls return when all went well.</summary>
    private const int Success = 0;

    /// <summary>
    /// Makes Windows report real pixels for every monitor. Without it a 150 % monitor looks
    /// smaller than it is and the recorded area would be off. Call once at startup; an
    /// application manifest that already says so wins, and that is fine.
    /// </summary>
    public static void EnablePerMonitorDpiAwareness()
    {
        _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }

    /// <summary>Connected monitors, the primary one first, then left to right.</summary>
    public static IReadOnlyList<DisplayInfo> All()
    {
        var handles = new List<nint>();
        var pin = GCHandle.Alloc(handles);
        try
        {
            EnumDisplayMonitors(HDC.NULL, null, &Collect, (LPARAM)GCHandle.ToIntPtr(pin));
        }
        finally
        {
            pin.Free();
        }

        var names = FriendlyNames();
        var displays = new List<DisplayInfo>();
        foreach (var handle in handles)
        {
            MONITORINFOEXW info = default;
            info.Base.cbSize = (uint)sizeof(MONITORINFOEXW);
            if (!GetMonitorInfoW((HMONITOR)handle, (MONITORINFO*)&info)) continue;
            var device = new string((char*)&info.szDevice);
            var bounds = info.Base.rcMonitor;

            uint dpiX = 96, dpiY = 96;
            if (GetDpiForMonitor((HMONITOR)handle, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, &dpiX, &dpiY).FAILED || dpiX == 0) dpiX = 96;

            names.TryGetValue(device, out var known);
            displays.Add(new DisplayInfo(
                Id: string.IsNullOrEmpty(known.Path) ? device : known.Path,
                Name: known.Name ?? "",
                Handle: handle,
                X: bounds.left, Y: bounds.top, Width: bounds.right - bounds.left, Height: bounds.bottom - bounds.top,
                Scaling: dpiX / 96.0,
                IsPrimary: (info.Base.dwFlags & MONITORINFOF_PRIMARY) != 0));
        }

        displays.Sort((a, b) => a.IsPrimary != b.IsPrimary ? (a.IsPrimary ? -1 : 1) : a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        for (var i = 0; i < displays.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(displays[i].Name)) displays[i] = displays[i] with { Name = $"Экран {i + 1}" };
        }
        return displays;
    }

    public static DisplayInfo? Primary() => All().FirstOrDefault();

    public static DisplayInfo? Find(string id) =>
        All().FirstOrDefault(display => string.Equals(display.Id, id, StringComparison.OrdinalIgnoreCase));

    [UnmanagedCallersOnly]
    private static BOOL Collect(HMONITOR monitor, HDC context, RECT* bounds, LPARAM data)
    {
        if (GCHandle.FromIntPtr(data).Target is List<nint> handles) handles.Add(monitor);
        return BOOL.TRUE;
    }

    /// <summary>
    /// Names and stable device paths by the short system name («\\.\DISPLAY1»). Monitors without
    /// a name of their own (most laptop panels) are simply absent or come with an empty name.
    /// </summary>
    private static Dictionary<string, (string? Name, string? Path)> FriendlyNames()
    {
        var names = new Dictionary<string, (string?, string?)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            uint pathCount = 0, modeCount = 0;
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &pathCount, &modeCount) != Success || pathCount == 0)
            {
                return names;
            }
            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[Math.Max(modeCount, 1)];
            fixed (DISPLAYCONFIG_PATH_INFO* pathArray = paths)
            fixed (DISPLAYCONFIG_MODE_INFO* modeArray = modes)
            {
                if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &pathCount, pathArray, &modeCount, modeArray, null) != Success)
                {
                    return names;
                }
            }
            for (var i = 0; i < pathCount; i++)
            {
                DISPLAYCONFIG_SOURCE_DEVICE_NAME source = default;
                source.header.type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                source.header.size = (uint)sizeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME);
                source.header.adapterId = paths[i].sourceInfo.adapterId;
                source.header.id = paths[i].sourceInfo.id;
                if (DisplayConfigGetDeviceInfo(&source.header) != Success) continue;

                DISPLAYCONFIG_TARGET_DEVICE_NAME target = default;
                target.header.type = DISPLAYCONFIG_DEVICE_INFO_TYPE.DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                target.header.size = (uint)sizeof(DISPLAYCONFIG_TARGET_DEVICE_NAME);
                target.header.adapterId = paths[i].targetInfo.adapterId;
                target.header.id = paths[i].targetInfo.id;
                if (DisplayConfigGetDeviceInfo(&target.header) != Success) continue;

                var device = new string((char*)&source.viewGdiDeviceName);
                var name = new string((char*)&target.monitorFriendlyDeviceName).Trim();
                var path = new string((char*)&target.monitorDevicePath);
                // With mirrored monitors one desktop area has several of them: the first one names it.
                names.TryAdd(device, (name.Length == 0 ? null : name, path.Length == 0 ? null : path));
            }
        }
        catch (Exception)
        {
            // Names are a nicety: without them monitors are numbered.
        }
        return names;
    }
}
