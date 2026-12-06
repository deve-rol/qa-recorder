using System.ComponentModel;

namespace QARecorder.Core;

/// <summary>A system-wide keyboard shortcut: Ctrl+Alt+Shift and a letter.</summary>
/// <param name="Key">The letter, by its key on the keyboard: works in any input language.</param>
public sealed record HotKey(char Key, string Display)
{
    /// <summary>
    /// Three modifiers, like ⌃⌥⌘ on the Mac: no program uses such a shortcut by accident, and
    /// unlike plain Ctrl+Alt it is not AltGr, which types letters on many keyboard layouts.
    /// </summary>
    public static readonly HotKey ToggleRecording = new('R', "Ctrl+Alt+Shift+R");

    public static readonly HotKey MarkBug = new('B', "Ctrl+Alt+Shift+B");
}

/// <summary>Colour of the status dot and of the tray icon.</summary>
public enum StatusKind
{
    Idle,
    Recording,
    Paused,
}

public enum TrayCommand
{
    None,
    ToggleRecording,
    MarkBug,
    SelectRegion,
    OpenFolder,
    ShowWindow,
    Quit,
}

/// <summary>A line of the tray menu; <see cref="Text"/> is <c>null</c> for a separator.</summary>
public sealed record TrayMenuItem(string? Text, bool IsEnabled = true, TrayCommand Command = TrayCommand.None, string? Shortcut = null)
{
    public static readonly TrayMenuItem Separator = new(null, false);

    public bool IsSeparator => Text is null;
}

/// <summary>
/// Everything the main window and the tray menu show, and what their controls change. Holds no
/// interface code, so the texts and the rules (what is enabled when) are checked by the self-test.
/// The window binds to the properties; any change announces "everything changed", which is
/// cheap for a window this small and cannot leave a stale label behind.
/// </summary>
public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly RecorderSettings settings;
    private readonly SettingsStore? store;
    private readonly IRecordingPlatform platform;
    private IReadOnlyList<DisplayInfo> displays = [];
    private bool unsaved;

    public MainViewModel(RecorderSettings settings, SettingsStore? store, RecorderController recorder, IRecordingPlatform platform)
    {
        this.settings = settings;
        this.store = store;
        this.platform = platform;
        Recorder = recorder;
        recorder.PropertyChanged += (_, _) => Raise();
        RefreshDisplays();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public RecorderController Recorder { get; }

    public static IReadOnlyList<int> FrameRates => RecorderSettings.FrameRates;

    // Settings ----------------------------------------------------------------------------------

    public string Title
    {
        get => settings.Title;
        set => Set(settings.Title, value ?? "", updated => settings.Title = updated);
    }

    public string? OutputFolderPath
    {
        get => settings.OutputFolderPath;
        set => Set(settings.OutputFolderPath, string.IsNullOrWhiteSpace(value) ? null : value, updated => settings.OutputFolderPath = updated);
    }

    /// <summary><c>null</c>: nothing chosen, the whole primary monitor is recorded.</summary>
    public CaptureRegion? Region
    {
        get => settings.Region;
        set => Set(settings.Region, value, updated => settings.Region = updated);
    }

    public int SegmentMinutes
    {
        get => settings.SegmentMinutes;
        set => Set(settings.SegmentMinutes, Math.Clamp(value, RecorderSettings.MinSegmentMinutes, RecorderSettings.MaxSegmentMinutes),
                   updated => settings.SegmentMinutes = updated);
    }

    public int Fps
    {
        get => settings.Fps;
        set => Set(settings.Fps, RecorderSettings.FrameRates.Contains(value) ? value : settings.Fps, updated => settings.Fps = updated);
    }

    public CaptureScale Scale
    {
        get => settings.Scale;
        set => Set(settings.Scale, value, updated => settings.Scale = updated);
    }

    public QualityPreset Quality
    {
        get => settings.Quality;
        set => Set(settings.Quality, value, updated => settings.Quality = updated);
    }

    public bool ShowsCursor
    {
        get => settings.ShowsCursor;
        set => Set(settings.ShowsCursor, value, updated => settings.ShowsCursor = updated);
    }

    public bool AutoDeleteEnabled
    {
        get => settings.AutoDeleteEnabled;
        set => Set(settings.AutoDeleteEnabled, value, updated => settings.AutoDeleteEnabled = updated);
    }

    public int RetentionDays
    {
        get => settings.RetentionDays;
        set => Set(settings.RetentionDays, Math.Clamp(value, RecorderSettings.MinRetentionDays, RecorderSettings.MaxRetentionDays),
                   updated => settings.RetentionDays = updated);
    }

    /// <summary>Settings are locked while a recording is on: they apply to a session as a whole.</summary>
    public bool CanEditSettings => !Recorder.IsActive;

    public bool CanEditRetentionDays => CanEditSettings && AutoDeleteEnabled;

    // Session section ---------------------------------------------------------------------------

    public bool IsFolderMissing => settings.OutputFolderPath is null;

    public string FolderText => settings.OutputFolderPath is { } path ? Format.ShortPath(path, 44) : "Не выбрана";

    private CaptureRegion? EffectiveRegion => settings.Region ?? Regions.Default(displays);

    private ResolvedRegion? ResolvedRegion => EffectiveRegion?.Resolve(displays);

    /// <summary>The region cannot be recorded as it is: its text is shown in red.</summary>
    public bool IsRegionProblem => ResolvedRegion is null;

    public string RegionText
    {
        get
        {
            if (EffectiveRegion is not { } region) return "Нет доступных экранов";
            if (region.Resolve(displays) is not { } resolved) return $"Экран «{region.DisplayName}» не подключён";
            return resolved.IsFullScreen
                ? $"Весь экран «{resolved.Display.Name}»"
                : $"{resolved.Area.Width} × {resolved.Area.Height} на «{resolved.Display.Name}»";
        }
    }

    /// <summary>The «Весь экран» button is offered only next to a hand-picked area.</summary>
    public bool CanUseFullScreen => settings.Region is { IsFullScreen: false };

    /// <summary>Back to the whole monitor: the one the area was on, or the primary one.</summary>
    public void UseFullScreen()
    {
        RefreshDisplays();
        var display = settings.Region?.Resolve(displays)?.Display
                      ?? displays.FirstOrDefault(candidate => candidate.IsPrimary) ?? displays.FirstOrDefault();
        Region = display is null ? null : Regions.FullScreen(display);
    }

    /// <summary>The region as it would be recorded right now, for showing a frame around it.</summary>
    public ResolvedRegion? CurrentRegion() => ResolvedRegion;

    public IReadOnlyList<DisplayInfo> Displays => displays;

    /// <summary>Re-reads the monitors: call when Windows reports a change and before choosing a region.</summary>
    public void RefreshDisplays()
    {
        try
        {
            displays = platform.Displays();
        }
        catch (Exception error)
        {
            AppLog.Error("Cannot list monitors", error);
            displays = [];
        }
        Raise();
    }

    // Recording section -------------------------------------------------------------------------

    public string SegmentUnit => Format.Plural(settings.SegmentMinutes, "минута", "минуты", "минут");

    public string RetentionUnit => Format.Plural(settings.RetentionDays, "день", "дня", "дней");

    /// <summary>Picture size and the worst-case file size for the current settings; <c>null</c> without a region.</summary>
    public string? EncoderHint
    {
        get
        {
            if (ResolvedRegion is not { } region) return null;
            var encoder = Regions.EncoderFor(settings, region);
            return $"Кадр {encoder.Width} × {encoder.Height}. Верхний предел — ≈ {Format.Megabytes(encoder.MegabytesPerHour)} "
                   + "в час, если на экране всё время что-то движется. В обычной работе файлы в разы меньше: "
                   + "пока экран не меняется, запись почти ничего не весит.";
        }
    }

    // Footer ------------------------------------------------------------------------------------

    public StatusKind Status => Recorder.State switch
    {
        RecorderState.Idle => StatusKind.Idle,
        RecorderState.Paused => StatusKind.Paused,
        _ => StatusKind.Recording,
    };

    public string StatusText => Recorder.StatusText;

    /// <summary>«0:07:42 · файлов: 7 · 12 МБ · багов: 1»; <c>null</c> before the first recording.</summary>
    public string? DetailsText => Recorder.IsActive || Recorder.FilesWritten > 0
        ? $"{Format.Duration(Recorder.Elapsed)} · файлов: {Recorder.FilesWritten} · {Format.Bytes(Recorder.BytesWritten)}"
          + (Recorder.BugsMarked > 0 ? $" · багов: {Recorder.BugsMarked}" : "")
        : null;

    public string? Message => Recorder.Message;

    public bool IsActive => Recorder.IsActive;

    public string ToggleText => Recorder.IsActive ? "Остановить запись" : "Начать запись";

    public bool CanToggle => Recorder.State switch
    {
        RecorderState.Starting or RecorderState.Stopping => false,
        RecorderState.Idle => settings.OutputFolderPath is not null,
        _ => true,
    };

    public bool CanMarkBug => Recorder.State is RecorderState.Recording or RecorderState.Paused;

    public const string MarkBugText = "Здесь баг";

    public const string MarkBugHelp = "Файл с этим моментом получит в конце имени «_БАГ». "
                                      + "Если файл начался меньше 30 секунд назад, помечается и предыдущий.";

    /// <summary>The session folder if there is one, otherwise the folder for recordings; <c>null</c> if neither exists.</summary>
    public string? FolderToOpen =>
        new[] { Recorder.SessionFolder, settings.OutputFolderPath }.FirstOrDefault(folder => folder is not null && Directory.Exists(folder));

    /// <summary>Set by the application once it has tried to register the shortcuts with Windows.</summary>
    public bool ToggleHotKeyAvailable { get; private set; } = true;

    public bool MarkBugHotKeyAvailable { get; private set; } = true;

    public void SetHotKeyAvailability(bool toggle, bool markBug)
    {
        ToggleHotKeyAvailable = toggle;
        MarkBugHotKeyAvailable = markBug;
        Raise();
    }

    public string FooterHint
    {
        get
        {
            if (settings.OutputFolderPath is null && !Recorder.IsActive) return "Чтобы начать, выберите папку для записей.";
            var toggle = $"{HotKey.ToggleRecording.Display} — начать или остановить запись";
            var bug = $"{HotKey.MarkBug.Display} — «здесь баг»";
            return (ToggleHotKeyAvailable, MarkBugHotKeyAvailable) switch
            {
                (true, true) => $"{toggle},  {bug}. Работают из любой программы.",
                (true, false) => $"{toggle}. Работает из любой программы. Сочетание {HotKey.MarkBug.Display} занято другой программой.",
                (false, true) => $"{bug}. Работает из любой программы. Сочетание {HotKey.ToggleRecording.Display} занято другой программой.",
                _ => $"Сочетания {HotKey.ToggleRecording.Display} и {HotKey.MarkBug.Display} заняты другой программой и не работают.",
            };
        }
    }

    // Tray --------------------------------------------------------------------------------------

    /// <summary>Text under the mouse pointer on the tray icon.</summary>
    public string TrayTooltip => DetailsText is { } details && Recorder.IsActive
        ? $"QA Recorder — {StatusText}\n{details}"
        : $"QA Recorder — {StatusText}";

    public IReadOnlyList<TrayMenuItem> TrayMenu()
    {
        var items = new List<TrayMenuItem> { new(StatusText, false) };
        if (Recorder.IsActive && DetailsText is { } details) items.Add(new TrayMenuItem(details, false));
        items.Add(TrayMenuItem.Separator);
        items.Add(new TrayMenuItem(ToggleText, Recorder.State is not (RecorderState.Starting or RecorderState.Stopping),
                                   TrayCommand.ToggleRecording, ToggleHotKeyAvailable ? HotKey.ToggleRecording.Display : null));
        items.Add(new TrayMenuItem(MarkBugText, CanMarkBug, TrayCommand.MarkBug, MarkBugHotKeyAvailable ? HotKey.MarkBug.Display : null));
        items.Add(new TrayMenuItem("Выбрать область…", !Recorder.IsActive, TrayCommand.SelectRegion));
        items.Add(new TrayMenuItem("Открыть папку записей", FolderToOpen is not null, TrayCommand.OpenFolder));
        items.Add(TrayMenuItem.Separator);
        items.Add(new TrayMenuItem("Настройки и управление…", true, TrayCommand.ShowWindow));
        items.Add(TrayMenuItem.Separator);
        items.Add(new TrayMenuItem("Завершить QA Recorder", true, TrayCommand.Quit));
        return items;
    }

    // Saving ------------------------------------------------------------------------------------

    /// <summary>
    /// Writes the settings to disk if they changed. Called about once a second and on exit, not
    /// on every keystroke in the title field.
    /// </summary>
    public void SaveIfNeeded()
    {
        if (!unsaved) return;
        unsaved = false;
        try
        {
            store?.Save(settings);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AppLog.Error("Cannot save settings", error);
        }
    }

    private void Set<T>(T current, T updated, Action<T> assign)
    {
        if (EqualityComparer<T>.Default.Equals(current, updated))
        {
            // A typed value may have been clamped back to what it was: the field must show that.
            Raise();
            return;
        }
        assign(updated);
        unsaved = true;
        Raise();
    }

    private void Raise() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
}
