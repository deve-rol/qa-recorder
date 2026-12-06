using System.Runtime.InteropServices;
using System.Windows.Interop;
using QARecorder.Core;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace QARecorder.App;

/// <summary>
/// Listens to what Windows says about the session and the power: the screen was locked, the
/// computer goes to sleep, the display was switched off, another user took the screen. Windows
/// delivers all of that as messages to a window; this one is never shown and exists only to
/// receive them, whatever happens to the main window.
/// </summary>
internal sealed unsafe class SystemWatcher : IDisposable
{
    private readonly HwndSource source;
    private nint displayNotification;

    public SystemWatcher()
    {
        // A real top-level window, only without WS_VISIBLE: message-only windows are not told about power.
        const int Popup = unchecked((int)0x80000000), ToolWindow = 0x00000080;
        source = new HwndSource(new HwndSourceParameters("QA Recorder system events")
        {
            WindowStyle = Popup, ExtendedWindowStyle = ToolWindow, Width = 0, Height = 0,
        });
        source.AddHook(Hook);
    }

    /// <summary>A reason to hold the recording appeared or went away.</summary>
    public event Action<SystemSignal>? Signal;

    /// <summary>Whether Windows agreed to report locking and user switching.</summary>
    public bool FollowsSession { get; private set; }

    /// <summary>Whether Windows agreed to report the display going off and on.</summary>
    public bool FollowsDisplay => displayNotification != 0;

    /// <summary>
    /// Starts listening. Call after subscribing to <see cref="Signal"/>: Windows answers the
    /// request about the display at once, with its current state.
    /// </summary>
    public void Start()
    {
        if (!FollowsSession)
        {
            FollowsSession = WTSRegisterSessionNotification(source.Handle, 0 /* this session only */);
            if (!FollowsSession) AppLog.Error($"Windows refused to report screen locking (error {Marshal.GetLastPInvokeError()})");
        }
        if (displayNotification == 0)
        {
            var setting = SystemSignals.ConsoleDisplayState;
            displayNotification = (nint)RegisterPowerSettingNotification((HANDLE)source.Handle, &setting, 0 /* to a window */).Value;
            if (displayNotification == 0) AppLog.Error($"Windows refused to report the display state (error {Marshal.GetLastPInvokeError()})");
        }
    }

    public void Dispose()
    {
        if (FollowsSession) _ = WTSUnRegisterSessionNotification(source.Handle);
        FollowsSession = false;
        if (displayNotification != 0) _ = UnregisterPowerSettingNotification((HPOWERNOTIFY)(void*)displayNotification);
        displayNotification = 0;
        source.RemoveHook(Hook);
        source.Dispose();
    }

    private nint Hook(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != SystemSignals.SessionChangeMessage && message != SystemSignals.PowerMessage) return 0;
        try
        {
            if (Read(message, (int)wParam, lParam) is { } signal)
            {
                AppLog.Info($"Windows: {signal.Reason} {(signal.Holds ? "on" : "off")}");
                // Right here, not later: before sleep Windows gives a program about two seconds.
                Signal?.Invoke(signal);
            }
        }
        catch (Exception error)
        {
            AppLog.Error("A system event was not handled", error);
        }
        return 0;
    }

    private static SystemSignal? Read(int message, int code, nint data)
    {
        if (message == SystemSignals.SessionChangeMessage) return SystemSignals.FromSessionChange(code);
        if (code != SystemSignals.PowerSettingChange) return SystemSignals.FromPowerEvent(code);
        if (data == 0) return null;
        // POWERBROADCAST_SETTING: the setting (16 bytes), the length of the value, the value.
        var setting = Marshal.PtrToStructure<Guid>(data);
        return Marshal.ReadInt32(data, 16) >= sizeof(int) ? SystemSignals.FromPowerSetting(setting, Marshal.ReadInt32(data, 20)) : null;
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSRegisterSessionNotification(nint window, uint flags);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSUnRegisterSessionNotification(nint window);
}
