using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using QARecorder.Check;
using QARecorder.Core;
using QARecorder.Core.Mp4;
using QARecorder.Core.Video;
using QARecorder.SelfTest;
using QARecorder.Win;

// QARecorderCheck.exe — checks the recording engine on a real Windows computer.
//
//   QARecorderCheck                 everything: core, encoder, crash safety, 15 s of screen recording,
//                                   a session with a pause, the interface
//   QARecorderCheck day             a short session run by the application's own controller: pause, resume, bug mark
//   QARecorderCheck ui              the interface of QARecorder.exe lying next to this program
//   QARecorderCheck monitors        list the monitors
//   QARecorderCheck selftest        everything that needs no screen
//   QARecorderCheck record [--seconds 30] [--monitor 2] [--area x,y,width,height] [--fps 10]
//                          [--native] [--quality economy|standard|high] [--no-cursor]
//                          [--segment 60] [--bug-at 5]
//   … --out <folder>                where to put the videos and the report (default: a new folder on the Desktop)

try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch (IOException)
{
    // No console to configure (output redirected into a file): the report is UTF-8 anyway.
}
Displays.EnablePerMonitorDpiAwareness();

if (args is ["--crash-child", var crashFolder])
{
    CrashChild(crashFolder);
    return 0;
}

var command = args.FirstOrDefault(argument => !argument.StartsWith('-')) ?? "all";
var interactive = args.Length == 0 && !Console.IsInputRedirected;
var problems = 0;
const string Pass = "[ok]";
const string Fail = "[ОШИБКА]";
var referenceDate = new DateTime(2026, 9, 26, 10, 0, 0, DateTimeKind.Local);

var output = Option("--out") ?? Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) is { Length: > 0 } desktop ? desktop : Path.GetTempPath(),
    $"QA Recorder проверка {DateTime.Now:yyyy-MM-dd_HH-mm-ss}");
Directory.CreateDirectory(output);
var reportPath = Path.Combine(output, "отчёт.txt");
using var report = new StreamWriter(reportPath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true)) { AutoFlush = true };
Console.SetOut(new Tee(Console.Out, report));

var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
Console.WriteLine($"QA Recorder {version} — проверка записи на Windows");
Console.WriteLine($"{RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}), процессоров: {Environment.ProcessorCount}, "
                  + $".NET {Environment.Version}, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
Console.WriteLine($"Папка с результатами: {output}");

switch (command)
{
    case "monitors":
        await Part("Мониторы", Monitors);
        break;
    case "selftest":
        await Part("Часть 1. Ядро записи (то же, что проверяется на Mac)", Core);
        await Part("Часть 2. Кодировщик H.264: размер и скорость", EncoderSizes);
        await Part("Часть 3. Нарезка на файлы настоящим кодировщиком", Segments);
        await Part("Часть 4. Аварийное завершение", Crash);
        break;
    case "record":
        await Part("Запись экрана", Record);
        break;
    case "day":
        await Part("Сессия с паузой", DayPart);
        break;
    case "ui":
        await Part("Интерфейс приложения", Interface);
        break;
    default:
        await Part("Часть 1. Ядро записи (то же, что проверяется на Mac)", Core);
        await Part("Часть 2. Кодировщик H.264: размер и скорость", EncoderSizes);
        await Part("Часть 3. Нарезка на файлы настоящим кодировщиком", Segments);
        await Part("Часть 4. Аварийное завершение", Crash);
        await Part("Часть 5. Мониторы", Monitors);
        await Part("Часть 6. Запись экрана", Capture);
        await Part("Часть 7. Сессия с паузой (как при блокировке экрана)", DayPart);
        await Part("Часть 8. Интерфейс приложения", Interface);
        break;
}

Console.WriteLine();
Console.WriteLine(problems == 0 ? "ИТОГ: все проверки пройдены." : $"ИТОГ: проблем: {problems}. Они отмечены словом {Fail}.");
Console.WriteLine($"Отчёт: {reportPath}");
if (command is "all" or "record" or "day")
{
    Console.WriteLine("Откройте видео из папки в проигрывателе и посмотрите: картинка чёткая, цвета правильные, курсор на месте.");
}
if (interactive)
{
    Console.WriteLine("Нажмите Enter, чтобы закрыть окно.");
    Console.ReadLine();
}
return problems == 0 ? 0 : 1;

// ---------------------------------------------------------------------------------------------

async Task Part(string title, Func<Task> body)
{
    Console.WriteLine();
    Console.WriteLine(title);
    try
    {
        await body();
    }
    catch (Exception error)
    {
        problems++;
        // The whole chain and the stack: this report is all there is to debug from.
        Console.WriteLine($"  {Fail} проверка прервалась:");
        for (var inner = error; inner is not null; inner = inner.InnerException)
        {
            Console.WriteLine($"    {inner.GetType().FullName}: {inner.Message} (0x{inner.HResult:X8})");
        }
        Console.WriteLine(error.StackTrace);
    }
}

void Check(bool condition, string message)
{
    if (!condition) problems++;
    Console.WriteLine($"  {(condition ? Pass : Fail)} {message}");
}

string? Option(string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

double Number(string name, double fallback) =>
    double.TryParse(Option(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : fallback;

static TimeSpan T(double seconds) => TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

string Folder(string name)
{
    var path = Path.Combine(output, name);
    Directory.CreateDirectory(path);
    return path;
}

static string[] Mp4Files(string folder) =>
    Directory.GetFiles(folder, "*.mp4").Order(StringComparer.Ordinal).ToArray();

static string Describe(Mp4Report file) =>
    $"{(file.IsComplete ? "обычный MP4" : "оборванный файл")}, {file.Width}×{file.Height}, кадров {file.Frames}, ключевых {file.Keyframes}, "
    + $"{file.Duration.TotalSeconds:0.00} с{(file.Problems.Count > 0 ? " — " + string.Join("; ", file.Problems) : "")}";

SegmentedVideoWriter RealWriter(string folder, EncoderSettings encoder, double segmentSeconds, MediaFoundationEncoders encoders,
                                List<SegmentedVideoWriter.Segment> files, List<Exception> errors) =>
    new(new SegmentedVideoWriter.Configuration
        {
            Directory = folder, Title = "Проверка", Encoder = encoder, SegmentDuration = TimeSpan.FromSeconds(segmentSeconds),
            WaitForEncoder = true, KeepAliveInterval = TimeSpan.FromSeconds(5),
        },
        new H264SegmentEncoderFactory(encoders), TimeSpan.Zero, referenceDate)
    {
        OnSegmentFinished = segment => { lock (files) files.Add(segment); },
        OnFailure = error => { lock (errors) errors.Add(error); },
    };

void ReportErrors(List<Exception> errors)
{
    Check(errors.Count == 0, errors.Count == 0 ? "ошибок записи нет" : $"ошибки записи: {errors.Count}");
    foreach (var error in errors)
    {
        Console.WriteLine($"      {error.GetType().Name}: {error.Message}");
        if (error.InnerException is { } inner) Console.WriteLine($"      ← {inner.GetType().Name}: {inner.Message} (0x{inner.HResult:X8})");
    }
}

// Part 1 ------------------------------------------------------------------------------------------

async Task Core()
{
    problems += await CoreSelfTest.RunAsync([]);
    problems += await AppSelfTest.RunAsync();
}

// Part 2 ------------------------------------------------------------------------------------------

async Task EncoderSizes()
{
    // A minute of "QA work" at 1440×900, 10 frames a second: typing, a blinking caret, two page
    // switches, five seconds of scrolling. The same scenario the macOS self-test measures.
    foreach (var quality in Enum.GetValues<QualityPreset>())
    {
        var folder = Folder($"размер-{quality}");
        var encoder = EncoderSettings.ForQuality(1440, 900, 10, quality);
        var encoders = new MediaFoundationEncoders();
        var files = new List<SegmentedVideoWriter.Segment>();
        var errors = new List<Exception>();
        var writer = RealWriter(folder, encoder, 60, encoders, files, errors);
        var screen = new SyntheticScreen(1440, 900);
        var encoding = new Stopwatch();
        var encoded = 0;
        var lastState = "";
        for (var step = 0; step < 600; step++)
        {
            var clock = step / 10.0;
            var page = clock < 20 ? 0 : clock < 40 ? 1 : 2;
            var scroll = clock is >= 45 and < 50 ? (int)((clock - 45) * 10) * 20 : clock >= 50 ? 1000 : 0;
            var typed = clock is >= 5 and < 15 ? (int)((clock - 5) * 5) : clock >= 15 ? 50 : 0;
            var caret = (int)(clock * 2) % 2 == 0;
            // Windows delivers a frame only when the picture changed.
            var state = $"{page}-{scroll}-{typed}-{caret}";
            if (state != lastState)
            {
                var frame = screen.Frame(page, scroll, typed, caret);
                encoding.Start();
                writer.Append(frame, T(clock));
                encoding.Stop();
                encoded++;
                lastState = state;
            }
            if (step % 5 == 0) writer.Tick(T(clock));
        }
        writer.CloseSegment(T(60));
        await writer.WhenIdleAsync();

        if (quality == QualityPreset.Economy) Console.WriteLine($"  кодировщик: {encoders.LastEncoderDescription}");
        var bytes = files.FirstOrDefault()?.Bytes ?? 0;
        var perHour = bytes * 60 / 1_000_000.0;
        Console.WriteLine($"  {quality}: {bytes / 1_000_000.0:0.00} МБ за минуту → ≈ {perHour:0} МБ в час "
                          + $"(оценка в настройках: до {encoder.MegabytesPerHour:0} МБ/ч), сжатие {encoding.Elapsed.TotalMilliseconds / Math.Max(encoded, 1):0.0} мс на кадр");
        ReportErrors(errors);
        var file = Mp4Files(folder).FirstOrDefault();
        var inspected = file is null ? null : Mp4Inspector.Inspect(file);
        Check(inspected is { IsComplete: true, IsSound: true, Width: 1440, Height: 900 } && Math.Abs(inspected.Duration.TotalSeconds - 60) < 0.01,
              $"файл цел: {(inspected is null ? "файла нет" : Describe(inspected))}");
        Check(bytes > 0 && perHour <= encoder.MegabytesPerHour * 1.5, "размер файла в пределах оценки");
    }

    // Is the software encoder fast enough for a 4K monitor recorded pixel for pixel?
    {
        var folder = Folder("скорость-4K");
        var encoder = EncoderSettings.ForQuality(3840, 2160, 10, QualityPreset.Standard);
        var files = new List<SegmentedVideoWriter.Segment>();
        var errors = new List<Exception>();
        var writer = RealWriter(folder, encoder, 60, new MediaFoundationEncoders(), files, errors);
        var screen = new SyntheticScreen(3840, 2160);
        var encoding = new Stopwatch();
        for (var step = 0; step < 50; step++)
        {
            var frame = screen.Frame(step / 20, typed: step);
            encoding.Start();
            writer.Append(frame, T(step / 10.0));
            encoding.Stop();
        }
        writer.CloseSegment(T(5));
        await writer.WhenIdleAsync();
        var perFrame = encoding.Elapsed.TotalMilliseconds / 50;
        Console.WriteLine($"  4K (3840×2160): сжатие {perFrame:0.0} мс на кадр — при 10 к/с это {perFrame / 10:0} % одного ядра процессора");
        ReportErrors(errors);
        var file = Mp4Files(folder).FirstOrDefault();
        Check(file is not null && Mp4Inspector.Inspect(file) is { IsComplete: true, IsSound: true, Frames: 50 }, "файл 4K цел");
    }
}

// Part 3 ------------------------------------------------------------------------------------------

async Task Segments()
{
    var folder = Folder("нарезка");
    var encoder = EncoderSettings.ForQuality(640, 400, 10, QualityPreset.Standard);
    var files = new List<SegmentedVideoWriter.Segment>();
    var errors = new List<Exception>();
    var writer = RealWriter(folder, encoder, 10, new MediaFoundationEncoders(), files, errors);
    var screen = new SyntheticScreen(640, 400);
    SegmentedVideoWriter.BugMark mark = default;
    // 35 seconds of typing cut into 10-second files; "bug here" 2 s into the second file.
    for (var step = 0; step < 350; step++)
    {
        var clock = step / 10.0;
        writer.Append(screen.Frame(step / 70, typed: step % 50), T(clock));
        if (step % 5 == 0) writer.Tick(T(clock));
        if (step == 120) mark = writer.MarkBug(T(clock));
    }
    writer.CloseSegment(T(35));
    await writer.WhenIdleAsync();

    string Name(int index, double start, bool bug) =>
        $"Проверка_{FileNaming.Timestamp(referenceDate.AddSeconds(start))}_{index:D3}{(bug ? FileNaming.BugSuffix : "")}.mp4";
    (string Name, double Duration, int Frames)[] expected =
    [
        (Name(1, 0, true), 10, 100), (Name(2, 10, true), 10, 100), (Name(3, 20, false), 10, 100), (Name(4, 30, false), 5, 50),
    ];
    ReportErrors(errors);
    var names = Mp4Files(folder).Select(Path.GetFileName).ToArray();
    Check(names.SequenceEqual(expected.Select(want => want.Name)), $"файлы: {string.Join(", ", names)}");
    Check(mark == new SegmentedVideoWriter.BugMark(Name(2, 10, true), Name(1, 0, true)), "отметка бага в начале файла пометила и предыдущий файл");
    foreach (var want in expected.Where(want => names.Contains(want.Name)))
    {
        var inspected = Mp4Inspector.Inspect(Path.Combine(folder, want.Name));
        Check(inspected is { IsComplete: true, IsSound: true } && inspected.Frames == want.Frames
              && Math.Abs(inspected.Duration.TotalSeconds - want.Duration) < 0.01,
              $"  {want.Name}: {Describe(inspected)} (ждём кадров {want.Frames}, {want.Duration} с)");
    }
}

// Part 4 ------------------------------------------------------------------------------------------

async Task Crash()
{
    var folder = Folder("сбой");
    // A copy of this program writes 22 seconds of video and is killed without warning.
    using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["--crash-child", folder])
    {
        RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
    })!;
    var ready = false;
    var reading = Task.Run(() =>
    {
        while (child.StandardOutput.ReadLine() is { } line)
        {
            if (line.Contains("READY"))
            {
                ready = true;
                return;
            }
        }
    });
    await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(120)));
    child.Kill();
    await child.WaitForExitAsync();
    Check(ready, "запись шла, когда процесс был убит");

    var files = Mp4Files(folder);
    Check(files.Length == 1, $"после сбоя остался 1 файл (осталось {files.Length})");
    if (files.Length > 0)
    {
        var inspected = Mp4Inspector.Inspect(files[0]);
        Check(inspected is { IsComplete: false, IsSound: true } && inspected.Frames >= 150 && inspected.Duration.TotalSeconds >= 15,
              $"файл читается: {Describe(inspected)} из 22 записанных секунд");
        Console.WriteLine("  Откройте этот файл в проигрывателе: он должен показать первые 15–20 секунд.");
    }
}

static void CrashChild(string folder)
{
    var encoder = EncoderSettings.ForQuality(640, 400, 10, QualityPreset.Standard);
    var writer = new SegmentedVideoWriter(
        new SegmentedVideoWriter.Configuration
        {
            Directory = folder, Title = "Сбой", Encoder = encoder, SegmentDuration = TimeSpan.FromSeconds(60), WaitForEncoder = true,
        },
        new H264SegmentEncoderFactory(new MediaFoundationEncoders()), TimeSpan.Zero);
    var screen = new SyntheticScreen(640, 400);
    for (var step = 0; step < 220; step++)
    {
        writer.Append(screen.Frame(step / 50, typed: step % 40), T(step / 10.0));
    }
    Console.WriteLine(writer.HasFailed ? "FAILED" : "READY");
    Console.Out.Flush();
    Thread.Sleep(Timeout.Infinite);
}

// Part 5 ------------------------------------------------------------------------------------------

Task Monitors()
{
    var displays = Displays.All();
    Check(displays.Count > 0, $"найдено мониторов: {displays.Count}");
    for (var i = 0; i < displays.Count; i++)
    {
        var display = displays[i];
        Console.WriteLine($"  {i + 1}. «{display.Name}»{(display.IsPrimary ? " (основной)" : "")}: {display.Width}×{display.Height} "
                          + $"в точке ({display.X}, {display.Y}), масштаб {display.Scaling * 100:0} %");
        Console.WriteLine($"     id: {display.Id}");
    }
    return Task.CompletedTask;
}

// Part 6 ------------------------------------------------------------------------------------------

async Task Capture()
{
    var display = Displays.Primary() ?? throw new InvalidOperationException("Мониторы не найдены.");
    Console.WriteLine("  Идёт запись основного монитора, 10 секунд. Подвигайте мышью, откройте какое-нибудь окно.");
    var whole = await ScreenRecording.RunAsync(Folder("экран"), new RecordingOptions
    {
        Display = display, Seconds = 10, BugAtSeconds = 5, Title = "Весь экран",
    }, Dots);
    Console.WriteLine();
    Summarize(whole, 10, expectBug: true);

    // A selected area, every screen pixel, 30 frames a second: the heaviest mode.
    var area = new PixelRect(Math.Min(100, display.Width / 10), Math.Min(100, display.Height / 10),
                             Math.Min(800, display.Width / 2), Math.Min(600, display.Height / 2));
    Console.WriteLine($"  Идёт запись области {area.Width}×{area.Height} в точке ({area.X}, {area.Y}), 5 секунд, 30 к/с, без курсора.");
    var part = await ScreenRecording.RunAsync(Folder("экран"), new RecordingOptions
    {
        Display = display, Area = area, Scale = CaptureScale.Native, Fps = 30, ShowsCursor = false, Seconds = 5, Title = "Область",
    }, Dots);
    Console.WriteLine();
    Summarize(part, 5, expectBug: false);
    Check(part.Encoder.Width == (area.Width & ~1) && part.Encoder.Height == (area.Height & ~1), "размер кадра равен выбранной области");
}

async Task Record()
{
    var displays = Displays.All();
    var number = (int)Number("--monitor", 1);
    if (number < 1 || number > displays.Count) throw new ArgumentException($"Монитора {number} нет. Подключено мониторов: {displays.Count}.");
    PixelRect? area = null;
    if (Option("--area")?.Split(',').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray() is [var x, var y, var w, var h])
    {
        area = new PixelRect(x, y, w, h);
    }
    var seconds = Number("--seconds", 30);
    var options = new RecordingOptions
    {
        Display = displays[number - 1], Area = area, Seconds = seconds,
        Scale = args.Contains("--native") ? CaptureScale.Native : CaptureScale.Standard,
        Quality = Enum.TryParse<QualityPreset>(Option("--quality"), ignoreCase: true, out var quality) ? quality : QualityPreset.Standard,
        Fps = (int)Number("--fps", 10), ShowsCursor = !args.Contains("--no-cursor"),
        SegmentSeconds = Number("--segment", 60),
        BugAtSeconds = Option("--bug-at") is null ? null : Number("--bug-at", 0), Title = "Запись",
    };
    Console.WriteLine($"  Идёт запись монитора «{options.Display.Name}», {seconds:0} с.");
    var result = await ScreenRecording.RunAsync(output, options, Dots);
    Console.WriteLine();
    Summarize(result, seconds, expectBug: options.BugAtSeconds is not null);
}

// Part 7 ------------------------------------------------------------------------------------------

// The recording controller expects to live on one thread, as it does in the application.
Task DayPart()
{
    SingleThread.Run(Day);
    return Task.CompletedTask;
}

/// <summary>
/// A short session run by the same controller as in the application, on the real capture: start,
/// a pause as if the display went off, resume, a bug mark, stop. What cannot be done from here
/// (locking the screen, sleep, unplugging a monitor) is in the manual list in README.
/// </summary>
async Task Day()
{
    var context = SynchronizationContext.Current!;
    var root = Folder("день");
    var platform = new WindowsRecordingPlatform();

    var free = platform.FreeSpace(root);
    Check(free is > 0, $"свободное место на диске с результатами: {(free is { } bytes ? $"{bytes / 1e9:0.0} ГБ" : "узнать не удалось")}");
    var locked = platform.IsSessionLocked();
    Check(locked == false, $"Windows отвечает, заблокирован ли экран: {locked switch { true => "заблокирован", false => "не заблокирован", null => "ответа нет" }}");

    var settings = new RecorderSettings { Title = "Сессия с паузой", OutputFolderPath = root, AutoDeleteEnabled = false };
    var recorder = new RecorderController(settings, platform, new RecorderEnvironment { Post = action => context.Post(_ => action(), null) });
    var notices = new List<string>();
    recorder.Notified += (_, text) => notices.Add(text);

    async Task Run(double seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            recorder.Tick();
            Dots(0);
            await Task.Delay(200);
        }
    }

    Console.WriteLine("  Идёт запись основного монитора с паузой посередине, около 12 секунд.");
    recorder.Start();
    for (var i = 0; i < 50 && recorder.State == RecorderState.Starting; i++) await Task.Delay(100);
    if (recorder.State != RecorderState.Recording)
    {
        Check(false, $"запись не началась: {recorder.Message ?? recorder.StatusText}");
        return;
    }
    await Run(3);
    recorder.Pause(PauseReason.DisplaySleep);
    await Run(2);
    var paused = recorder is { State: RecorderState.Paused, FilesWritten: 1 };
    var pausedText = recorder.StatusText;
    recorder.Resume(PauseReason.DisplaySleep);
    await Run(4.5);
    var resumed = recorder.State == RecorderState.Recording;
    recorder.DisplaysChanged();
    recorder.MarkBug();
    await Run(2.5);
    var steady = recorder.State == RecorderState.Recording;
    await recorder.StopAndWaitAsync();
    await Task.Delay(300);
    Console.WriteLine();

    Check(paused, $"пауза: «{pausedText}», файл, который писался, закрыт");
    Check(resumed, "после паузы запись продолжилась сама");
    Check(steady && recorder.BugsMarked == 1, $"сообщение о мониторах без перемен запись не трогает; отметок «здесь баг»: {recorder.BugsMarked}");
    Check(recorder is { State: RecorderState.Idle, Message: null } && notices.Count == 0,
          $"запись остановлена без замечаний{(recorder.Message is { } message ? $": {message}" : "")}{string.Concat(notices.Select(notice => $"; уведомление: {notice}"))}");
    Console.WriteLine($"  кодировщик: {platform.LastEncoderDescription}");

    var files = recorder.SessionFolder is { } session && Directory.Exists(session) ? Mp4Files(session) : [];
    double total = 0;
    var sound = files.Length > 0;
    foreach (var file in files)
    {
        var inspected = Mp4Inspector.Inspect(file);
        total += inspected.Duration.TotalSeconds;
        sound &= inspected is { IsComplete: true, IsSound: true };
        Console.WriteLine($"    {Path.GetFileName(file)}: {Describe(inspected)}");
    }
    Check(files.Length == 2 && recorder.FilesWritten == 2, $"файлов в сессии: {files.Length} (ждём 2: до паузы и после), приложение насчитало {recorder.FilesWritten}");
    Check(sound, "оба файла целы");
    // The mark was made in the first half a minute of the second file, so the file before it is marked too.
    Check(files.Length > 0 && files.All(file => Path.GetFileNameWithoutExtension(file).EndsWith(FileNaming.BugSuffix, StringComparison.Ordinal)),
          "отметка «здесь баг» стоит на файле с этим моментом и на предыдущем");
    Check(Math.Abs(total - recorder.Elapsed.TotalSeconds) < 1.5 && total is > 6 and < 10.5,
          $"записано {total:0.0} с видео, приложение показывает {recorder.Elapsed.TotalSeconds:0.0} с (ждём около 8,5: пауза в счёт не идёт)");
}

// Part 8 ------------------------------------------------------------------------------------------

async Task Interface()
{
    // The application checks its own interface: it shows every window for a moment and writes down what it saw.
    var application = Path.Combine(AppContext.BaseDirectory, "QARecorder.exe");
    if (!File.Exists(application))
    {
        Console.WriteLine("  Рядом с этой программой нет QARecorder.exe — проверка интерфейса пропущена.");
        return;
    }
    var folder = Folder("интерфейс");
    Console.WriteLine("  На несколько секунд появятся окно QA Recorder, красная рамка, уведомление и затемнение экрана. Ничего не нажимайте.");
    using var process = Process.Start(new ProcessStartInfo(application, ["--check", folder]) { UseShellExecute = false })!;
    var exited = await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(90)));
    if (!process.HasExited)
    {
        process.Kill();
        Check(false, "проверка интерфейса не завершилась за 90 секунд и была остановлена");
    }
    var reportFile = Path.Combine(folder, "интерфейс.txt");
    if (!File.Exists(reportFile))
    {
        Check(false, $"QARecorder.exe не оставил отчёта (код завершения {(process.HasExited ? process.ExitCode : -1)}). "
                     + @"Посмотрите файл %LocalAppData%\QA Recorder\log.txt");
        return;
    }
    foreach (var line in File.ReadAllLines(reportFile))
    {
        if (line.StartsWith(Fail, StringComparison.Ordinal)) problems++;
        Console.WriteLine($"  {line}");
    }
    Console.WriteLine($"  Картинки окон лежат в папке «{Path.GetFileName(folder)}».");
}

// Dots on the console show progress and, usefully, keep changing the screen being recorded.
void Dots(double elapsed) => Console.Error.Write(".");

void Summarize(RecordingResult result, double seconds, bool expectBug)
{
    Console.WriteLine($"  захват: {result.CaptureDescription}");
    Console.WriteLine($"  кодировщик: {result.EncoderDescription}");
    Console.WriteLine($"  кадр {result.Encoder.Width}×{result.Encoder.Height}, {result.Encoder.Fps} к/с, {result.Encoder.Bitrate / 1000} кбит/с; "
                      + $"пропущено кадров: {result.DroppedFrames}");
    ReportErrors(result.Errors.ToList());
    Check(result.Files.Count > 0, $"записано файлов: {result.Files.Count}, папка «{Path.GetFileName(result.Folder)}»");
    double total = 0;
    var frames = 0;
    var sound = true;
    foreach (var segment in result.Files)
    {
        var inspected = Mp4Inspector.Inspect(segment.Path);
        total += inspected.Duration.TotalSeconds;
        frames += inspected.Frames;
        sound &= inspected is { IsComplete: true, IsSound: true } && inspected.Width == result.Encoder.Width && inspected.Height == result.Encoder.Height;
        Console.WriteLine($"    {Path.GetFileName(segment.Path)}: {Describe(inspected)}, {segment.Bytes / 1000.0:0} КБ");
    }
    Check(sound, "все файлы целы и нужного размера кадра");
    Check(Math.Abs(total - seconds) < 1.5, $"длительность записи {total:0.0} с (ждём около {seconds:0})");
    Check(frames >= 3, $"кадров записано: {frames}");
    if (expectBug)
    {
        Check(result.Bug is { IsEmpty: false } && result.Files.Any(file => file.IsBug),
              $"отметка «здесь баг»: {result.Bug?.CurrentFile ?? result.Bug?.PreviousFile ?? "не поставлена"}");
    }
}

/// <summary>Writes everything both to the console and to the report file.</summary>
internal sealed class Tee(TextWriter first, TextWriter second) : TextWriter
{
    public override Encoding Encoding => first.Encoding;

    public override void Write(char value)
    {
        first.Write(value);
        second.Write(value);
    }

    public override void Write(string? value)
    {
        first.Write(value);
        second.Write(value);
    }

    public override void WriteLine(string? value)
    {
        first.WriteLine(value);
        second.WriteLine(value);
    }

    public override void Flush()
    {
        first.Flush();
        second.Flush();
    }
}
