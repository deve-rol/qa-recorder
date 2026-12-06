using System.Windows.Interop;
using QARecorder.Core;

namespace QARecorder.App;

/// <summary>
/// System-wide keyboard shortcuts. Windows delivers them as messages to a window; this one is
/// invisible and exists only to receive them.
/// </summary>
internal sealed class GlobalHotKeys : IDisposable
{
    private readonly HwndSource source;
    private readonly Dictionary<int, Action> actions = [];

    public GlobalHotKeys()
    {
        source = new HwndSource(new HwndSourceParameters("QA Recorder hot keys")
        {
            ParentWindow = Win32.MessageOnlyParent, WindowStyle = 0, Width = 0, Height = 0,
        });
        source.AddHook(Hook);
    }

    /// <summary><c>false</c> if another program already holds the shortcut.</summary>
    public bool Register(HotKey key, Action action)
    {
        var id = actions.Count + 1;
        if (!Win32.RegisterHotKey(source.Handle, id, key.Key)) return false;
        actions[id] = action;
        return true;
    }

    public void Dispose()
    {
        foreach (var id in actions.Keys) Win32.UnregisterHotKey(source.Handle, id);
        actions.Clear();
        source.RemoveHook(Hook);
        source.Dispose();
    }

    private nint Hook(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == Win32.WmHotKey && actions.TryGetValue((int)wParam, out var action))
        {
            handled = true;
            action();
        }
        return 0;
    }
}
