using System.Diagnostics;
using QARecorder.Core;
using QARecorder.Core.Mp4;
using QARecorder.Core.Video;
using QARecorder.SelfTest;

namespace QARecorder.SelfTest;

/// <summary>
/// Self-check of RecorderCore on a simulated clock: file cutting, names, bug marks, retention,
/// settings, the MP4 writer, colour conversion. Needs no screen and no Windows; the Windows check
/// tool runs it too, to see the same logic work on a real Windows file system.
/// What needs the real encoder and the real screen lives in RecorderCheck.
/// </summary>
public static class CoreSelfTest
{
    /// <summary>Returns the number of failed checks. <c>--keep &lt;folder&gt;</c> leaves the video files there.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        var failures = 0;
        // The classic Windows console has no check mark in its fonts.
        var (pass, fail) = OperatingSystem.IsWindows() ? ("[ok]", "[ОШИБКА]") : ("✓", "✗");

        void Check(bool condition, string message)
        {
            if (!condition) failures++;
            Console.WriteLine($"  {(condition ? pass : fail)} {message}");
        }

        static TimeSpan T(double seconds) => TimeSpan.FromTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

        var referenceDate = new DateTime(2026, 9, 26, 10, 0, 0, DateTimeKind.Local);
        const string Title = "Тест: корзина/оплата";
        const string SafeTitle = "Тест- корзина-оплата";

        var root = Path.Combine(Path.GetTempPath(), $"qa-recorder-selftest-{Environment.ProcessId}");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);

        string Folder(string name)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(path);
            return path;
        }

        string[] Mp4Files(string folder) =>
            Directory.GetFiles(folder, "*.mp4").Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray();

        string Name(int index, double start, bool bug = false) =>
            $"{SafeTitle}_{FileNaming.Timestamp(referenceDate.AddSeconds(start))}_{index:D3}{(bug ? FileNaming.BugSuffix : "")}.mp4";

        (SegmentedVideoWriter Writer, FakeEncoders Encoders, List<SegmentedVideoWriter.Segment> Finished, List<Exception> Errors)
            MakeWriter(string folder, double segmentSeconds = 60, int fps = 10)
        {
            var encoders = new FakeEncoders();
            var writer = new SegmentedVideoWriter(
                new SegmentedVideoWriter.Configuration
                {
                    Directory = folder,
                    Title = Title,
                    Encoder = EncoderSettings.ForQuality(640, 400, fps, QualityPreset.Standard),
                    SegmentDuration = TimeSpan.FromSeconds(segmentSeconds),
                    WaitForEncoder = true,
                },
                encoders, referenceHostTime: TimeSpan.Zero, referenceDate);
            var finished = new List<SegmentedVideoWriter.Segment>();
            var errors = new List<Exception>();
            writer.OnSegmentFinished = segment => { lock (finished) finished.Add(segment); };
            writer.OnFailure = error => { lock (errors) errors.Add(error); };
            return (writer, encoders, finished, errors);
        }

        // Feeds a frame every 0.1 s from `from` to `to` (exclusive) and ticks twice a second, like the capture does.
        void Run(SegmentedVideoWriter writer, double from, double to, Func<double, bool>? active = null, Action<double>? each = null,
                 Func<IVideoFrame>? frame = null)
        {
            for (var step = (int)Math.Round(from * 10); step < (int)Math.Round(to * 10); step++)
            {
                var clock = step / 10.0;
                if (active?.Invoke(clock) ?? true) writer.Append(frame?.Invoke() ?? new FakeFrame(), T(clock));
                if (step % 5 == 0) writer.Tick(T(clock));
                each?.Invoke(clock);
            }
        }

        // 1. File naming

        Console.WriteLine("1. Имена файлов");
        {
            var sanitized = FileNaming.SanitizedTitle("  Регресс 2.14 / корзина: оплата\n ");
            Check(sanitized == "Регресс 2.14 - корзина- оплата", $"запрещённые символы убраны: «{sanitized}»");
            Check(FileNaming.SanitizedTitle("a<b>c|d\"e*f?g\\h") == "a-b-c-d-e-f-g-h", "символы, которые не принимает Windows, заменены");
            Check(FileNaming.SanitizedTitle("   ") == FileNaming.FallbackTitle, $"пустой заголовок → «{FileNaming.FallbackTitle}»");
            Check(FileNaming.SanitizedTitle("../secret") == "secret", "нельзя выйти из папки через «..»");
            Check(new System.Globalization.StringInfo(FileNaming.SanitizedTitle(new string('я', 200))).LengthInTextElements == 80,
                  "длинный заголовок обрезан до 80 символов");
            Check(FileNaming.SegmentFileName(Title, 7, referenceDate) == $"{SafeTitle}_2026-09-26_10-00-00_007.mp4",
                  $"имя файла: {FileNaming.SegmentFileName(Title, 7, referenceDate)}");
            var bugName = FileNaming.BugFileName(Name(7, 0));
            Check(bugName == Name(7, 0, bug: true) && FileNaming.BugFileName(bugName) == bugName,
                  $"метка бага в конце имени, повторно не добавляется: {bugName}");
        }

        // 2. Segmentation on a simulated timeline

        Console.WriteLine("2. Нарезка: статичный экран, пауза со сном, нарезка «на лету»");
        {
            var dir = Folder("segments");
            var (writer, encoders, finished, errors) = MakeWriter(dir);
            FakeFrame.Reset();

            // 0–20 s activity, 20–90 s static screen (no frames at all), 90–110 s activity.
            Run(writer, 0, 110, active: clock => clock < 20 || clock >= 90);
            // Screen locked at 110 s, computer asleep for an hour; recording resumes at host time 200 s.
            writer.CloseSegment(T(110));
            writer.SetClockReference(T(200), referenceDate.AddHours(1));
            // 200–275 s continuous activity: the 260 s boundary is crossed by a frame, not by Tick().
            Run(writer, 200, 275);
            writer.CloseSegment(T(275));
            await writer.WhenIdleAsync();

            Check(errors.Count == 0, $"ошибок записи нет ({errors.Count})");
            var files = Mp4Files(dir);
            Check(files.Length == 4, $"создано 4 файла (создано {files.Length})");
            (string Name, double Duration, int Frames)[] expected =
            [
                // 200 frames + 2 sharpening repeats once the screen went still at 20 s.
                (Name(1, 0), 60, 202),
                // Opens with the image left on screen, then 200 frames.
                (Name(2, 60), 50, 201),
                (Name(3, 3600), 60, 600),
                (Name(4, 3660), 15, 150),
            ];
            foreach (var (want, index) in expected.Select((want, index) => (want, index)))
            {
                var file = index < files.Length ? files[index] : "—";
                var encoder = encoders.For(want.Name);
                Check(file == want.Name, $"имя {file}");
                Check(encoder?.End == T(want.Duration), $"  длительность {encoder?.End?.TotalSeconds:0.00} с (ждём {want.Duration})");
                Check(encoder?.FrameTimes.Count == want.Frames, $"  кадров записано {encoder?.FrameTimes.Count} (ждём {want.Frames})");
                Check(encoder is { } e && e.FrameTimes.SequenceEqual(e.FrameTimes.Order()) && e.FrameTimes.Distinct().Count() == e.FrameTimes.Count
                      && e.FrameTimes[0] == TimeSpan.Zero && e.FrameTimes[^1] < e.End,
                      "  время кадров растёт, первый кадр в начале файла, последний до конца файла");
            }
            Check(finished.Count == 4 && finished.All(segment => segment.Bytes > 0 && !segment.IsBug),
                  "уведомления о готовых файлах пришли для всех");
            Check(FakeFrame.Live == 0 && FakeFrame.DoubleDisposed == 0 && FakeFrame.UsedAfterDispose == 0,
                  $"кадры освобождены: в памяти {FakeFrame.Live}, освобождено дважды {FakeFrame.DoubleDisposed}");
        }

        // 3. The process was frozen for longer than a whole file

        Console.WriteLine("3. Долгая остановка процесса и остановка до первого кадра");
        {
            var dir = Folder("stall");
            var (writer, encoders, _, errors) = MakeWriter(dir);
            Run(writer, 0, 5);
            // Nothing for 195 s (the computer was hung): no chain of empty files, the next one starts from now.
            writer.Tick(T(200));
            Run(writer, 200.1, 203);
            writer.CloseSegment(T(203));
            await writer.WhenIdleAsync();
            var files = Mp4Files(dir);
            Check(errors.Count == 0 && files.SequenceEqual([Name(1, 0), Name(2, 200)]),
                  $"после простоя следующий файл начинается с текущего момента: {string.Join(", ", files)}");
            Check(encoders.For(Name(1, 0))?.End == T(60) && encoders.For(Name(2, 200))?.End == T(3),
                  "первый файл закрыт по своей границе, второй по остановке");

            var empty = Folder("empty");
            var (idle, idleEncoders, idleFinished, _) = MakeWriter(empty);
            idle.CloseSegment(T(1));
            await idle.WhenIdleAsync();
            Check(idleEncoders.Created.Count == 0 && idleFinished.Count == 0 && Mp4Files(empty).Length == 0,
                  "запись без единого кадра не оставляет файлов");
        }

        // 4. Retention

        Console.WriteLine("4. Автоудаление");
        {
            var dir = Folder("retention");
            string Session(string name, double daysAgo, bool marker)
            {
                var folder = Path.Combine(dir, name);
                Directory.CreateDirectory(folder);
                if (marker) new SessionMarker(name, DateTime.Now).Write(folder);
                var file = Path.Combine(folder, "video.mp4");
                File.WriteAllBytes(file, [1, 2, 3]);
                var date = DateTime.Now.AddDays(-daysAgo);
                File.SetLastWriteTime(file, date);
                if (marker) File.SetLastWriteTime(Path.Combine(folder, SessionMarker.FileName), date);
                Directory.SetLastWriteTime(folder, date);
                return folder;
            }
            var expired = Session("expired", 11, marker: true);
            var fresh = Session("fresh", 5, marker: true);
            var foreign = Session("foreign", 30, marker: false);
            var active = Session("active", 30, marker: true);
            File.WriteAllText(Path.Combine(dir, "notes.txt"), "чужой файл");

            var removed = RetentionCleaner.RemoveExpiredSessions(dir, olderThanDays: 10, excluding: active + Path.DirectorySeparatorChar);
            Check(removed.Select(Path.GetFileName).SequenceEqual(["expired"]),
                  $"удалена только просроченная сессия: {string.Join(", ", removed.Select(Path.GetFileName))}");
            Check(!Directory.Exists(expired), "папка старше 10 дней удалена");
            Check(Directory.Exists(fresh), "папка младше 10 дней осталась");
            Check(Directory.Exists(foreign) && File.Exists(Path.Combine(dir, "notes.txt")), "чужая папка без метки и чужие файлы не тронуты");
            Check(Directory.Exists(active), "текущая сессия не тронута");
            Check(RetentionCleaner.RemoveExpiredSessions(Path.Combine(dir, "нет такой папки"), 10).Count == 0,
                  "несуществующая папка записей не вызывает ошибку");
        }

        // 5. Bug marks

        Console.WriteLine("5. «Здесь баг»");
        {
            var dir = Folder("bugs");
            var (writer, encoders, finished, errors) = MakeWriter(dir);
            var marks = new Dictionary<double, SegmentedVideoWriter.BugMark>();
            // 45 s: in the middle of file 1. 62 s: 2 s into file 2, so file 1 is marked too.
            // 66 s: a second mark in file 2.
            Run(writer, 0, 200, each: clock =>
            {
                if (clock is 45 or 62 or 66) marks[clock] = writer.MarkBug(T(clock));
            });
            writer.CloseSegment(T(200));
            await writer.WhenIdleAsync();
            // Paused: the mark goes to the last written file, renamed right away.
            var pausedMark = writer.MarkBug(T(205));

            Check(errors.Count == 0, "ошибок записи нет");
            Check(marks[45] == new SegmentedVideoWriter.BugMark(Name(1, 0, bug: true), null), "отметка на 45 с помечает текущий файл");
            Check(marks[62] == new SegmentedVideoWriter.BugMark(Name(2, 60, bug: true), Name(1, 0, bug: true)),
                  "отметка в начале файла помечает и предыдущий");
            Check(marks[66].CurrentFile == Name(2, 60, bug: true), "повторная отметка в том же файле ничего не ломает");
            Check(pausedMark == new SegmentedVideoWriter.BugMark(null, Name(4, 180, bug: true)),
                  "на паузе помечается последний записанный файл");

            var files = Mp4Files(dir);
            // Every file keeps the configured length; only the last one, cut by the stop, is shorter.
            (string Name, string Original, double Duration)[] expected =
            [
                (Name(1, 0, bug: true), Name(1, 0), 60), (Name(2, 60, bug: true), Name(2, 60), 60),
                (Name(3, 120), Name(3, 120), 60), (Name(4, 180, bug: true), Name(4, 180), 20),
            ];
            Check(files.SequenceEqual(expected.Select(want => want.Name)), $"по имени файлы идут по порядку записи: {files.Length} шт.");
            foreach (var want in expected)
            {
                Check(encoders.For(want.Original)?.End == T(want.Duration) && File.Exists(Path.Combine(dir, want.Name)),
                      $"  {want.Name[^15..]}: {encoders.For(want.Original)?.End?.TotalSeconds:0.00} с (ждём {want.Duration})");
            }
            var second = finished.FirstOrDefault(segment => segment.Index == 2);
            Check(second is { IsBug: true } && Path.GetFileName(second.Path) == Name(2, 60, bug: true),
                  "уведомление о готовом файле сообщает новое имя");

            // A mark that arrives while the encoder is still finishing the file: the rename waits for it.
            var slowDir = Folder("bugs-slow");
            var (slow, slowEncoders, slowFinished, _) = MakeWriter(slowDir);
            slowEncoders.FinishDelay = TimeSpan.FromMilliseconds(300);
            Run(slow, 0, 10);
            slow.CloseSegment(T(10));
            var early = slow.MarkBug(T(10.5));
            Check(early.PreviousFile == Name(1, 0, bug: true) && Mp4Files(slowDir).SequenceEqual([Name(1, 0)]),
                  "отметка во время дозаписи файла не трогает файл раньше времени");
            await slow.WhenIdleAsync();
            Check(Mp4Files(slowDir).SequenceEqual([Name(1, 0, bug: true)]) && slowFinished.Single().IsBug,
                  "после дозаписи файл получает метку");
        }

        // 6. Encoder and disk failures

        Console.WriteLine("6. Ошибки записи");
        {
            var dir = Folder("failure");
            var (writer, encoders, _, errors) = MakeWriter(dir);
            FakeFrame.Reset();
            encoders.FailWriteAfterFrames = 30;
            Run(writer, 0, 10);
            writer.CloseSegment(T(10));
            await writer.WhenIdleAsync();
            Check(writer.HasFailed && errors.Count == 1 && errors[0] is WriterException { Failure: WriterFailure.AppendFailed },
                  $"сбой записи кадра сообщается один раз: {errors.FirstOrDefault()?.Message}");
            Check(encoders.Created.Count == 1 && encoders.Created[0].Aborted && encoders.Created[0].FrameTimes.Count == 30,
                  "после сбоя новые кадры не пишутся и новые файлы не создаются");
            Check(FakeFrame.Live == 0 && FakeFrame.DoubleDisposed == 0, "кадры освобождены и после сбоя");

            var (blocked, blockedEncoders, _, blockedErrors) = MakeWriter(Folder("failure-create"));
            blockedEncoders.FailCreate = true;
            Run(blocked, 0, 1);
            Check(blocked.HasFailed && blockedErrors.Count == 1 && blockedErrors[0] is WriterException { Failure: WriterFailure.CannotStart },
                  $"сбой создания файла: {blockedErrors.FirstOrDefault()?.Message}");

            var (finishing, finishingEncoders, finishingDone, finishingErrors) = MakeWriter(Folder("failure-finish"));
            finishingEncoders.FailFinish = true;
            Run(finishing, 0, 1);
            finishing.CloseSegment(T(1));
            await finishing.WhenIdleAsync();
            Check(finishingErrors.Count == 1 && finishingErrors[0] is WriterException { Failure: WriterFailure.FinishFailed }
                  && finishingDone.Count == 0, "сбой завершения файла сообщается, файл не считается записанным");

            // The real capture never waits for the encoder: a frame that does not fit is skipped.
            var busyDir = Folder("busy");
            var busyEncoders = new FakeEncoders { Ready = false };
            var busy = new SegmentedVideoWriter(
                new SegmentedVideoWriter.Configuration
                {
                    Directory = busyDir, Title = Title, SegmentDuration = TimeSpan.FromSeconds(60),
                    Encoder = EncoderSettings.ForQuality(640, 400, 10, QualityPreset.Standard),
                },
                busyEncoders, TimeSpan.Zero, referenceDate);
            Run(busy, 0, 2);
            busy.CloseSegment(T(2));
            await busy.WhenIdleAsync();
            Check(busy.DroppedFrames == 20 && !busy.HasFailed && Mp4Files(busyDir).Length == 0,
                  $"если кодировщик не успевает, кадры пропускаются, запись не падает (пропущено {busy.DroppedFrames})");
        }

        // 7. Session folders

        Console.WriteLine("7. Папки сессий");
        {
            var dir = Folder("sessions");
            var first = FileNaming.CreateSessionFolder(dir, Title, referenceDate);
            var second = FileNaming.CreateSessionFolder(dir, Title, referenceDate);
            Check(Path.GetFileName(first) == $"{SafeTitle}_2026-09-26_10-00-00" && Path.GetFileName(second) == $"{SafeTitle}_2026-09-26_10-00-00 (2)",
                  $"папка сессии: {Path.GetFileName(first)}; при совпадении имени добавляется «(2)»");
            Check(SessionMarker.Exists(first) && File.ReadAllText(Path.Combine(first, SessionMarker.FileName)).Contains("\"app\": \"QA Recorder\""),
                  "в папке лежит метка QA Recorder");
            File.WriteAllBytes(Path.Combine(second, "video.mp4"), [1]);
            FileNaming.RemoveSessionFolderIfEmpty(first);
            FileNaming.RemoveSessionFolderIfEmpty(second);
            Check(!Directory.Exists(first) && Directory.Exists(second), "пустая папка сессии убирается, папка с записью остаётся");
        }

        // 8. Settings

        Console.WriteLine("8. Настройки");
        {
            var store = new SettingsStore(Path.Combine(root, "settings", "settings.json"));
            var defaults = store.Load();
            Check(defaults is { Title: "", OutputFolderPath: null, Region: null, SegmentMinutes: 1, Fps: 10, ShowsCursor: true,
                                AutoDeleteEnabled: true, RetentionDays: 3, Scale: CaptureScale.Standard, Quality: QualityPreset.Standard },
                  "без файла настроек берутся значения по умолчанию, как на macOS");

            store.Save(new RecorderSettings
            {
                Title = "Регресс 2.14 — корзина", OutputFolderPath = @"D:\QA записи", SegmentMinutes = 5, Fps = 15,
                Scale = CaptureScale.Native, Quality = QualityPreset.High, ShowsCursor = false, AutoDeleteEnabled = false, RetentionDays = 14,
                Region = new CaptureRegion { DisplayId = "DISPLAY1", DisplayName = "Dell U2720Q", X = 100, Y = 50, Width = 1280, Height = 720 },
            });
            var loaded = store.Load();
            Check(loaded is { Title: "Регресс 2.14 — корзина", OutputFolderPath: @"D:\QA записи", SegmentMinutes: 5, Fps: 15, ShowsCursor: false,
                              AutoDeleteEnabled: false, RetentionDays: 14, Scale: CaptureScale.Native, Quality: QualityPreset.High }
                  && loaded.Region == new CaptureRegion { DisplayId = "DISPLAY1", DisplayName = "Dell U2720Q", X = 100, Y = 50, Width = 1280, Height = 720 },
                  "настройки сохраняются и читаются обратно");
            Check(File.ReadAllText(store.Path).Contains("Регресс 2.14 — корзина") && !File.Exists(store.Path + ".tmp"),
                  "файл настроек читаемый, временного файла не остаётся");

            File.WriteAllText(store.Path, """{ "segmentMinutes": 500, "fps": 7, "retentionDays": 0, "outputFolderPath": "  " }""");
            var clamped = store.Load();
            Check(clamped is { SegmentMinutes: 60, Fps: 10, RetentionDays: 1, OutputFolderPath: null },
                  "значения вне допустимых границ исправляются");
            File.WriteAllText(store.Path, "{ это не JSON");
            Check(store.Load() is { SegmentMinutes: 1, Fps: 10 }, "повреждённый файл настроек не мешает запуску");
        }

        // 9. Frame size, bitrate, texts

        Console.WriteLine("9. Размер кадра, битрейт, тексты");
        {
            Check(EncoderSettings.FrameSize(1920, 1080, 1) == (1920, 1080), "1920×1080 пишется как есть");
            Check(EncoderSettings.FrameSize(3840, 2160, 0.5) == (1920, 1080), "4K при масштабе 200 % в обычной чёткости → 1920×1080");
            Check(EncoderSettings.FrameSize(5120, 2880, 1) == (4096, 2304), "5K ужимается до предела кодировщика 4096×2304");
            Check(EncoderSettings.FrameSize(1440, 3440, 1) == (1440, 3440) && EncoderSettings.FrameSize(2880, 5120, 1) == (2304, 4096),
                  "вертикальный монитор: предел применяется по длинной стороне");
            Check(EncoderSettings.FrameSize(801, 601, 1) == (800, 600), "нечётные размеры округляются до чётных");
            var encoder = EncoderSettings.ForQuality(1440, 900, 10, QualityPreset.Standard);
            Check(encoder.Bitrate == 648_000 && Format.Megabytes(encoder.MegabytesPerHour) == "292 МБ",
                  $"1440×900, 10 к/с, стандартное качество: {encoder.Bitrate} бит/с, до {Format.Megabytes(encoder.MegabytesPerHour)} в час");
            Check(EncoderSettings.BitrateFor(100, 100, 5, QualityPreset.Economy) == 150_000
                  && EncoderSettings.BitrateFor(4096, 2304, 30, QualityPreset.High) == 8_000_000, "битрейт ограничен снизу и сверху");
            Check(string.Join(" ", new[] { 1, 2, 5, 11, 21, 22, 112 }.Select(n => Format.Plural(n, "минута", "минуты", "минут")))
                  == "минута минуты минут минут минута минуты минут", "склонение: 1 минута, 2 минуты, 5 минут, 11 минут, 21 минута");
            Check(Format.Duration(TimeSpan.FromSeconds(3725)) == "1:02:05" && Format.Bytes(1_500_000) == "1,5 МБ"
                  && Format.Bytes(250_000_000) == "250 МБ" && Format.Bytes(2_300_000_000) == "2,3 ГБ", "время и размер: 1:02:05, 1,5 МБ, 250 МБ, 2,3 ГБ");
        }

        // 10. Still screen: keep-alive frames and the clarity rule

        Console.WriteLine("10. Неподвижный экран и правило чёткости");
        {
            var dir = Folder("keepalive");
            var encoders = new FakeEncoders();
            var writer = new SegmentedVideoWriter(
                new SegmentedVideoWriter.Configuration
                {
                    Directory = dir, Title = Title, SegmentDuration = TimeSpan.FromSeconds(60), WaitForEncoder = true,
                    Encoder = EncoderSettings.ForQuality(640, 400, 10, QualityPreset.Standard),
                    KeepAliveInterval = TimeSpan.FromSeconds(5),
                },
                encoders, TimeSpan.Zero, referenceDate);
            // 2 s of activity, then nothing changes until the file is cut at 60 s.
            Run(writer, 0, 61, active: clock => clock < 2);
            writer.CloseSegment(T(61));
            await writer.WhenIdleAsync();
            var times = encoders.For(Name(1, 0))?.FrameTimes.Skip(20).Select(time => time.TotalSeconds).ToArray() ?? [];
            Check(times.SequenceEqual([3.0, 4, 9, 14, 19, 24, 29, 34, 39, 44, 49, 54, 59]),
                  $"после двух уточняющих кадров последний кадр повторяется раз в 5 с: {string.Join(" ", times)}");
            Check(encoders.For(Name(2, 60))?.FrameTimes.Count == 1, "следующий файл открывается последней картинкой");

            Check(CaptureScale.Standard.Factor(1.0) == 1 && CaptureScale.Standard.Factor(1.25) == 1
                  && CaptureScale.Standard.Factor(1.5) == 1 / 1.5 && CaptureScale.Standard.Factor(2) == 0.5 && CaptureScale.Native.Factor(2) == 1,
                  "обычная чёткость: 100–125 % как есть, от 150 % делится на масштаб; «как на экране» не уменьшает");
        }

        // 11. Real video files: H.264 into MP4

        var replay = new ReplayEncoders();
        var videoSettings = new EncoderSettings(replay.Width, replay.Height, 10, 200_000);

        SegmentedVideoWriter MakeVideoWriter(string folder, List<Exception> errors, double segmentSeconds = 60) =>
            new(new SegmentedVideoWriter.Configuration
                {
                    Directory = folder, Title = Title, Encoder = videoSettings, SegmentDuration = TimeSpan.FromSeconds(segmentSeconds),
                    WaitForEncoder = true, KeepAliveInterval = TimeSpan.FromSeconds(5),
                },
                new H264SegmentEncoderFactory(replay), TimeSpan.Zero, referenceDate)
            {
                OnFailure = error => { lock (errors) errors.Add(error); },
            };

        IVideoFrame Picture() => Nv12Frame.Rent(replay.Width, replay.Height);

        Console.WriteLine("11. Видеофайлы: H.264 в MP4");
        foreach (var delay in new[] { 0, 4 })
        {
            replay.Delay = delay;
            var dir = Folder($"video-delay{delay}");
            var errors = new List<Exception>();
            var writer = MakeVideoWriter(dir, errors);
            // 0–20 s activity, still until 90 s, activity until 110 s; a pause; 200–275 s activity.
            Run(writer, 0, 110, active: clock => clock < 20 || clock >= 90, frame: Picture);
            writer.CloseSegment(T(110));
            writer.SetClockReference(T(200), referenceDate.AddHours(1));
            Run(writer, 200, 275, frame: Picture);
            // 14 s into the last file: by the 30-second rule the file before it is marked as well.
            writer.MarkBug(T(274));
            writer.CloseSegment(T(275));
            await writer.WhenIdleAsync();

            Check(errors.Count == 0, $"задержка кодировщика {delay} кадров: ошибок записи нет {string.Join("; ", errors.Select(error => error.Message))}");
            (string Name, double Duration, int Frames)[] expected =
            [
                // 200 frames, 2 sharpening repeats, then a keep-alive every 5 s: 27, 32 … 57.
                (Name(1, 0), 60, 209),
                // The picture left on screen, keep-alives at 62, 67 … 87, then 200 frames.
                (Name(2, 60), 50, 207),
                (Name(3, 3600, bug: true), 60, 600),
                (Name(4, 3660, bug: true), 15, 150),
            ];
            var files = Mp4Files(dir);
            Check(files.SequenceEqual(expected.Select(want => want.Name)), $"  файлы: {string.Join(", ", files.Select(file => file[^11..]))}");
            foreach (var want in expected.Where(want => files.Contains(want.Name)))
            {
                var report = Mp4Inspector.Inspect(Path.Combine(dir, want.Name));
                Check(report is { IsComplete: true, IsSound: true } && report.Width == replay.Width && report.Height == replay.Height,
                      $"  {want.Name[^11..]}: обычный MP4 {report.Width}×{report.Height}, структура в порядке {string.Join("; ", report.Problems)}");
                Check(report.Frames == want.Frames && Math.Abs(report.Duration.TotalSeconds - want.Duration) < 0.001 && report.Keyframes >= 1,
                      $"    кадров {report.Frames} (ждём {want.Frames}), длительность {report.Duration.TotalSeconds:0.000} с (ждём {want.Duration}), "
                      + $"ключевых {report.Keyframes}");
            }
        }
        replay.Delay = 0;

        // 12. A crash in the middle of a file

        Console.WriteLine("12. Аварийное завершение посреди файла");
        {
            var dir = Folder("crash");
            var cuts = Folder("crash-cuts");
            var errors = new List<Exception>();

            // What is on disk at the moment of a crash: a copy of the file while it is still being written.
            Mp4Report Snapshot(SegmentedVideoWriter writer, string name)
            {
                var copy = Path.Combine(cuts, name);
                using (var source = new FileStream(writer.CurrentSegmentPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var target = File.Create(copy))
                {
                    source.CopyTo(target);
                }
                return Mp4Inspector.Inspect(copy);
            }

            var active = MakeVideoWriter(dir, errors);
            Run(active, 0, 22, frame: Picture);
            var crashed = Snapshot(active, "active-22s.mp4");
            Check(crashed is { IsComplete: false, IsSound: true } && crashed.Frames >= 150 && crashed.Duration.TotalSeconds >= 15,
                  $"22 с работы: после сбоя читаются {crashed.Frames} кадров, {crashed.Duration.TotalSeconds:0.0} с {string.Join("; ", crashed.Problems)}");

            // Cut the copy at awkward places: inside a piece's header, inside its pictures.
            var whole = File.ReadAllBytes(Path.Combine(cuts, "active-22s.mp4"));
            var survived = new List<int>();
            foreach (var keep in new[] { whole.Length - 1, whole.Length - 700, whole.Length * 3 / 4, whole.Length * 2 / 3, whole.Length / 2 })
            {
                var cut = Path.Combine(cuts, $"active-cut-{keep}.mp4");
                File.WriteAllBytes(cut, whole[..keep]);
                var report = Mp4Inspector.Inspect(cut);
                if (report.IsSound) survived.Add(report.Frames);
            }
            Check(survived.Count == 5 && survived.SequenceEqual(survived.OrderDescending()) && survived[^1] >= 40,
                  $"файл, оборванный в любом месте, читается до последнего целого фрагмента: кадров {string.Join(", ", survived)}");
            active.CloseSegment(T(22));
            await active.WhenIdleAsync();

            var still = MakeVideoWriter(Folder("crash-still"), errors);
            Run(still, 0, 40, active: clock => clock < 3, frame: Picture);
            var stillCrash = Snapshot(still, "still-40s.mp4");
            Check(stillCrash.IsSound && stillCrash.Duration.TotalSeconds >= 30 && stillCrash.Frames >= 30,
                  $"3 с работы и 37 с неподвижного экрана: после сбоя файл длится {stillCrash.Duration.TotalSeconds:0.0} с");
            still.CloseSegment(T(40));
            await still.WhenIdleAsync();
            Check(errors.Count == 0, "ошибок записи нет");
        }

        // 13. Colours and scaling

        Console.WriteLine("13. Цвет и масштабирование кадра");
        {
            static byte[] Solid(int width, int height, byte red, byte green, byte blue)
            {
                var pixels = new byte[width * height * 4];
                for (var i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = blue;
                    pixels[i + 1] = green;
                    pixels[i + 2] = red;
                    pixels[i + 3] = 255;
                }
                return pixels;
            }

            var converter = new BgraToNv12Converter();
            (byte Y, byte U, byte V) Convert(byte red, byte green, byte blue, int sourceWidth = 64, int sourceHeight = 48, int width = 64, int height = 48)
            {
                using var frame = Nv12Frame.Rent(width, height);
                converter.Convert(Solid(sourceWidth, sourceHeight, red, green, blue), sourceWidth * 4, sourceWidth, sourceHeight, frame);
                var data = frame.Data;
                var luma = data[..(width * height)];
                var chroma = data[(width * height)..];
                var flat = luma.IndexOfAnyExcept(luma[0]) < 0;
                for (var i = 0; i < chroma.Length; i += 2) flat &= chroma[i] == chroma[0] && chroma[i + 1] == chroma[1];
                return flat ? (luma[0], chroma[0], chroma[1]) : ((byte)0, (byte)0, (byte)0);
            }

            // Reference values for BT.709 video range.
            Check(Convert(255, 255, 255) == (235, 128, 128) && Convert(0, 0, 0) == (16, 128, 128) && Convert(128, 128, 128) == (126, 128, 128),
                  $"белый, чёрный, серый: {Convert(255, 255, 255)} {Convert(0, 0, 0)} {Convert(128, 128, 128)}");
            Check(Convert(255, 0, 0) == (63, 102, 240) && Convert(0, 255, 0) == (173, 42, 26) && Convert(0, 0, 255) == (32, 240, 118),
                  $"красный, зелёный, синий: {Convert(255, 0, 0)} {Convert(0, 255, 0)} {Convert(0, 0, 255)}");
            Check(Convert(200, 120, 40, 96, 72) == Convert(200, 120, 40) && Convert(200, 120, 40, 128, 96) == Convert(200, 120, 40)
                  && Convert(200, 120, 40, 100, 75) == Convert(200, 120, 40) && Convert(200, 120, 40, 32, 24) == Convert(200, 120, 40),
                  "ровный цвет остаётся ровным при любом масштабе (150 %, 200 %, дробный, увеличение)");

            // A 1-pixel checkerboard shrunk 2:1 becomes even grey; shrunk 1.5:1 it must stay near grey.
            static byte[] Checkerboard(int width, int height)
            {
                var pixels = new byte[width * height * 4];
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var value = (byte)((x + y) % 2 == 0 ? 255 : 0);
                        pixels.AsSpan((y * width + x) * 4, 3).Fill(value);
                    }
                }
                return pixels;
            }
            using (var half = Nv12Frame.Rent(64, 48))
            {
                converter.Convert(Checkerboard(128, 96), 128 * 4, 128, 96, half);
                var luma = half.Data[..(64 * 48)];
                Check(luma.IndexOfAnyExcept((byte)126) < 0, $"шахматка 1 пиксель при уменьшении вдвое даёт ровный серый ({luma[0]})");
            }
            using (var twoThirds = Nv12Frame.Rent(64, 48))
            {
                converter.Convert(Checkerboard(96, 72), 96 * 4, 96, 72, twoThirds);
                var luma = twoThirds.Data[..(64 * 48)].ToArray();
                Check(luma.Min() >= 90 && luma.Max() <= 160, $"при уменьшении в 1,5 раза мелкий узор усредняется: яркость {luma.Min()}–{luma.Max()}");
            }

            // Position: a white square on black must land where it was, scaled.
            using (var frame = Nv12Frame.Rent(100, 60))
            {
                var pixels = new byte[150 * 90 * 4];
                for (var y = 30; y < 60; y++)
                {
                    pixels.AsSpan((y * 150 + 60) * 4, 30 * 4).Fill(255);
                }
                // A stride wider than the row, as a mapped texture has.
                var padded = new byte[90 * 640];
                for (var y = 0; y < 90; y++) pixels.AsSpan(y * 600, 600).CopyTo(padded.AsSpan(y * 640));
                converter.Convert(padded, 640, 150, 90, frame);
                byte At(int x, int y) => frame.Data[y * 100 + x];
                Check(At(40, 20) == 235 && At(59, 39) == 235 && At(39, 20) == 16 && At(60, 39) == 16 && At(40, 19) == 16 && At(50, 40) == 16,
                      "квадрат после уменьшения в 1,5 раза стоит на своём месте, шаг строки больше ширины учитывается");
            }

            // Speed, to know what a frame costs: Full HD as is, 4K shrunk to 1440p.
            foreach (var (sourceWidth, sourceHeight, width, height, label) in new[]
                     {
                         (1920, 1080, 1920, 1080, "Full HD без масштабирования"),
                         (3840, 2160, 2560, 1440, "4K → 2560×1440 (масштаб 150 %)"),
                         (3840, 2160, 1920, 1080, "4K → 1920×1080 (масштаб 200 %)"),
                     })
            {
                var source = new byte[sourceWidth * sourceHeight * 4];
                new Random(1).NextBytes(source);
                using var frame = Nv12Frame.Rent(width, height);
                converter.Convert(source, sourceWidth * 4, sourceWidth, sourceHeight, frame);
                var watch = Stopwatch.StartNew();
                for (var i = 0; i < 5; i++) converter.Convert(source, sourceWidth * 4, sourceWidth, sourceHeight, frame);
                Console.WriteLine($"  · {label}: {watch.Elapsed.TotalMilliseconds / 5:0.0} мс на кадр");
            }
        }

        var keepIndex = Array.IndexOf(args, "--keep");
        if (keepIndex >= 0 && keepIndex + 1 < args.Length)
        {
            // Leaves the video files for a look in a player or for tools/inspect-mp4.swift.
            var keep = Path.GetFullPath(args[keepIndex + 1]);
            Directory.CreateDirectory(keep);
            foreach (var name in new[] { "video-delay0", "video-delay4", "crash", "crash-cuts", "crash-still" })
            {
                foreach (var file in Directory.GetFiles(Path.Combine(root, name), "*.mp4"))
                {
                    File.Copy(file, Path.Combine(keep, $"{name}--{Path.GetFileName(file)}"), overwrite: true);
                }
            }
            Console.WriteLine($"\nВидеофайлы оставлены в {keep}");
        }

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        Console.WriteLine(failures == 0 ? "\nВсе проверки ядра пройдены." : $"\nПровалено проверок ядра: {failures}");
        return failures;
    }
}
