using System.Diagnostics;
using System.Media;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using QARecorder.Core;
using QARecorder.Win;

namespace QARecorder.App;

/// <summary>
/// The application: owns the settings, the recorder, the main window, the tray icon, the hot
/// keys and the frame around the recorded region, and passes commands between them.
/// </summary>
internal sealed class RecorderApp : Application
{
    private readonly bool classicLook;
    private readonly EventWaitHandle? showSignal;
    private RegisteredWaitHandle? showWait;

    private MainViewModel model = null!;
    private RecorderController recorder = null!;
    private MainWindow window = null!;
    private TrayIcon? tray;
    private GlobalHotKeys? hotKeys;
    private SystemWatcher? watcher;
    private RegionFrameWindow? frame;
    private readonly RegionSelector selector = new();
    private DispatcherTimer? timer;
    private bool quitting;
    private bool cleanedUp;
    private bool errorShown;

    /// <param name="showSignal">Set by a second copy of the program: "show your window, I am leaving".</param>
    public RecorderApp(bool classicLook, EventWaitHandle? showSignal)
    {
        this.classicLook = classicLook;
        this.showSignal = showSignal;
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += (_, e) =>
        {
            // A recorder that dies on a glitch in its window is worse than one that reports it and goes on.
            e.Handled = true;
            AppLog.Error("Unhandled error in the interface", e.Exception);
            // Said once: an error that repeats every second must not bury the screen in dialogs.
            if (errorShown) return;
            errorShown = true;
            MessageBox.Show($"В QA Recorder произошла ошибка:\n\n{e.Exception.Message}\n\nПодробности записаны в файл\n{AppLog.Path}",
                            "QA Recorder", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        System.Windows.Forms.Application.EnableVisualStyles();

        var store = new SettingsStore(SettingsStore.DefaultPath);
        var settings = store.Load();
        var platform = new WindowsRecordingPlatform();
        recorder = new RecorderController(settings, platform, new RecorderEnvironment { Post = action => Dispatcher.BeginInvoke(action) });
        model = new MainViewModel(settings, store, recorder, platform);

        window = new MainWindow(model, new WindowActions(ChooseFolder, SelectRegion, ToggleRecording, recorder.MarkBug, OpenFolder), classicLook);
        window.DisplaysChanged += () =>
        {
            model.RefreshDisplays();
            recorder.DisplaysChanged();
        };
        window.HiddenByUser += () =>
        {
            model.SaveIfNeeded();
            tray?.ShowStillRunningHint();
        };
        tray = new TrayIcon(model, Execute);

        hotKeys = new GlobalHotKeys();
        var toggle = hotKeys.Register(HotKey.ToggleRecording, ToggleRecording);
        var bug = hotKeys.Register(HotKey.MarkBug, recorder.MarkBug);
        model.SetHotKeyAvailability(toggle, bug);
        if (!toggle || !bug) AppLog.Error($"Hot keys taken by another program: toggle {!toggle}, bug {!bug}");

        recorder.PropertyChanged += (_, _) => UpdateFrame();
        recorder.BugMarked += () =>
        {
            // A sound and a yellow flash of the frame, not a notification: a banner would get
            // into the recording and could cover the bug itself.
            frame?.Pulse();
            SystemSounds.Asterisk.Play();
        };
        recorder.Rejected += () => SystemSounds.Beep.Play();
        // The recording stopped on its own (disk full, monitor gone…): said aloud by Windows,
        // because the window is most likely closed and nobody is looking at the tray icon.
        recorder.Notified += (title, text) => tray?.Notify(title, text);

        // Locked screen, sleep, display off, another user: nothing worth recording, so the
        // recording waits and goes on by itself afterwards.
        watcher = new SystemWatcher();
        watcher.Signal += signal =>
        {
            if (signal.Holds) recorder.Pause(signal.Reason);
            else recorder.Resume(signal.Reason);
        };
        watcher.Start();

        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            recorder.Tick();
            model.SaveIfNeeded();
        };
        timer.Start();

        if (showSignal is not null)
        {
            showWait = ThreadPool.RegisterWaitForSingleObject(
                showSignal, (_, _) => Dispatcher.BeginInvoke(window.ShowAndActivate), null, Timeout.Infinite, executeOnlyOnce: false);
        }

        var version = typeof(RecorderApp).Assembly.GetName().Version?.ToString(3);
        AppLog.Info($"QA Recorder {version} started, {Environment.OSVersion.VersionString}, monitors: {model.Displays.Count}, "
                    + $"session events: {watcher.FollowsSession}, display events: {watcher.FollowsDisplay}");
        window.ShowAndActivate();
    }

    private void Execute(TrayCommand command)
    {
        switch (command)
        {
            case TrayCommand.ToggleRecording:
                ToggleRecording();
                break;
            case TrayCommand.MarkBug:
                recorder.MarkBug();
                break;
            case TrayCommand.SelectRegion:
                SelectRegion();
                break;
            case TrayCommand.OpenFolder:
                OpenFolder();
                break;
            case TrayCommand.ShowWindow:
                window.ShowAndActivate();
                break;
            case TrayCommand.Quit:
                _ = QuitAsync();
                break;
        }
    }

    /// <summary>
    /// Start/stop from the button, the tray menu or the hot key. If the recording cannot start
    /// (no folder, monitor gone…), the window comes up so that the reason is visible.
    /// </summary>
    private void ToggleRecording()
    {
        if (selector.IsActive) return;
        recorder.Toggle();
        if (recorder.State == RecorderState.Idle && recorder.Message is not null) window.ShowAndActivate();
    }

    private void ChooseFolder()
    {
        var dialog = new OpenFolderDialog { Title = "Выберите папку, куда QA Recorder будет сохранять записи", Multiselect = false };
        if (model.OutputFolderPath is { } current && Directory.Exists(current)) dialog.InitialDirectory = current;
        if (dialog.ShowDialog(window) == true) model.OutputFolderPath = dialog.FolderName;
    }

    /// <summary>From the window or from the tray menu. The window steps aside so that what is under it can be selected.</summary>
    private void SelectRegion()
    {
        if (recorder.IsActive || selector.IsActive) return;
        var windowWasShown = window.IsVisible && window.WindowState != WindowState.Minimized;
        if (windowWasShown) window.Hide();
        model.RefreshDisplays();
        selector.Begin(model.Displays, region =>
        {
            if (region is not null)
            {
                model.Region = region;
                if (model.CurrentRegion() is { } chosen) RegionFrameWindow.Flash(chosen);
            }
            if (windowWasShown) window.ShowAndActivate();
        });
    }

    private void OpenFolder()
    {
        if (model.FolderToOpen is not { } folder) return;
        try
        {
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception error)
        {
            AppLog.Error($"Cannot open {folder}", error);
        }
    }

    /// <summary>Keeps the coloured frame around the region for as long as a session is on.</summary>
    private void UpdateFrame()
    {
        var region = recorder.SessionRegion;
        if (region is null)
        {
            frame?.Close();
            frame = null;
            return;
        }
        var style = recorder.State == RecorderState.Paused ? FrameStyle.Paused : FrameStyle.Recording;
        if (frame is not null && frame.Region == region)
        {
            frame.SetStyle(style);
            return;
        }
        frame?.Close();
        frame = new RegionFrameWindow(region, style);
        frame.Show();
    }

    /// <summary>Quitting during a recording first finishes the current file, so it stays complete.</summary>
    private async Task QuitAsync()
    {
        if (quitting) return;
        quitting = true;
        try
        {
            if (selector.IsActive) selector.Cancel();
            if (recorder.IsActive) await recorder.StopAndWaitAsync();
        }
        catch (Exception error)
        {
            AppLog.Error("Stop on quit failed", error);
        }
        CleanUp();
        Shutdown();
    }

    /// <summary>
    /// The user logs off, or Windows shuts down or restarts. Windows waits about five seconds
    /// for an answer; that is enough to finish the current file, and it is done right here,
    /// before answering. (Should it not be enough, the file is still playable up to its last
    /// seconds: that is how files are written.) After this WPF shuts the application down.
    /// </summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        if (cleanedUp) return;
        quitting = true;
        AppLog.Info($"Windows is ending the session: {e.ReasonSessionEnding}");
        try
        {
            if (selector.IsActive) selector.Cancel();
            if (!WaitPumping(recorder.StopAndWaitAsync(), TimeSpan.FromSeconds(4)))
            {
                AppLog.Error("The last file was not completed before the session ended");
            }
        }
        catch (Exception error)
        {
            AppLog.Error("Stop at the end of the session failed", error);
        }
        CleanUp();
    }

    /// <summary>
    /// Waits for a task without freezing the interface thread: the recorder finishes its work
    /// on this very thread, so it has to keep running. <c>false</c>: the time ran out.
    /// </summary>
    private static bool WaitPumping(Task task, TimeSpan limit)
    {
        if (task.IsCompleted) return true;
        var waiting = new DispatcherFrame();
        var timeout = new DispatcherTimer(limit, DispatcherPriority.Send, (_, _) => waiting.Continue = false, Dispatcher.CurrentDispatcher);
        _ = task.ContinueWith(_ => waiting.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(waiting);
        timeout.Stop();
        return task.IsCompleted;
    }

    /// <summary>The last things before the program ends, on either way out.</summary>
    private void CleanUp()
    {
        if (cleanedUp) return;
        cleanedUp = true;
        timer?.Stop();
        model.SaveIfNeeded();
        showWait?.Unregister(null);
        watcher?.Dispose();
        hotKeys?.Dispose();
        tray?.Dispose();
        frame?.Close();
        window.CloseForGood();
        AppLog.Info("QA Recorder quit");
    }
}
