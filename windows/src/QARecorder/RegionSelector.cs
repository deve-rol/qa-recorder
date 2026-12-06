using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using QARecorder.Core;

namespace QARecorder.App;

/// <summary>
/// A dimmed overlay on every monitor: drag to select a region, click to take the whole monitor,
/// Esc or right click to cancel. Works like the snipping tool of Windows.
/// </summary>
internal sealed class RegionSelector
{
    private readonly List<SelectionWindow> windows = [];
    private Action<CaptureRegion?>? completion;

    public bool IsActive => windows.Count > 0;

    /// <summary>The overlays on screen right now; for the interface check.</summary>
    public IReadOnlyList<SelectionWindow> Windows => windows;

    public void Begin(IReadOnlyList<DisplayInfo> displays, Action<CaptureRegion?> completion)
    {
        if (IsActive || displays.Count == 0)
        {
            if (!IsActive) completion(null);
            return;
        }
        this.completion = completion;
        foreach (var display in displays)
        {
            var window = new SelectionWindow(display, Finish);
            windows.Add(window);
            window.Show();
        }
        // The keyboard (Esc) goes to the overlay under the mouse pointer.
        var (x, y) = Win32.CursorPosition();
        var active = windows.FirstOrDefault(window => Contains(window.Display.Bounds, x, y)) ?? windows[0];
        active.Activate();
        active.Focus();
    }

    /// <summary>Closes the overlays as if Esc was pressed.</summary>
    public void Cancel() => Finish(null);

    private void Finish(CaptureRegion? region)
    {
        if (!IsActive) return;
        var closing = windows.ToArray();
        windows.Clear();
        foreach (var window in closing) window.Close();
        var done = completion;
        completion = null;
        done?.Invoke(region);
    }

    private static bool Contains(PixelRect rect, int x, int y) => x >= rect.X && x < rect.Right && y >= rect.Y && y < rect.Bottom;
}

/// <summary>The overlay of one monitor. All arithmetic is in screen pixels; WPF units are used only to draw.</summary>
internal sealed class SelectionWindow : Window
{
    private readonly Action<CaptureRegion?> finish;
    private readonly RectangleGeometry everything = new();
    private readonly RectangleGeometry hole = new();
    private readonly Rectangle border = new() { Stroke = Brushes.White, StrokeThickness = 1, Visibility = Visibility.Collapsed };
    private readonly TextBlock sizeText = Label();
    private readonly Border sizeLabel;
    private (int X, int Y)? anchor;
    private PixelRect? selection;

    public SelectionWindow(DisplayInfo display, Action<CaptureRegion?> finish)
    {
        Display = display;
        this.finish = finish;
        Title = "QA Recorder — выбор области";
        // Almost, but not entirely, transparent: a fully transparent window does not get mouse clicks.
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        Cursor = Cursors.Cross;
        Focusable = true;

        var dim = new System.Windows.Shapes.Path
        {
            Fill = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0)),
            Data = new GeometryGroup { FillRule = FillRule.EvenOdd, Children = { everything, hole } },
        };
        sizeLabel = Badge(sizeText);
        sizeLabel.Visibility = Visibility.Collapsed;
        var canvas = new Canvas { Children = { border, sizeLabel } };
        var hintText = Label();
        hintText.Text = "Выделите область мышью  ·  Клик — весь экран  ·  Esc или правый клик — отмена";
        var hint = Badge(hintText);
        hint.HorizontalAlignment = HorizontalAlignment.Center;
        hint.VerticalAlignment = VerticalAlignment.Top;
        hint.Margin = new Thickness(0, 64, 0, 0);
        Content = new Grid { IsHitTestVisible = false, Children = { dim, canvas, hint } };

        SizeChanged += (_, _) => Redraw();
        Overlay.Attach(this, display.Bounds, clickThrough: false, hiddenFromCapture: false, handle => Handle = handle);
    }

    public DisplayInfo Display { get; }

    /// <summary>The system window, once it exists.</summary>
    public nint Handle { get; private set; }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        anchor = PointerOnDisplay();
        selection = null;
        CaptureMouse();
        Redraw();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (anchor is not { } start) return;
        var (x, y) = PointerOnDisplay();
        selection = PixelRect.FromCorners(start.X, start.Y, x, y);
        Redraw();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (anchor is null) return;
        anchor = null;
        ReleaseMouseCapture();
        var (kind, region) = Regions.FromSelection(Display, selection ?? default);
        if (kind == SelectionKind.TooSmall)
        {
            SystemSounds.Beep.Play();
            selection = null;
            Redraw();
            return;
        }
        finish(region);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        finish(null);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape) finish(null);
    }

    /// <summary>The mouse pointer in pixels from the monitor's top-left corner, kept on the monitor.</summary>
    private (int X, int Y) PointerOnDisplay()
    {
        var (x, y) = Win32.CursorPosition();
        return (Math.Clamp(x - Display.X, 0, Display.Width), Math.Clamp(y - Display.Y, 0, Display.Height));
    }

    private void Redraw()
    {
        everything.Rect = new Rect(0, 0, ActualWidth, ActualHeight);
        if (selection is not { IsEmpty: false } chosen)
        {
            hole.Rect = default;
            border.Visibility = Visibility.Collapsed;
            sizeLabel.Visibility = Visibility.Collapsed;
            return;
        }
        var rect = Overlay.ToDips(this, chosen);
        hole.Rect = rect;
        border.Visibility = Visibility.Visible;
        border.Width = rect.Width + 2;
        border.Height = rect.Height + 2;
        Canvas.SetLeft(border, rect.X - 1);
        Canvas.SetTop(border, rect.Y - 1);

        sizeText.Text = $"{chosen.Width} × {chosen.Height}";
        sizeLabel.Visibility = Visibility.Visible;
        Canvas.SetLeft(sizeLabel, rect.X);
        // Above the selection; inside it when there is no room above.
        Canvas.SetTop(sizeLabel, rect.Y >= 34 ? rect.Y - 30 : rect.Y + 6);
    }

    private static TextBlock Label() => new() { Foreground = Brushes.White, FontSize = 13, FontWeight = FontWeights.Medium };

    private static Border Badge(TextBlock text) => new()
    {
        Background = new SolidColorBrush(Color.FromArgb(0xB3, 0, 0, 0)),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(8, 4, 8, 4),
        Child = text,
    };
}
