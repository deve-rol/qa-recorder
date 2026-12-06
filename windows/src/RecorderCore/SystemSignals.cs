namespace QARecorder.Core;

/// <summary>What Windows reported: a reason to hold the recording appeared (<c>Holds</c>) or went away.</summary>
public readonly record struct SystemSignal(PauseReason Reason, bool Holds);

/// <summary>
/// Reads the window messages Windows sends about the session and the power state. Kept apart
/// from the window that receives them so that the table can be checked without Windows.
/// </summary>
public static class SystemSignals
{
    /// <summary>WM_WTSSESSION_CHANGE: lock, unlock, another user, remote desktop.</summary>
    public const int SessionChangeMessage = 0x02B1;
    /// <summary>WM_POWERBROADCAST: sleep, wake, and the power settings a window asked to follow.</summary>
    public const int PowerMessage = 0x0218;
    /// <summary>PBT_POWERSETTINGCHANGE: the message carries a power setting and its new value.</summary>
    public const int PowerSettingChange = 0x8013;
    /// <summary>GUID_CONSOLE_DISPLAY_STATE: 0 the display is off, 1 on, 2 dimmed.</summary>
    public static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    /// <param name="code">wParam of WM_WTSSESSION_CHANGE.</param>
    public static SystemSignal? FromSessionChange(int code) => code switch
    {
        7 => new SystemSignal(PauseReason.ScreenLocked, true),       // WTS_SESSION_LOCK
        8 => new SystemSignal(PauseReason.ScreenLocked, false),      // WTS_SESSION_UNLOCK
        // The screen went to another user or to a remote desktop connection, or came back.
        2 or 4 => new SystemSignal(PauseReason.UserSwitched, true),  // WTS_CONSOLE_DISCONNECT, WTS_REMOTE_DISCONNECT
        1 or 3 => new SystemSignal(PauseReason.UserSwitched, false), // WTS_CONSOLE_CONNECT, WTS_REMOTE_CONNECT
        _ => null,
    };

    /// <param name="code">wParam of WM_POWERBROADCAST, other than <see cref="PowerSettingChange"/>.</param>
    public static SystemSignal? FromPowerEvent(int code) => code switch
    {
        0x0004 => new SystemSignal(PauseReason.SystemSleep, true),            // PBT_APMSUSPEND
        0x0007 or 0x0012 => new SystemSignal(PauseReason.SystemSleep, false), // PBT_APMRESUMESUSPEND, PBT_APMRESUMEAUTOMATIC
        _ => null,
    };

    /// <summary>A dimmed display still shows the picture: only "off" holds the recording.</summary>
    public static SystemSignal? FromPowerSetting(Guid setting, int value) =>
        setting == ConsoleDisplayState ? new SystemSignal(PauseReason.DisplaySleep, value == 0) : null;
}
