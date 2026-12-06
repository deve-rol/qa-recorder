using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QARecorder.Core;
using QARecorder.Win;

namespace QARecorder.App;

/// <summary>
/// <c>QARecorder --check folder</c>: shows every part of the interface for a moment (the main
/// window in each of its states, the frame, the region selector, the tray icon, the hot keys)
/// and writes into the folder what it saw: a report and pictures of the windows. Nothing is
/// recorded and the user's settings are not touched. The interface is written on a Mac, where
/// it cannot be run; this is how it gets looked at.
/// </summary>
internal sealed class UiCheck(string folder, bool classicLook)
{
    private const string Pass = "[ok]";
    private const string Fail = "[ОШИБКА]";
    private readonly List<string> report = [];
    private int problems;

    public int Run()
    {
        Directory.CreateDirectory(folder);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            Failure("непредвиденная ошибка интерфейса", e.Exception);
        };
        app.Startup += async (_, _) =>
        {
            try
            {
                System.Windows.Forms.Application.EnableVisualStyles();
                await ScriptAsync();
            }
            catch (Exception error)
            {
                Failure("проверка интерфейса прервалась", error);
            }
            finally
            {
                Note(problems == 0 ? "Интерфейс: все проверки пройдены." : $"Интерфейс: проблем: {problems}.");
                File.WriteAllLines(Path.Combine(folder, "интерфейс.txt"), report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                app.Shutdown();
            }
        };
        app.Run();
        return problems == 0 ? 0 : 1;
    }

    private async Task ScriptAsync()
    {
        var platform = new CheckPlatform();
        var settings = new RecorderSettings { Title = "Регресс 2.14 — корзина" };
        var recorder = new RecorderController(settings, platform,
                                              new RecorderEnvironment { Post = action => Application.Current.Dispatcher.BeginInvoke(action) });
        var model = new MainViewModel(settings, null, recorder, platform);
        var displays = model.Displays;

        Note($"Мониторов: {displays.Count}; масштаб, с которым запущена программа: {Win32.SystemScaling() * 100:0} %; "
             + $"тема Windows: {(Win32.AppsUseLightTheme() ? "светлая" : "тёмная")}, панель задач: {(Win32.TaskbarIsLight() ? "светлая" : "тёмная")}");
        foreach (var display in displays)
        {
            Note($"  «{display.Name}»{(display.IsPrimary ? " (основной)" : "")}: {display.Bounds}, масштаб {display.Scaling * 100:0} %");
        }
        Check(displays.Count > 0, "мониторы найдены");
        Check(Win32.HasOwnIcon(), "у программы есть свой значок (его показывают Проводник, панель задач и заголовок окна)");

        // The main window in its states.
        var window = new MainWindow(model, new WindowActions(() => { }, () => { }, () => { }, () => { }, () => { }), classicLook);
        window.Show();
        await Task.Delay(900);
        Check(window.IsLoaded && window.ActualWidth > 100,
              $"главное окно открылось: {window.ActualWidth:0}×{window.ActualHeight:0}, оформление Windows 11: {(window.UsesModernLook ? "да" : "нет")}");
        Picture(window, "1-окно-первый-запуск.png");

        model.OutputFolderPath = folder;
        model.SegmentMinutes = 2;
        await Task.Delay(300);
        Picture(window, "2-окно-папка-выбрана.png");
        var mainHandle = new WindowInteropHelper(window).Handle;
        Check(!Win32.IsExcludedFromCapture(mainHandle), "без записи главное окно видно на снимках экрана");

        // A session on a fake capture: the window, the frame.
        recorder.Start();
        await Task.Delay(300);
        Check(recorder.State == RecorderState.Recording && recorder.SessionRegion is not null, $"запись «началась» (захват подставной): {recorder.StatusText}");
        if (recorder.SessionRegion is { } recorded)
        {
            await FrameAsync(recorded, "рамка записи всего основного монитора");
            if (platform.Engine is { } engine && recorder.SessionFolder is { } session)
            {
                engine.Finished(new SegmentedVideoWriter.Segment(Path.Combine(session, "1.mp4"), 1, TimeSpan.FromMinutes(2), 1_400_000, 100, false));
                engine.Finished(new SegmentedVideoWriter.Segment(Path.Combine(session, "2.mp4"), 2, TimeSpan.FromMinutes(2), 11_600_000, 100, false));
            }
            recorder.MarkBug();
            await Task.Delay(400);
            Picture(window, "3-окно-идёт-запись.png");
            Check(Win32.IsExcludedFromCapture(mainHandle), "во время записи главное окно скрыто от записи экрана");

            // A pause, as when the screen is locked.
            recorder.Pause(PauseReason.ScreenLocked);
            await Task.Delay(400);
            Check(recorder.State == RecorderState.Paused, $"пауза: {recorder.StatusText}");
            Picture(window, "4-окно-пауза.png");
            recorder.Resume(PauseReason.ScreenLocked);
            await Task.Delay(2500);
            Check(recorder.State == RecorderState.Recording, $"после паузы запись продолжается сама: {recorder.StatusText}");
        }
        recorder.Stop();
        await Task.Delay(400);
        Check(recorder.State == RecorderState.Idle, "запись «остановлена»");
        Picture(window, "5-окно-после-записи.png");

        // What Windows tells about the session and the power.
        using (var watcher = new SystemWatcher())
        {
            var signals = new List<SystemSignal>();
            watcher.Signal += signals.Add;
            watcher.Start();
            await Task.Delay(700);
            Check(watcher.FollowsSession, "Windows будет сообщать о блокировке экрана и смене пользователя");
            Check(watcher.FollowsDisplay, "Windows будет сообщать о выключении дисплея");
            Check(signals.Contains(new SystemSignal(PauseReason.DisplaySleep, false)),
                  $"первое сообщение о дисплее пришло сразу («включён»); получено сообщений: {signals.Count}");
        }

        // A frame around an area on every monitor: this is where mixed scalings go wrong.
        foreach (var display in displays)
        {
            var area = new PixelRect(display.Width / 4, display.Height / 4, display.Width / 2, display.Height / 2);
            if (Regions.FromSelection(display, area).Region?.Resolve(displays) is { } region)
            {
                await FrameAsync(region, $"рамка области {area.Width}×{area.Height} на «{display.Name}»");
            }
        }

        // The tray icon and its menu.
        using (var tray = new TrayIcon(model, _ => { }))
        {
            await Task.Delay(300);
            Check(tray.MenuTexts.Count == 10, $"значок в области уведомлений создан; меню: {string.Join(" | ", tray.MenuTexts)}");
            tray.Notify("Проверка QA Recorder", "Так выглядит уведомление о том, что запись остановилась сама.");
            await Task.Delay(2500);
            Note("  уведомление Windows показано на 2,5 секунды (при режиме «Не беспокоить» Windows его прячет — это не ошибка)");
        }

        // The hot keys.
        using (var keys = new GlobalHotKeys())
        {
            var toggle = keys.Register(HotKey.ToggleRecording, () => { });
            var bug = keys.Register(HotKey.MarkBug, () => { });
            Check(toggle && bug,
                  $"сочетания клавиш: {HotKey.ToggleRecording.Display} — {(toggle ? "свободно" : "ЗАНЯТО")}, {HotKey.MarkBug.Display} — {(bug ? "свободно" : "ЗАНЯТО")}"
                  + (toggle && bug ? "" : " (если QA Recorder сейчас запущен, они заняты им — это не ошибка)"));
        }

        // The region selector on every monitor.
        var selector = new RegionSelector();
        CaptureRegion? chosen = null;
        var answered = false;
        selector.Begin(displays, region =>
        {
            chosen = region;
            answered = true;
        });
        await Task.Delay(900);
        Check(selector.Windows.Count == displays.Count, $"затемнение для выбора области открыто на мониторах: {selector.Windows.Count}");
        var index = 0;
        foreach (var overlay in selector.Windows.ToArray())
        {
            index++;
            var actual = Win32.WindowRect(overlay.Handle);
            Check(actual == overlay.Display.Bounds, $"затемнение на «{overlay.Display.Name}» занимает {actual} (нужно {overlay.Display.Bounds})");
            Picture(overlay, $"6-выбор-области-{index}.png");
        }
        selector.Cancel();
        Check(answered && chosen is null && !selector.IsActive, "отмена выбора закрывает затемнение и ничего не меняет");

        window.CloseForGood();
    }

    private async Task FrameAsync(ResolvedRegion region, string what)
    {
        var frame = new RegionFrameWindow(region, FrameStyle.Recording);
        frame.Show();
        await Task.Delay(500);
        var actual = Win32.WindowRect(frame.Handle);
        Check(actual == frame.TargetRect, $"{what}: стоит на {actual} (нужно {frame.TargetRect})");
        Check(Win32.IsExcludedFromCapture(frame.Handle), $"{what}: скрыта от записи экрана");
        frame.Pulse();
        frame.SetStyle(FrameStyle.Paused);
        await Task.Delay(200);
        frame.Close();
    }

    /// <summary>Saves what a window draws (without the title bar) as a PNG, on the background colour of the current theme.</summary>
    private void Picture(Window window, string name)
    {
        try
        {
            if (window.Content is not FrameworkElement content || content.ActualWidth < 1 || content.ActualHeight < 1)
            {
                Check(false, $"картинка {name}: окну нечего рисовать");
                return;
            }
            var dpi = VisualTreeHelper.GetDpi(content);
            var size = new Rect(0, 0, content.ActualWidth, content.ActualHeight);
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                // A window in the Windows 11 look follows the dark theme; everything else is drawn on light.
                var dark = window is MainWindow { UsesModernLook: true } && !Win32.AppsUseLightTheme();
                Brush background = window.AllowsTransparency ? Brushes.SlateGray : dark ? new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20)) : Brushes.WhiteSmoke;
                context.DrawRectangle(background, null, size);
                context.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None }, null, size);
            }
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(size.Width * dpi.DpiScaleX), (int)Math.Ceiling(size.Height * dpi.DpiScaleY),
                                                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, name));
            encoder.Save(file);
            Note($"  картинка: {name} ({bitmap.PixelWidth}×{bitmap.PixelHeight})");
        }
        catch (Exception error)
        {
            Failure($"картинка {name} не сохранилась", error);
        }
    }

    private void Check(bool condition, string message)
    {
        if (!condition) problems++;
        Note($"{(condition ? Pass : Fail)} {message}");
    }

    private void Failure(string what, Exception error)
    {
        problems++;
        Note($"{Fail} {what}:");
        for (var inner = error; inner is not null; inner = inner.InnerException)
        {
            Note($"    {inner.GetType().FullName}: {inner.Message} (0x{inner.HResult:X8})");
        }
        Note(error.StackTrace ?? "");
        AppLog.Error(what, error);
    }

    private void Note(string line) => report.Add(line);

    /// <summary>Real monitors, a capture that does nothing: enough to put the interface into the "recording" state.</summary>
    private sealed class CheckPlatform : IRecordingPlatform
    {
        public CheckEngine? Engine { get; private set; }

        public IReadOnlyList<DisplayInfo> Displays() => Win.Displays.All();

        public long? FreeSpace(string folder) => null;

        public bool? IsSessionLocked() => null;

        public IRecordingEngine CreateEngine(SegmentedVideoWriter.Configuration configuration,
                                             Action<SegmentedVideoWriter.Segment> onSegmentFinished, Action<Exception> onWriterFailure) =>
            Engine = new CheckEngine(onSegmentFinished);
    }

    private sealed class CheckEngine(Action<SegmentedVideoWriter.Segment> finished) : IRecordingEngine
    {
        public Action<SegmentedVideoWriter.Segment> Finished { get; } = finished;

        public Action<Exception>? OnStreamStopped { get; set; }

        public Task StartStreamAsync(ResolvedRegion region, int fps, bool showsCursor) => Task.CompletedTask;

        public Task StopStreamAsync() => Task.CompletedTask;

        public Task<SegmentedVideoWriter.BugMark> MarkBugAsync() => Task.FromResult(new SegmentedVideoWriter.BugMark("файл_БАГ.mp4", null));

        public Task WaitForPendingFilesAsync() => Task.CompletedTask;

        public int NextFileIndex => 1;

        public void Dispose()
        {
        }
    }
}
