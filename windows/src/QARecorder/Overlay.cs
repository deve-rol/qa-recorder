using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using QARecorder.Core;

namespace QARecorder.App;

/// <summary>
/// Borderless see-through windows put on an exact rectangle of screen pixels: the frame around
/// the recorded region and the region selector.
/// </summary>
internal static class Overlay
{
    /// <summary>
    /// Sets the window up and keeps it on <paramref name="target"/>. WPF positions windows in
    /// its own units, which depend on the scaling of the monitor; with monitors of different
    /// scaling that goes wrong, so the final word is said to Windows directly, in pixels, and
    /// repeated whenever WPF had a reason to resize the window (it moved to a monitor with
    /// another scaling).
    /// </summary>
    public static void Attach(Window window, PixelRect target, bool clickThrough, bool hiddenFromCapture, Action<nint>? ready = null)
    {
        window.WindowStyle = WindowStyle.None;
        window.AllowsTransparency = true;
        window.ResizeMode = ResizeMode.NoResize;
        window.ShowInTaskbar = false;
        window.Topmost = true;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        // A first guess that at least creates the window on the right monitor.
        var scaling = Win32.SystemScaling();
        window.Left = target.X / scaling;
        window.Top = target.Y / scaling;
        window.Width = Math.Max(1, target.Width / scaling);
        window.Height = Math.Max(1, target.Height / scaling);

        void Place()
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (handle == 0) return;
            Win32.Place(handle, target, topmost: true);
            // Crossing to a monitor with another scaling makes WPF resize the window once more.
            if (Win32.WindowRect(handle) != target) Win32.Place(handle, target, topmost: true);
        }

        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (clickThrough) Win32.MakeOverlay(handle, clickThrough: true);
            if (hiddenFromCapture && !Win32.SetExcludedFromCapture(handle, true))
            {
                AppLog.Error($"Windows did not hide the overlay {target} from capture");
            }
            Place();
            ready?.Invoke(handle);
        };
        window.Loaded += (_, _) => Place();
        window.DpiChanged += (_, _) => window.Dispatcher.BeginInvoke(Place);
    }

    /// <summary>Turns screen pixels, counted from the window's top-left corner, into WPF units of that window.</summary>
    public static Rect ToDips(Visual visual, PixelRect pixels)
    {
        var transform = PresentationSource.FromVisual(visual)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        return new Rect(transform.Transform(new Point(pixels.X, pixels.Y)), transform.Transform(new Point(pixels.Right, pixels.Bottom)));
    }
}
