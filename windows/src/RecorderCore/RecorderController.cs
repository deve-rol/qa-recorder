using System.ComponentModel;

namespace QARecorder.Core;

public enum RecorderState
{
    Idle,
    Starting,
    Recording,
    Paused,
    Stopping,
}

/// <summary>Why a recording is on hold. Several may hold at once; it goes on when none is left.</summary>
public enum PauseReason
{
    ScreenLocked,
    SystemSleep,
    DisplaySleep,
    UserSwitched,

    /// <summary>The monitor with the recorded region is not connected (switched off, unplugged, not awake yet).</summary>
    DisplayMissing,
}

public static class PauseReasonExtensions
{
    public static string Text(this PauseReason reason) => reason switch
    {
        PauseReason.ScreenLocked => "экран заблокирован",
        PauseReason.SystemSleep => "компьютер в режиме сна",
        PauseReason.DisplaySleep => "дисплей выключен",
        PauseReason.UserSwitched => "активен другой пользователь",
        _ => "экран отключён",
    };
}

/// <summary>
/// Captures the screen into a <see cref="SegmentedVideoWriter"/>. The capture can be stopped and
/// started again while the writer keeps numbering files within the session.
/// </summary>
public interface IRecordingEngine : IDisposable
{
    /// <summary>
    /// Called on an arbitrary thread when the capture stops by itself (monitor unplugged, graphics
    /// driver restarted). The current file is already closed.
    /// </summary>
    Action<Exception>? OnStreamStopped { get; set; }

    /// <summary>The number the next file will get; read it while the capture is stopped.</summary>
    int NextFileIndex { get; }

    Task StartStreamAsync(ResolvedRegion region, int fps, bool showsCursor);

    /// <summary>Stops capturing and closes the current file.</summary>
    Task StopStreamAsync();

    Task<SegmentedVideoWriter.BugMark> MarkBugAsync();

    /// <summary>Completes once every file is fully written.</summary>
    Task WaitForPendingFilesAsync();
}

/// <summary>What the recorder needs from the operating system.</summary>
public interface IRecordingPlatform
{
    /// <summary>Monitors connected right now, the primary one first.</summary>
    IReadOnlyList<DisplayInfo> Displays();

    /// <summary>The two callbacks may come on any thread.</summary>
    IRecordingEngine CreateEngine(SegmentedVideoWriter.Configuration configuration,
                                  Action<SegmentedVideoWriter.Segment> onSegmentFinished, Action<Exception> onWriterFailure);

    /// <summary>Bytes free for the user on the disk that holds <paramref name="folder"/>; <c>null</c> if unknown.</summary>
    long? FreeSpace(string folder);

    /// <summary>Whether the screen is locked right now; <c>null</c> if the system does not say.</summary>
    bool? IsSessionLocked();
}

/// <summary>How the recorder reaches the interface thread, the clock and background work. Tests substitute their own.</summary>
public sealed class RecorderEnvironment
{
    /// <summary>Runs an action on the interface thread, later.</summary>
    public required Action<Action> Post { get; init; }

    public Func<DateTime> Clock { get; init; } = () => DateTime.Now;

    public Func<TimeSpan, Task> Delay { get; init; } = Task.Delay;

    /// <summary>Runs slow work (deleting old recordings) off the interface thread.</summary>
    public Action<Action> Background { get; init; } = work => Task.Run(work);
}

/// <summary>
/// A recording session from «Начать запись» to «Остановить запись», and everything that keeps an
/// all-day recording from going wrong silently: pauses while the computer is locked or asleep,
/// restarts of a capture that broke, a monitor that went away, a disk that fills up.
///
/// Lives on the interface thread: call every member from it. What happens on other threads
/// (a file finished, the capture broke) comes back through <see cref="RecorderEnvironment.Post"/>.
/// Operations on the capture run strictly one after another, so a quick lock/unlock or a stop
/// while still starting cannot interleave.
/// </summary>
public sealed class RecorderController : INotifyPropertyChanged
{
    private sealed class Session(string root, string folder, string title, CaptureRegion region, RecorderSettings picture,
                                 TimeSpan segmentDuration, bool showsCursor)
    {
        public string Root { get; } = root;
        public string Folder { get; } = folder;
        public string Title { get; } = title;

        /// <summary>As chosen by the user. Matched to a monitor anew at every start of the capture: monitors come and go.</summary>
        public CaptureRegion Region { get; } = region;

        /// <summary>Clarity, quality and frame rate as they were when the session began.</summary>
        public RecorderSettings Picture { get; } = picture;
        public TimeSpan SegmentDuration { get; } = segmentDuration;
        public bool ShowsCursor { get; } = showsCursor;

        public IRecordingEngine? Engine { get; set; }
        public EncoderSettings? Encoder { get; set; }
        public ResolvedRegion? Resolved { get; set; }
        public int NextIndex { get; set; } = 1;
        public DateTime? ActiveSince { get; set; }
        public TimeSpan Accumulated { get; set; }

        public TimeSpan TotalActive(DateTime now) => Accumulated + (ActiveSince is { } since && now > since ? now - since : TimeSpan.Zero);

        public void MarkInactive(DateTime now)
        {
            Accumulated = TotalActive(now);
            ActiveSince = null;
        }
    }

    private sealed class DisplayMissingException(string displayName)
        : Exception($"Экран «{displayName}» не подключён.");

    public const long MinimumFreeBytes = 2_000_000_000;

    /// <summary>
    /// On a still screen the last picture is repeated this often, so that the file on disk keeps
    /// up with the clock and a crash loses seconds, not the minutes since the last change.
    /// </summary>
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(5);

    /// <summary>Monitors need a moment to come back after wake-up or unlock.</summary>
    private static readonly TimeSpan ResumeDelay = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(2);

    /// <summary>Windows reports a change of monitors in bursts, with half-built states in between.</summary>
    private static readonly TimeSpan DisplaySettleDelay = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// How long a missing monitor is waited for before the recording is stopped. A monitor on
    /// DisplayPort vanishes from the system whenever it sleeps and takes seconds to return.
    /// </summary>
    public static readonly TimeSpan DisplayGrace = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DisplayPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HousekeepingInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan RestartWindow = TimeSpan.FromMinutes(5);
    private const int MaxRestarts = 3;

    private readonly RecorderSettings settings;
    private readonly IRecordingPlatform platform;
    private readonly RecorderEnvironment environment;
    private readonly HashSet<PauseReason> pauseReasons = [];
    private Session? session;
    private Task lastOperation = Task.CompletedTask;
    private int restartAttempts;
    private DateTime lastRestart = DateTime.MinValue;
    private DateTime lastHousekeeping = DateTime.MinValue;
    private DateTime lastCleanup = DateTime.MinValue;
    private DateTime lastDisplayPoll = DateTime.MinValue;
    private DateTime? displayMissingSince;
    private DateTime sleepSignalAt = DateTime.MinValue;
    private bool lockAnswerTrusted;
    private int displayChanges;

    public RecorderController(RecorderSettings settings, IRecordingPlatform platform, RecorderEnvironment environment)
    {
        this.settings = settings;
        this.platform = platform;
        this.environment = environment;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>«Здесь баг» went through: the interface confirms it with a sound and a flash of the frame.</summary>
    public event Action? BugMarked;

    /// <summary>A command could not be carried out right now (no recording to mark): the interface beeps.</summary>
    public event Action? Rejected;

    /// <summary>
    /// Something the user must learn even with the window closed: the recording stopped on its
    /// own. Title and text of a system notification.
    /// </summary>
    public event Action<string, string>? Notified;

    public RecorderState State { get; private set; }

    /// <summary>Why the recording is paused, for the status line.</summary>
    public string? PauseText { get; private set; }

    public string? SessionFolder { get; private set; }

    /// <summary>The area being recorded, while a session is on: the frame is drawn around it.</summary>
    public ResolvedRegion? SessionRegion { get; private set; }

    public int FilesWritten { get; private set; }
    public long BytesWritten { get; private set; }
    public int BugsMarked { get; private set; }

    /// <summary>Time recorded in this session, pauses not counted.</summary>
    public TimeSpan Elapsed { get; private set; }

    /// <summary>The last problem or notice, shown in the window until the next start.</summary>
    public string? Message { get; private set; }

    public bool IsActive => State != RecorderState.Idle;

    public string StatusText => State switch
    {
        RecorderState.Starting => "Запускаю запись…",
        RecorderState.Recording => "Идёт запись",
        RecorderState.Paused => $"Пауза: {PauseText ?? "продолжаю…"}",
        RecorderState.Stopping => "Сохраняю последний файл…",
        _ => "Запись не идёт",
    };

    private DateTime Now => environment.Clock();

    public void Toggle()
    {
        if (IsActive) Stop();
        else Start();
    }

    // Start -------------------------------------------------------------------------------------

    public void Start()
    {
        if (State != RecorderState.Idle) return;
        Message = null;
        if (CheckBeforeStart(out var root, out var region) is { } problem)
        {
            Message = problem;
            Changed();
            return;
        }

        // Whoever presses «Начать запись» sits at an unlocked, awake computer: a pause left over
        // from a missed "unlocked" message must not hold the new recording.
        pauseReasons.Clear();
        displayMissingSince = null;
        restartAttempts = 0;
        State = RecorderState.Starting;
        Changed();
        // Read now: the settings may be edited again the moment this session ends.
        var title = settings.Title;
        var picture = new RecorderSettings { Scale = settings.Scale, Quality = settings.Quality, Fps = settings.Fps };
        var segment = TimeSpan.FromMinutes(settings.SegmentMinutes);
        var showsCursor = settings.ShowsCursor;
        Enqueue(() => StartSessionAsync(root!, title, region!, picture, segment, showsCursor));
    }

    private string? CheckBeforeStart(out string? root, out CaptureRegion? region)
    {
        region = null;
        root = settings.OutputFolderPath;
        if (string.IsNullOrWhiteSpace(root)) return "Выберите папку, куда сохранять записи.";
        if (!Directory.Exists(root)) return $"Папка «{root}» не найдена. Выберите другую.";
        if (!IsWritable(root)) return $"Нет прав на запись в папку «{FolderName(root)}». Выберите другую.";
        if (FreeSpace(root) is { } free && free < MinimumFreeBytes)
        {
            return "На диске меньше 2 ГБ свободного места — освободите место или выберите другую папку.";
        }

        IReadOnlyList<DisplayInfo> displays;
        try
        {
            displays = platform.Displays();
        }
        catch (Exception error)
        {
            AppLog.Error("Cannot list monitors", error);
            return $"Не удалось получить список экранов: {error.Message}";
        }
        region = settings.Region ?? Regions.Default(displays);
        return region?.Resolve(displays) is null ? "Экран, на котором выбрана область, не подключён. Выберите область заново." : null;
    }

    private async Task StartSessionAsync(string root, string title, CaptureRegion region, RecorderSettings picture,
                                         TimeSpan segment, bool showsCursor)
    {
        string folder;
        try
        {
            folder = FileNaming.CreateSessionFolder(root, title, Now);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            FailStart($"Не удалось создать папку сессии: {error.Message}", error);
            return;
        }

        var starting = new Session(root, folder, title, region, picture, segment, showsCursor);
        try
        {
            await StartStreamAsync(starting);
        }
        catch (Exception error)
        {
            starting.Engine?.Dispose();
            SessionRegion = null;
            FileNaming.RemoveSessionFolderIfEmpty(folder);
            FailStart(error is DisplayMissingException
                          ? "Экран, на котором выбрана область, не подключён. Выберите область заново."
                          : $"Не удалось начать запись: {error.Message}", error);
            return;
        }

        session = starting;
        starting.ActiveSince = Now;
        SessionFolder = folder;
        FilesWritten = 0;
        BytesWritten = 0;
        BugsMarked = 0;
        Elapsed = TimeSpan.Zero;
        AppLog.Info($"Recording started: {folder}");
        // «Остановить» may have been pressed meanwhile: then the state is Stopping and the stop is next in line.
        if (State == RecorderState.Starting)
        {
            State = RecorderState.Recording;
            // The screen may have been locked while the capture was starting.
            if (pauseReasons.Count > 0) PauseNow();
        }
        Changed();
        RunCleanup();
    }

    /// <summary>
    /// Starts the capture of a session whose capture is not running: at the beginning, after a
    /// pause, after a failure. The region is matched to the monitors as they are now. If that
    /// gives another picture size (the resolution or the scaling changed), the files continue
    /// with a new writer: a video file cannot change its size midway.
    /// </summary>
    private async Task StartStreamAsync(Session starting)
    {
        var region = starting.Region.Resolve(platform.Displays()) ?? throw new DisplayMissingException(starting.Region.DisplayName);
        var encoder = Regions.EncoderFor(starting.Picture, region);
        if (starting.Engine is null || starting.Encoder != encoder)
        {
            if (starting.Engine is { } outdated)
            {
                await outdated.WaitForPendingFilesAsync();
                starting.NextIndex = Math.Max(starting.NextIndex, outdated.NextFileIndex);
                outdated.Dispose();
                starting.Engine = null;
                AppLog.Info($"Picture size changed to {encoder.Width}x{encoder.Height}: files continue from number {starting.NextIndex}");
            }
            var configuration = new SegmentedVideoWriter.Configuration
            {
                Directory = starting.Folder, Title = starting.Title, Encoder = encoder, SegmentDuration = starting.SegmentDuration,
                KeepAliveInterval = KeepAliveInterval, FirstIndex = starting.NextIndex,
            };
            var engine = platform.CreateEngine(configuration,
                                               finished => environment.Post(() => SegmentFinished(finished)),
                                               error => environment.Post(() => WriterFailed(error)));
            engine.OnStreamStopped = error => environment.Post(() => StreamStopped(engine, error));
            starting.Engine = engine;
            starting.Encoder = encoder;
            AppLog.Info($"Capture: {encoder.Width}x{encoder.Height}@{encoder.Fps}, {encoder.Bitrate / 1000} kbit/s, monitor {region.Display.Name}");
        }
        await starting.Engine.StartStreamAsync(region, starting.Picture.Fps, starting.ShowsCursor);
        starting.Resolved = region;
        SessionRegion = region;
    }

    private void FailStart(string message, Exception error)
    {
        AppLog.Error("Start failed", error);
        State = RecorderState.Idle;
        Message = message;
        Changed();
    }

    // Stop --------------------------------------------------------------------------------------

    /// <param name="reason">
    /// Set when the recording stops on its own: it stays in the window as the message, and the
    /// user gets a system notification.
    /// </param>
    public void Stop(string? reason = null)
    {
        if (!IsActive || State == RecorderState.Stopping) return;
        State = RecorderState.Stopping;
        if (reason is not null)
        {
            Message = reason;
            AppLog.Error($"Stopped automatically: {reason}");
        }
        Changed();
        Enqueue(StopSessionAsync);
        if (reason is not null) Notified?.Invoke("Запись остановлена", reason);
    }

    /// <summary>For quitting the application: stops and waits until the last file is written.</summary>
    public Task StopAndWaitAsync()
    {
        Stop();
        return lastOperation;
    }

    private async Task StopSessionAsync()
    {
        if (session is { } ending)
        {
            if (ending.Engine is { } engine)
            {
                try
                {
                    await engine.StopStreamAsync();
                    await engine.WaitForPendingFilesAsync();
                }
                catch (Exception error)
                {
                    AppLog.Error("Stop failed", error);
                    Message ??= $"Последний файл мог сохраниться не полностью: {error.Message}";
                }
                engine.Dispose();
            }
            ending.MarkInactive(Now);
            Elapsed = ending.Accumulated;
            FileNaming.RemoveSessionFolderIfEmpty(ending.Folder);
            session = null;
            SessionRegion = null;
            AppLog.Info($"Recording stopped: {FilesWritten} files, {BytesWritten} bytes");
        }
        PauseText = null;
        displayMissingSince = null;
        State = RecorderState.Idle;
        Changed();
    }

    // Bug marks ---------------------------------------------------------------------------------

    /// <summary>
    /// «Здесь баг»: the file with this moment gets «_БАГ» at the end of its name once it is
    /// complete. The recording and the file lengths are not affected. During a pause the last
    /// recorded file is marked.
    /// </summary>
    public void MarkBug()
    {
        if (session is not { Engine: { } engine } || State is not (RecorderState.Recording or RecorderState.Paused))
        {
            Rejected?.Invoke();
            return;
        }
        _ = MarkBugAsync(engine);
    }

    private async Task MarkBugAsync(IRecordingEngine engine)
    {
        SegmentedVideoWriter.BugMark mark;
        try
        {
            mark = await engine.MarkBugAsync();
        }
        catch (Exception error)
        {
            AppLog.Error("Bug mark failed", error);
            Rejected?.Invoke();
            return;
        }
        if (mark.IsEmpty)
        {
            // The recording has just started and no file exists yet.
            Rejected?.Invoke();
            return;
        }
        BugsMarked++;
        AppLog.Info($"Bug marked: {mark.CurrentFile ?? "-"} previous: {mark.PreviousFile ?? "-"}");
        Changed();
        BugMarked?.Invoke();
    }

    // Pause while the computer is locked, asleep or without its monitor -------------------------

    /// <summary>The system reports a reason to hold the recording (the screen was locked, the computer goes to sleep…).</summary>
    public void Pause(PauseReason reason)
    {
        if (reason == PauseReason.SystemSleep) sleepSignalAt = Now;
        if (!pauseReasons.Add(reason)) return;
        if (State == RecorderState.Recording)
        {
            PauseNow();
        }
        else if (State == RecorderState.Paused)
        {
            PauseText = PauseReasonsText();
            Changed();
        }
    }

    private void PauseNow()
    {
        if (session is not { } paused) return;
        State = RecorderState.Paused;
        PauseText = PauseReasonsText();
        paused.MarkInactive(Now);
        Elapsed = paused.Accumulated;
        AppLog.Info($"Paused: {PauseText}");
        Changed();
        Enqueue(async () =>
        {
            if (paused.Engine is { } engine) await engine.StopStreamAsync();
        });
    }

    /// <summary>The reason is gone (unlocked, awake…). The recording goes on once no reason is left.</summary>
    public void Resume(PauseReason reason)
    {
        if (!pauseReasons.Remove(reason) || State != RecorderState.Paused) return;
        PauseText = PauseReasonsText();
        Changed();
        if (pauseReasons.Count > 0) return;
        Enqueue(async () =>
        {
            await environment.Delay(ResumeDelay);
            if (State != RecorderState.Paused || pauseReasons.Count > 0 || session is not { } resumed) return;
            try
            {
                await StartStreamAsync(resumed);
            }
            catch (DisplayMissingException)
            {
                // Unlocked, but the monitor is not back yet: wait for it rather than give up.
                Pause(PauseReason.DisplayMissing);
                return;
            }
            catch (Exception error)
            {
                AppLog.Error("Resume failed", error);
                Stop($"Не удалось продолжить запись после паузы: {error.Message}");
                return;
            }
            State = RecorderState.Recording;
            PauseText = null;
            resumed.ActiveSince = Now;
            AppLog.Info("Resumed");
            Changed();
        });
    }

    private string? PauseReasonsText()
    {
        var text = string.Join(", ", Enum.GetValues<PauseReason>().Where(pauseReasons.Contains).Select(reason => reason.Text()));
        return text.Length == 0 ? null : text;
    }

    // Monitors ----------------------------------------------------------------------------------

    /// <summary>Windows reports that monitors were plugged, unplugged, rearranged or changed resolution.</summary>
    public void DisplaysChanged()
    {
        var change = ++displayChanges;
        _ = SettleAsync();

        async Task SettleAsync()
        {
            await environment.Delay(DisplaySettleDelay);
            // Only the last report of a burst is acted upon.
            if (change == displayChanges) EvaluateDisplays();
        }
    }

    private void EvaluateDisplays()
    {
        if (session is not { } current || State is not (RecorderState.Recording or RecorderState.Paused)) return;
        var now = Now;
        lastDisplayPoll = now;
        ResolvedRegion? resolved;
        try
        {
            resolved = current.Region.Resolve(platform.Displays());
        }
        catch (Exception error)
        {
            AppLog.Error("Cannot list monitors", error);
            return;
        }

        if (resolved is null)
        {
            if (State == RecorderState.Recording)
            {
                Pause(PauseReason.DisplayMissing);
            }
            else if (pauseReasons.Count == 1 && pauseReasons.Contains(PauseReason.DisplayMissing))
            {
                displayMissingSince ??= now;
                if (now - displayMissingSince >= DisplayGrace)
                {
                    Stop($"Экран «{current.Region.DisplayName}» отключён — запись остановлена.");
                }
            }
            else
            {
                // Locked or asleep: monitors are expected to be off. The wait starts once that is over.
                displayMissingSince = null;
            }
            return;
        }

        displayMissingSince = null;
        if (pauseReasons.Contains(PauseReason.DisplayMissing))
        {
            Resume(PauseReason.DisplayMissing);
        }
        else if (resolved != current.Resolved)
        {
            if (State == RecorderState.Recording)
            {
                RestartForChangedDisplay(current);
            }
            else
            {
                // Paused: only the frame has to move; the capture finds the monitor when it resumes.
                current.Resolved = resolved;
                SessionRegion = resolved;
                Changed();
            }
        }
    }

    /// <summary>The monitor moved on the desktop or changed its resolution: the capture has to be set up anew.</summary>
    private void RestartForChangedDisplay(Session current)
    {
        Enqueue(async () =>
        {
            if (State != RecorderState.Recording || session != current || current.Engine is not { } engine) return;
            AppLog.Info("Monitors changed: restarting the capture");
            await engine.StopStreamAsync();
            await RestartStreamAsync(current);
        });
    }

    // Problems during recording -----------------------------------------------------------------

    private void StreamStopped(IRecordingEngine engine, Exception error)
    {
        if (State != RecorderState.Recording || session is not { } current || current.Engine != engine) return;
        StreamFailed(current, error);
    }

    /// <summary>
    /// The capture broke. It is started again, a few times; a capture that keeps breaking stops
    /// the recording, with the reason on screen.
    /// </summary>
    private void StreamFailed(Session current, Exception error)
    {
        AppLog.Error("Capture stopped", error);
        var now = Now;
        if (now - lastRestart > RestartWindow) restartAttempts = 0;
        restartAttempts++;
        if (restartAttempts > MaxRestarts)
        {
            Stop($"Запись прервалась: {error.Message}");
            return;
        }
        lastRestart = now;
        Enqueue(async () =>
        {
            await environment.Delay(RestartDelay);
            if (State != RecorderState.Recording || session != current) return;
            await RestartStreamAsync(current);
        });
    }

    private async Task RestartStreamAsync(Session current)
    {
        try
        {
            await StartStreamAsync(current);
            AppLog.Info("Capture restarted");
            Changed();
        }
        catch (DisplayMissingException)
        {
            Pause(PauseReason.DisplayMissing);
        }
        catch (Exception error)
        {
            StreamFailed(current, error);
        }
    }

    private void WriterFailed(Exception error)
    {
        AppLog.Error("Writer failed", error);
        Stop($"Ошибка записи файла: {error.Message}");
    }

    private void SegmentFinished(SegmentedVideoWriter.Segment finished)
    {
        // The last file of a session arrives after the session object is gone: go by the folder.
        if (SessionFolder is null || !string.Equals(Path.GetDirectoryName(finished.Path), SessionFolder, StringComparison.OrdinalIgnoreCase)) return;
        FilesWritten++;
        BytesWritten += finished.Bytes;
        Changed();
    }

    // Once a second -----------------------------------------------------------------------------

    /// <summary>
    /// Call about once a second, recording or not: moves the session clock, waits for a missing
    /// monitor, and every half a minute looks at the free disk space and at old recordings to delete.
    /// </summary>
    public void Tick()
    {
        var now = Now;
        if (session is { } current)
        {
            var elapsed = current.TotalActive(now);
            if ((long)elapsed.TotalSeconds != (long)Elapsed.TotalSeconds)
            {
                Elapsed = elapsed;
                Changed();
            }
        }
        if (pauseReasons.Contains(PauseReason.DisplayMissing) && now - lastDisplayPoll >= DisplayPollInterval) EvaluateDisplays();
        if (now - lastHousekeeping >= HousekeepingInterval) Housekeeping(now);
    }

    private void Housekeeping(DateTime now)
    {
        lastHousekeeping = now;
        if (session is { } current && State != RecorderState.Stopping && FreeSpace(current.Root) is { } free && free < MinimumFreeBytes)
        {
            Stop("На диске осталось меньше 2 ГБ — запись остановлена.");
        }
        // A missed message from Windows must not leave the recording paused forever, nor let it
        // record the lock screen all night. The lock state can be asked; and a program that has
        // been running for half a minute since "going to sleep" is on a computer that is awake.
        var locked = IsLocked();
        if (locked == false) lockAnswerTrusted = true;
        if (pauseReasons.Contains(PauseReason.ScreenLocked) && locked == false) Resume(PauseReason.ScreenLocked);
        // "Locked" is believed only from a system that has already said "not locked": an answer
        // that is always "locked" would otherwise hold the recording for good.
        else if (State == RecorderState.Recording && locked == true && lockAnswerTrusted) Pause(PauseReason.ScreenLocked);
        if (pauseReasons.Contains(PauseReason.SystemSleep) && now - sleepSignalAt >= HousekeepingInterval) Resume(PauseReason.SystemSleep);
        if (now - lastCleanup >= CleanupInterval) RunCleanup();
    }

    /// <summary>Deletes session folders older than the retention period, in the background.</summary>
    private void RunCleanup()
    {
        lastCleanup = Now;
        if (!settings.AutoDeleteEnabled || settings.OutputFolderPath is not { } root) return;
        var days = settings.RetentionDays;
        var active = session?.Folder;
        var now = Now;
        environment.Background(() =>
        {
            try
            {
                foreach (var removed in RetentionCleaner.RemoveExpiredSessions(root, days, now, active))
                {
                    AppLog.Info($"Deleted expired session: {Path.GetFileName(removed)}");
                }
            }
            catch (Exception error)
            {
                AppLog.Error("Cleanup failed", error);
            }
        });
    }

    // Helpers -----------------------------------------------------------------------------------

    private long? FreeSpace(string folder)
    {
        try
        {
            return platform.FreeSpace(folder);
        }
        catch (Exception error)
        {
            AppLog.Error("Cannot read free disk space", error);
            return null;
        }
    }

    private bool? IsLocked()
    {
        try
        {
            return platform.IsSessionLocked();
        }
        catch (Exception error)
        {
            AppLog.Error("Cannot read the lock state", error);
            return null;
        }
    }

    private void Enqueue(Func<Task> operation)
    {
        lastOperation = RunAfter(lastOperation, operation);
    }

    private static async Task RunAfter(Task previous, Func<Task> operation)
    {
        await previous;
        try
        {
            await operation();
        }
        catch (Exception error)
        {
            // Operations handle their own failures; this keeps the queue alive if one did not.
            AppLog.Error("Recorder operation failed", error);
        }
    }

    private void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    private static string FolderName(string path) =>
        Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } name ? name : path;

    /// <summary>Whether a file can be created in the folder: the only test that works for network drives and protected folders alike.</summary>
    private static bool IsWritable(string folder)
    {
        var probe = Path.Combine(folder, $".qa-recorder-{Guid.NewGuid():N}.tmp");
        try
        {
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
