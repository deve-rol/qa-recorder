using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;
using QARecorder.Core;

namespace QARecorder.App;

/// <summary>
/// The icon in the notification area (next to the clock): a ring when idle, a red dot while
/// recording, an orange pause sign while paused. Its menu repeats the main controls. Uses the
/// Windows Forms tray icon, which knows all the quirks of the notification area.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly MainViewModel model;
    private readonly Action<TrayCommand> execute;
    private readonly NotifyIcon icon;
    private readonly ContextMenuStrip menu = new();
    private readonly Dictionary<StatusKind, Icon> icons = [];
    private bool hintShown;

    public TrayIcon(MainViewModel model, Action<TrayCommand> execute)
    {
        this.model = model;
        this.execute = execute;
        var light = Win32.TaskbarIsLight();
        foreach (var kind in Enum.GetValues<StatusKind>()) icons[kind] = Draw(kind, 32, light);

        menu.Opening += (_, e) =>
        {
            Rebuild();
            // An empty menu cancels its own opening; it has just been filled.
            e.Cancel = false;
        };
        Rebuild();
        icon = new NotifyIcon { ContextMenuStrip = menu, Icon = icons[model.Status], Text = Tooltip(), Visible = true };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) execute(TrayCommand.ShowWindow);
        };
        // A notification is there to be read in the window, where the full reason is.
        icon.BalloonTipClicked += (_, _) => execute(TrayCommand.ShowWindow);
        model.PropertyChanged += (_, _) => Update();
    }

    /// <summary>What the menu shows right now; for the interface check.</summary>
    public IReadOnlyList<string> MenuTexts => menu.Items.Cast<ToolStripItem>().Select(item => item is ToolStripSeparator ? "—" : item.Text ?? "").ToList();

    /// <summary>
    /// Tells once where the program went when its window was closed. Never during a recording:
    /// the bubble would end up in the video.
    /// </summary>
    public void ShowStillRunningHint()
    {
        if (hintShown || model.IsActive) return;
        hintShown = true;
        icon.ShowBalloonTip(5000, "QA Recorder продолжает работать",
                            "Значок программы — в области уведомлений, рядом с часами. Чтобы закрыть программу совсем, "
                            + "выберите в меню значка «Завершить QA Recorder».", ToolTipIcon.Info);
    }

    /// <summary>
    /// A Windows notification from the program: the recording stopped on its own. By then
    /// nothing is being recorded, so the notification cannot get into a video.
    /// </summary>
    public void Notify(string title, string text)
    {
        // Windows shows at most 63 characters of the title and 255 of the text.
        icon.ShowBalloonTip(10000, Cut(title, 63), Cut(text, 255), ToolTipIcon.Warning);
    }

    private static string Cut(string text, int length) => text.Length > length ? text[..(length - 1)] + "…" : text;

    public void Dispose()
    {
        icon.Visible = false;
        icon.Dispose();
        menu.Dispose();
        foreach (var drawn in icons.Values) drawn.Dispose();
        icons.Clear();
    }

    private void Update()
    {
        if (icons.TryGetValue(model.Status, out var drawn) && !ReferenceEquals(icon.Icon, drawn)) icon.Icon = drawn;
        var tooltip = Tooltip();
        if (icon.Text != tooltip) icon.Text = tooltip;
    }

    /// <summary>Windows cuts the tooltip of a tray icon at 127 characters.</summary>
    private string Tooltip() => model.TrayTooltip is { Length: > 127 } text ? text[..127] : model.TrayTooltip;

    private void Rebuild()
    {
        menu.Items.Clear();
        foreach (var entry in model.TrayMenu())
        {
            if (entry.IsSeparator)
            {
                menu.Items.Add(new ToolStripSeparator());
                continue;
            }
            var item = new ToolStripMenuItem(entry.Text) { Enabled = entry.IsEnabled, ShortcutKeyDisplayString = entry.Shortcut };
            var command = entry.Command;
            if (command != TrayCommand.None) item.Click += (_, _) => execute(command);
            menu.Items.Add(item);
        }
    }

    private static Icon Draw(StatusKind kind, int size, bool lightTaskbar)
    {
        using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(Color.Transparent);
            var unit = size / 16f;
            var circle = new RectangleF(1.5f * unit, 1.5f * unit, 13 * unit, 13 * unit);
            switch (kind)
            {
                case StatusKind.Recording:
                    using (var red = new SolidBrush(Color.FromArgb(0xE5, 0x34, 0x3A))) graphics.FillEllipse(red, circle);
                    using (var white = new SolidBrush(Color.White)) graphics.FillEllipse(white, 5.5f * unit, 5.5f * unit, 5 * unit, 5 * unit);
                    break;
                case StatusKind.Paused:
                    using (var orange = new SolidBrush(Color.FromArgb(0xF5, 0x9E, 0x0B))) graphics.FillEllipse(orange, circle);
                    using (var white = new SolidBrush(Color.White))
                    {
                        graphics.FillRectangle(white, 5.25f * unit, 4.75f * unit, 2 * unit, 6.5f * unit);
                        graphics.FillRectangle(white, 8.75f * unit, 4.75f * unit, 2 * unit, 6.5f * unit);
                    }
                    break;
                default:
                    // A ring with a dot, in the colour of the other icons on this taskbar.
                    var ink = lightTaskbar ? Color.FromArgb(0x30, 0x30, 0x30) : Color.White;
                    using (var pen = new Pen(ink, 1.6f * unit)) graphics.DrawEllipse(pen, 2.3f * unit, 2.3f * unit, 11.4f * unit, 11.4f * unit);
                    using (var dot = new SolidBrush(ink)) graphics.FillEllipse(dot, 5.5f * unit, 5.5f * unit, 5 * unit, 5 * unit);
                    break;
            }
        }
        // The icon made from a bitmap does not own its system handle: copy it and free the original.
        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = Icon.FromHandle(handle);
            return (Icon)borrowed.Clone();
        }
        finally
        {
            Win32.DestroyIconHandle(handle);
        }
    }
}
