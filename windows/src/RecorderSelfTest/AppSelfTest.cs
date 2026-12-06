using QARecorder.Core;

namespace QARecorder.SelfTest;

/// <summary>
/// Self-check of what stands behind the application's window: region geometry, the recording
/// session (start, stop, bug marks, failures) and every text and enabled/disabled rule of the
/// window and the tray menu. Runs without a window and without Windows, on fakes.
/// </summary>
public static class AppSelfTest
{
    /// <summary>Returns the number of failed checks.</summary>
    public static async Task<int> RunAsync()
    {
        var failures = 0;
        var (pass, fail) = OperatingSystem.IsWindows() ? ("[ok]", "[ОШИБКА]") : ("✓", "✗");

        void Check(bool condition, string message)
        {
            if (!condition) failures++;
            Console.WriteLine($"  {(condition ? pass : fail)} {message}");
        }

        // Everything happens at once and on this thread: no real waiting, no background work.
        static RecorderEnvironment Instant(Func<DateTime> clock) => new()
        {
            Post = action => action(), Clock = clock, Delay = _ => Task.CompletedTask, Background = work => work(),
        };

        var root = Path.Combine(Path.GetTempPath(), $"qa-recorder-apptest-{Environment.ProcessId}");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        Directory.CreateDirectory(root);

        var dell = new DisplayInfo("\\\\?\\DISPLAY#DELA0B1#1", "DELL U2720Q", 1, 0, 0, 2560, 1440, 1.5, true);
        var lg = new DisplayInfo("\\\\?\\DISPLAY#GSM5B09#2", "LG FULL HD", 2, 2560, 200, 1920, 1080, 1.0, false);
        IReadOnlyList<DisplayInfo> both = [dell, lg];

        // ---------------------------------------------------------------------------------------
        Console.WriteLine("\n14. Область записи: геометрия");
        {
            Check(Regions.Default(both) is { IsFullScreen: true, Width: 2560, Height: 1440 } standard && standard.DisplayId == dell.Id,
                  "без выбора записывается весь основной монитор");
            Check(Regions.Default([]) is null, "без мониторов области нет");

            var click = Regions.FromSelection(lg, new PixelRect(700, 300, 2, 3));
            Check(click is { Kind: SelectionKind.WholeDisplay, Region: { IsFullScreen: true, Width: 1920, Height: 1080 } } && click.Region.DisplayId == lg.Id,
                  "клик без протяжки выбирает весь монитор, на котором кликнули");
            Check(Regions.FromSelection(dell, new PixelRect(700, 300, 5, 5)).Kind == SelectionKind.WholeDisplay
                  && Regions.FromSelection(lg, new PixelRect(700, 300, 5, 5)).Kind == SelectionKind.TooSmall,
                  "дрожание руки при клике прощается с учётом масштаба монитора (150 %: 5 пикселей ещё клик)");
            Check(Regions.FromSelection(lg, new PixelRect(100, 100, 30, 300)).Kind == SelectionKind.TooSmall
                  && Regions.FromSelection(lg, new PixelRect(100, 100, 300, 39)).Kind == SelectionKind.TooSmall,
                  "область уже или ниже 40 пикселей не принимается");
            var dragged = Regions.FromSelection(lg, new PixelRect(100, 50, 400, 300));
            Check(dragged is { Kind: SelectionKind.Region, Region: { X: 100, Y: 50, Width: 400, Height: 300, IsFullScreen: false } },
                  "протяжка даёт область в пикселях от угла монитора");
            Check(Regions.FromSelection(lg, new PixelRect(1800, 1000, 400, 300)).Region is { X: 1800, Y: 1000, Width: 120, Height: 80 },
                  "область не выходит за край монитора");
            Check(PixelRect.FromCorners(500, 400, 100, 50) == new PixelRect(100, 50, 400, 350), "протяжка справа налево и снизу вверх даёт ту же область");

            var saved = dragged.Region!;
            Check(saved.Resolve(both) is { IsFullScreen: false } resolved && resolved.Display == lg && resolved.Area == new PixelRect(100, 50, 400, 300)
                  && resolved.ScreenRect == new PixelRect(2660, 250, 400, 300) && resolved.CaptureArea == resolved.Area,
                  "сохранённая область находит свой монитор; на рабочем столе она со сдвигом монитора");
            Check(saved.Resolve([dell]) is null, "монитор отключён: области нет");
            Check((saved with { DisplayId = lg.Id.ToUpperInvariant() }).Resolve(both) is not null, "монитор узнаётся без учёта регистра букв");

            var smaller = lg with { Width = 1280, Height = 720 };
            Check((saved with { X = 1000, Y = 500 }).Resolve([dell, smaller]) is { Area: { X: 1000, Y: 500, Width: 280, Height: 220 } },
                  "разрешение уменьшилось: область обрезается по экрану");
            Check((saved with { X = 1250, Y = 500 }).Resolve([dell, smaller]) is null, "после обрезки осталось меньше 40 пикселей: области нет");
            Check(Regions.FullScreen(lg).Resolve([dell, smaller]) is { IsFullScreen: true, Area: { Width: 1280, Height: 720 }, CaptureArea: null },
                  "«весь экран» берёт текущее разрешение монитора, а не сохранённое");

            Check(Regions.FrameRect(saved.Resolve(both)!, 3) == new PixelRect(2657, 247, 406, 306), "рамка рисуется снаружи области");
            Check(Regions.FrameRect(Regions.FullScreen(lg).Resolve(both)!, 3) == lg.Bounds, "рамка всего экрана не вылезает на соседний монитор");
            Check(Regions.FrameRect((saved with { X = 0, Y = 0 }).Resolve(both)!, 3) == new PixelRect(2560, 200, 403, 303),
                  "у края монитора рамка обрезается по этому краю");

            var settings = new RecorderSettings();
            var whole = Regions.FullScreen(dell).Resolve(both)!;
            var standardSize = Regions.EncoderFor(settings, whole);
            settings.Scale = CaptureScale.Native;
            var nativeSize = Regions.EncoderFor(settings, whole);
            Check(standardSize is { Width: 1706, Height: 960, Fps: 10 } && nativeSize is { Width: 2560, Height: 1440 },
                  $"монитор 2560×1440 при 150 %: обычная чёткость {standardSize.Width}×{standardSize.Height}, «как на экране» {nativeSize.Width}×{nativeSize.Height}");
            settings.Scale = CaptureScale.Standard;
            Check(Regions.EncoderFor(settings, saved.Resolve(both)!) is { Width: 400, Height: 300 }, "монитор со 100 %: кадр равен области");
        }

        // ---------------------------------------------------------------------------------------
        Console.WriteLine("\n15. Сессия записи: старт, стоп, отметки, сбои");
        {
            var now = new DateTime(2026, 9, 26, 10, 0, 0, DateTimeKind.Local);
            var platform = new FakePlatform { Monitors = [dell, lg] };
            var settings = new RecorderSettings { Title = "Регресс: корзина" };
            var recorder = new RecorderController(settings, platform, Instant(() => now));
            var changes = 0;
            var marked = 0;
            var rejected = 0;
            recorder.PropertyChanged += (_, _) => changes++;
            recorder.BugMarked += () => marked++;
            recorder.Rejected += () => rejected++;

            recorder.Start();
            Check(recorder is { State: RecorderState.Idle, Message: "Выберите папку, куда сохранять записи." } && platform.Engines.Count == 0,
                  "без папки запись не начинается, в окне подсказка");
            settings.OutputFolderPath = Path.Combine(root, "нет такой");
            recorder.Start();
            Check(recorder.State == RecorderState.Idle && recorder.Message == $"Папка «{settings.OutputFolderPath}» не найдена. Выберите другую.",
                  "папка удалена или диск отключён: запись не начинается");
            var records = Path.Combine(root, "Записи");
            Directory.CreateDirectory(records);
            settings.OutputFolderPath = records;
            settings.Region = Regions.FromSelection(lg, new PixelRect(100, 50, 400, 300)).Region;
            platform.Monitors = [dell];
            recorder.Start();
            Check(recorder.State == RecorderState.Idle && recorder.Message == "Экран, на котором выбрана область, не подключён. Выберите область заново.",
                  "монитор с выбранной областью отключён: запись не начинается");
            Check(Directory.GetFileSystemEntries(records).Length == 0, "неудачные попытки не оставляют папок");
            recorder.MarkBug();
            Check(rejected == 1 && marked == 0, "«здесь баг» без записи: отказ (звуковой сигнал)");

            platform.Monitors = [dell, lg];
            settings.Fps = 15;
            settings.SegmentMinutes = 2;
            settings.ShowsCursor = false;
            recorder.Start();
            var engine = platform.Engines.Single();
            var folder = recorder.SessionFolder;
            Check(recorder is { State: RecorderState.Recording, Message: null, IsActive: true, StatusText: "Идёт запись" }
                  && folder is not null && Path.GetFileName(folder) == "Регресс- корзина_2026-09-26_10-00-00"
                  && SessionMarker.Exists(folder) && recorder.SessionRegion?.ScreenRect == new PixelRect(2660, 250, 400, 300),
                  $"запись началась: папка сессии «{Path.GetFileName(folder)}» с меткой, рамка вокруг области");
            Check(engine.Calls.SequenceEqual(["start LG FULL HD 100,50 400×300 15 к/с без курсора"])
                  && engine.Configuration is { Title: "Регресс: корзина", Encoder: { Width: 400, Height: 300, Fps: 15 } } configuration
                  && configuration.Directory == folder && configuration.SegmentDuration == TimeSpan.FromMinutes(2)
                  && configuration.KeepAliveInterval == TimeSpan.FromSeconds(5),
                  "захват получил область, частоту кадров и курсор из настроек; файлы по 2 минуты");

            recorder.Start();
            Check(platform.Engines.Count == 1 && engine.Calls.Count == 1, "повторный старт во время записи ничего не делает");
            recorder.Toggle();
            Check(recorder.State == RecorderState.Idle && engine.Calls.Skip(1).SequenceEqual(["stop", "wait", "dispose"]),
                  "та же кнопка во время записи останавливает её");
            Check(!Directory.Exists(folder), "сессия без единого файла не оставляет пустой папки");

            // A full session with files, bug marks and the clock.
            recorder.Start();
            engine = platform.Engines.Last();
            folder = recorder.SessionFolder!;
            foreach (var (index, bytes) in new[] { (1, 1_400_000L), (2, 1_600_000L) })
            {
                var file = Path.Combine(folder, $"file{index}.mp4");
                File.WriteAllBytes(file, [1]);
                engine.OnSegmentFinished(new SegmentedVideoWriter.Segment(file, index, TimeSpan.FromMinutes(2), bytes, 100, false));
            }
            engine.OnSegmentFinished(new SegmentedVideoWriter.Segment(Path.Combine(root, "чужая", "x.mp4"), 1, TimeSpan.Zero, 5, 1, false));
            Check(recorder is { FilesWritten: 2, BytesWritten: 3_000_000 }, "готовые файлы считаются; файлы другой сессии не в счёт");

            engine.NextMark = default;
            recorder.MarkBug();
            Check(marked == 0 && rejected == 2 && recorder.BugsMarked == 0, "отметка до первого кадра: отказ, счётчик не растёт");
            engine.NextMark = new SegmentedVideoWriter.BugMark("file3_БАГ.mp4", null);
            recorder.MarkBug();
            Check(marked == 1 && recorder.BugsMarked == 1, "«здесь баг»: счётчик вырос, интерфейс получил подтверждение");

            now = now.AddSeconds(65);
            var before = changes;
            recorder.Tick();
            recorder.Tick();
            Check(recorder.Elapsed == TimeSpan.FromSeconds(65) && changes == before + 1, "часы сессии идут; без смены секунды окно не перерисовывается");

            recorder.Stop();
            Check(recorder is { State: RecorderState.Idle, SessionRegion: null, FilesWritten: 2, StatusText: "Запись не идёт" }
                  && recorder.Elapsed == TimeSpan.FromSeconds(65) && recorder.SessionFolder == folder && Directory.Exists(folder)
                  && engine.Calls.Skip(1).SequenceEqual(["stop", "wait", "dispose"]),
                  "стоп: захват остановлен, файлы дописаны, итоги сессии остаются в окне");
            var lastFile = Path.Combine(folder, "file3.mp4");
            engine.OnSegmentFinished(new SegmentedVideoWriter.Segment(lastFile, 3, TimeSpan.FromSeconds(65), 500_000, 50, true));
            Check(recorder.FilesWritten == 3, "последний файл, дописанный после остановки, попадает в итог");

            // «Остановить» while still starting.
            var gate = new TaskCompletionSource();
            platform.StartGate = gate.Task;
            recorder.Start();
            engine = platform.Engines.Last();
            Check(recorder is { State: RecorderState.Starting, StatusText: "Запускаю запись…", FilesWritten: 3 }, "пока захват запускается: «Запускаю запись…»");
            recorder.Stop();
            Check(recorder is { State: RecorderState.Stopping, StatusText: "Сохраняю последний файл…" } && !engine.Calls.Contains("stop"),
                  "стоп во время запуска ждёт своей очереди");
            gate.SetResult();
            await recorder.StopAndWaitAsync();
            Check(recorder.State == RecorderState.Idle && engine.Calls.Skip(1).SequenceEqual(["stop", "wait", "dispose"]) && recorder.FilesWritten == 0,
                  "после запуска запись сразу остановлена, а не осталась висеть");
            platform.StartGate = null;

            // Failures.
            platform.StartError = new InvalidOperationException("Windows не разрешила записывать этот монитор");
            var foldersBefore = Directory.GetDirectories(records).Length;
            recorder.Start();
            engine = platform.Engines.Last();
            Check(recorder is { State: RecorderState.Idle, Message: "Не удалось начать запись: Windows не разрешила записывать этот монитор" }
                  && engine.Calls.Last() == "dispose" && Directory.GetDirectories(records).Length == foldersBefore,
                  "захват не запустился: причина в окне, пустая папка убрана");
            platform.StartError = null;

            recorder.Start();
            engine = platform.Engines.Last();
            Check(recorder.Message is null, "новый старт стирает старое сообщение");
            recorder.Stop();
            engine.OnStreamStopped!(new InvalidOperationException("запоздалый сбой"));
            Check(recorder is { State: RecorderState.Idle, Message: null } && engine.Calls.Last() == "dispose",
                  "запоздалое сообщение от уже остановленного захвата ничего не меняет");

            recorder.Start();
            engine = platform.Engines.Last();
            engine.OnWriterFailure(new IOException("Недостаточно места на диске"));
            Check(recorder is { State: RecorderState.Idle, Message: "Ошибка записи файла: Недостаточно места на диске" },
                  "ошибка записи файла останавливает запись с понятной причиной");

            recorder.Start();
            engine = platform.Engines.Last();
            engine.StopError = new InvalidOperationException("сбой кодировщика");
            recorder.Stop();
            Check(recorder.State == RecorderState.Idle && recorder.Message == "Последний файл мог сохраниться не полностью: сбой кодировщика"
                  && engine.Calls.Last() == "dispose",
                  "сбой при остановке не оставляет запись в подвешенном состоянии");
        }

        // ---------------------------------------------------------------------------------------
        Console.WriteLine("\n16. Окно и меню в области уведомлений: тексты и доступность кнопок");
        {
            var now = new DateTime(2026, 9, 26, 10, 0, 0, DateTimeKind.Local);
            var platform = new FakePlatform { Monitors = [dell, lg] };
            var store = new SettingsStore(Path.Combine(root, "settings", "settings.json"));
            var settings = store.Load();
            var recorder = new RecorderController(settings, platform, Instant(() => now));
            var model = new MainViewModel(settings, store, recorder, platform);
            var changes = 0;
            model.PropertyChanged += (_, _) => changes++;

            Check(model is { FolderText: "Не выбрана", IsFolderMissing: true, CanToggle: false, ToggleText: "Начать запись", IsActive: false }
                  && model.FooterHint == "Чтобы начать, выберите папку для записей." && model.DetailsText is null && model.FolderToOpen is null,
                  "первый запуск: папка не выбрана, кнопка записи недоступна, подсказка «выберите папку»");
            Check(model is { RegionText: "Весь экран «DELL U2720Q»", IsRegionProblem: false, CanUseFullScreen: false }
                  && model.EncoderHint!.StartsWith("Кадр 1706 × 960. Верхний предел — ≈ 368 МБ в час"),
                  $"область по умолчанию: «{model.RegionText}»; {model.EncoderHint![..48]}…");

            var records = Path.Combine(root, "Мои записи");
            Directory.CreateDirectory(records);
            model.OutputFolderPath = records;
            Check(model is { IsFolderMissing: false, CanToggle: true } && model.FolderText == Format.ShortPath(records, 44) && model.FolderToOpen == records && changes == 1
                  && model.FooterHint == "Ctrl+Alt+Shift+R — начать или остановить запись,  Ctrl+Alt+Shift+B — «здесь баг». Работают из любой программы.",
                  "папка выбрана: кнопка доступна, внизу подсказка о сочетаниях клавиш");
            Check(Format.ShortPath(@"C:\Users\Roland\Documents\Работа\Проекты\QA\Записи экрана", 44) == @"C:\…\Работа\Проекты\QA\Записи экрана"
                  && Format.ShortPath(@"D:\Записи", 44) == @"D:\Записи"
                  && Format.ShortPath(@"\\nas\qa\2026\Регресс\Длинное название папки с записями", 44) == @"\\nas\…\Длинное название папки с записями"
                  && Format.ShortPath(@"D:\Папка с названием длиннее любого разумного предела вообще", 30) == @"D:\Папка с…ного предела вообще"
                  && Format.ShortPath("/Users/roland/Documents/Работа/Проекты/QA/Записи", 30) == "/…/Работа/Проекты/QA/Записи",
                  "длинный путь к папке сокращается в середине, по целым именам папок");

            model.Region = Regions.FromSelection(lg, new PixelRect(100, 50, 400, 300)).Region;
            Check(model is { RegionText: "400 × 300 на «LG FULL HD»", CanUseFullScreen: true } && model.EncoderHint!.StartsWith("Кадр 400 × 300."),
                  "выбранная область: размер и монитор, рядом кнопка «Весь экран»");
            platform.Monitors = [dell];
            model.RefreshDisplays();
            Check(model is { RegionText: "Экран «LG FULL HD» не подключён", IsRegionProblem: true, EncoderHint: null }, "монитор области отключён: красная надпись");
            model.UseFullScreen();
            Check(model.Region is { IsFullScreen: true } fallback && fallback.DisplayId == dell.Id && !model.CanUseFullScreen,
                  "«Весь экран» при отключённом мониторе переходит на основной");
            platform.Monitors = [];
            model.Region = null;
            model.RefreshDisplays();
            Check(model is { RegionText: "Нет доступных экранов", IsRegionProblem: true }, "мониторов нет: так и написано");
            platform.Monitors = [dell, lg];
            model.RefreshDisplays();
            model.Region = Regions.FromSelection(lg, new PixelRect(100, 50, 400, 300)).Region;
            model.UseFullScreen();
            Check(model.Region is { IsFullScreen: true } same && same.DisplayId == lg.Id, "«Весь экран» остаётся на мониторе, где была область");

            model.SegmentMinutes = 0;
            var low = model.SegmentMinutes;
            model.SegmentMinutes = 500;
            Check(low == 1 && model.SegmentMinutes == 60 && model.SegmentUnit == "минут", "длина файла держится в пределах 1–60 минут");
            model.SegmentMinutes = 2;
            model.RetentionDays = 1000;
            Check(model is { SegmentUnit: "минуты", RetentionDays: 365, RetentionUnit: "дней" }, "единицы склоняются: 2 минуты, 365 дней");
            model.RetentionDays = 21;
            model.Fps = 7;
            Check(model is { RetentionUnit: "день", Fps: 10 }, "21 день; частота кадров не из списка отклоняется");
            model.AutoDeleteEnabled = false;
            Check(model is { CanEditSettings: true, CanEditRetentionDays: false }, "без автоудаления срок хранения недоступен");
            model.Title = "Регресс 2.14";
            model.Scale = CaptureScale.Native;
            model.Quality = QualityPreset.High;
            model.ShowsCursor = false;
            before16(out var changesBefore);
            model.Title = "Регресс 2.14";
            Check(changes == changesBefore + 1, "окно перечитывает значение, даже если оно не изменилось (в поле мог остаться отклонённый ввод)");

            Check(!File.Exists(store.Path), "настройки не пишутся на диск при каждом нажатии клавиши");
            model.SaveIfNeeded();
            var reloaded = store.Load();
            Check(reloaded is { Title: "Регресс 2.14", SegmentMinutes: 2, RetentionDays: 21, Fps: 10, Scale: CaptureScale.Native, Quality: QualityPreset.High,
                                ShowsCursor: false, AutoDeleteEnabled: false, Region.IsFullScreen: true } && reloaded.OutputFolderPath == records,
                  "настройки сохраняются и читаются при следующем запуске");

            var idleMenu = model.TrayMenu();
            Check(idleMenu.Select(item => item.Text ?? "—").SequenceEqual(
                      ["Запись не идёт", "—", "Начать запись", "Здесь баг", "Выбрать область…", "Открыть папку записей", "—",
                       "Настройки и управление…", "—", "Завершить QA Recorder"])
                  && idleMenu.Where(item => !item.IsEnabled && !item.IsSeparator).Select(item => item.Text).SequenceEqual(["Запись не идёт", "Здесь баг"])
                  && idleMenu[2] is { Command: TrayCommand.ToggleRecording, Shortcut: "Ctrl+Alt+Shift+R" }
                  && idleMenu[3] is { Command: TrayCommand.MarkBug, Shortcut: "Ctrl+Alt+Shift+B" } && idleMenu[^1].Command == TrayCommand.Quit,
                  "меню значка без записи: «Начать запись», «Здесь баг» недоступен");
            Check(model is { TrayTooltip: "QA Recorder — Запись не идёт", Status: StatusKind.Idle }, "подсказка значка без записи");

            model.Region = Regions.FullScreen(dell);
            recorder.Start();
            var engine = platform.Engines.Last();
            var folder = recorder.SessionFolder!;
            File.WriteAllBytes(Path.Combine(folder, "a.mp4"), [1]);
            engine.OnSegmentFinished(new SegmentedVideoWriter.Segment(Path.Combine(folder, "a.mp4"), 1, TimeSpan.FromMinutes(2), 1_400_000, 100, false));
            engine.OnSegmentFinished(new SegmentedVideoWriter.Segment(Path.Combine(folder, "b.mp4"), 2, TimeSpan.FromMinutes(2), 11_600_000, 100, false));
            engine.NextMark = new SegmentedVideoWriter.BugMark("c_БАГ.mp4", null);
            recorder.MarkBug();
            now = now.AddSeconds(4 * 60 + 5);
            recorder.Tick();
            Check(model is { StatusText: "Идёт запись", Status: StatusKind.Recording, DetailsText: "0:04:05 · файлов: 2 · 13 МБ · багов: 1",
                             ToggleText: "Остановить запись", CanToggle: true, CanMarkBug: true, CanEditSettings: false, CanEditRetentionDays: false, IsActive: true }
                  && model.FolderToOpen == folder,
                  $"во время записи: «{model.DetailsText}», настройки заблокированы, «Открыть папку» ведёт в папку сессии");
            var activeMenu = model.TrayMenu();
            Check(activeMenu.Select(item => item.Text ?? "—").Take(5).SequenceEqual(
                      ["Идёт запись", "0:04:05 · файлов: 2 · 13 МБ · багов: 1", "—", "Остановить запись", "Здесь баг"])
                  && activeMenu.Single(item => item.Command == TrayCommand.MarkBug).IsEnabled
                  && !activeMenu.Single(item => item.Command == TrayCommand.SelectRegion).IsEnabled
                  && model.TrayTooltip == "QA Recorder — Идёт запись\n0:04:05 · файлов: 2 · 13 МБ · багов: 1",
                  "меню значка во время записи: итоги, «Остановить запись», выбор области недоступен");

            model.OutputFolderPath = null;
            Check(model.CanToggle && model.FooterHint.StartsWith("Ctrl+Alt+Shift+R"), "идущую запись можно остановить в любом случае");
            model.OutputFolderPath = records;
            recorder.Stop();
            Check(model is { StatusText: "Запись не идёт", Status: StatusKind.Idle, DetailsText: "0:04:05 · файлов: 2 · 13 МБ · багов: 1", CanMarkBug: false,
                             CanEditSettings: true, TrayTooltip: "QA Recorder — Запись не идёт" },
                  "после остановки итоги остаются в окне до следующей записи");

            model.SetHotKeyAvailability(toggle: false, markBug: true);
            Check(model.FooterHint == "Ctrl+Alt+Shift+B — «здесь баг». Работает из любой программы. Сочетание Ctrl+Alt+Shift+R занято другой программой."
                  && model.TrayMenu()[2].Shortcut is null && model.TrayMenu()[3].Shortcut == "Ctrl+Alt+Shift+B",
                  "занятое сочетание клавиш: так и написано, в меню оно не показывается");
            model.SetHotKeyAvailability(toggle: false, markBug: false);
            Check(model.FooterHint == "Сочетания Ctrl+Alt+Shift+R и Ctrl+Alt+Shift+B заняты другой программой и не работают.", "заняты оба сочетания");

            void before16(out int count) => count = changes;
        }


        // ---------------------------------------------------------------------------------------
        Console.WriteLine("\n17. Поведение в течение дня: паузы, сбои захвата, мониторы, диск");
        {
            var now = new DateTime(2026, 9, 26, 10, 0, 0, DateTimeKind.Local);
            var platform = new FakePlatform { Monitors = [dell, lg] };
            var records = Path.Combine(root, "День");
            Directory.CreateDirectory(records);
            var settings = new RecorderSettings { Title = "День", OutputFolderPath = records, AutoDeleteEnabled = false };
            var recorder = new RecorderController(settings, platform, Instant(() => now));
            var model = new MainViewModel(settings, null, recorder, platform);
            var notices = new List<string>();
            recorder.Notified += (title, text) => notices.Add($"{title}: {text}");
            var marked = 0;
            recorder.BugMarked += () => marked++;
            FakeRecordingEngine engine;

            void Pass(double seconds)
            {
                now = now.AddSeconds(seconds);
                recorder.Tick();
            }

            void Begin()
            {
                recorder.Start();
                engine = platform.Engines.Last();
            }

            // A system that calls the screen locked from the very start is not believed.
            platform.Locked = true;
            Begin();
            Pass(60);
            Check(recorder.State == RecorderState.Recording, "Windows с первой минуты отвечает «экран заблокирован», хотя запись запустил человек: ответу не верим");
            recorder.Stop();
            platform.Locked = false;

            // Lock and unlock.
            Begin();
            Pass(60);
            platform.Locked = true;
            recorder.Pause(PauseReason.ScreenLocked);
            Check(recorder is { State: RecorderState.Paused, StatusText: "Пауза: экран заблокирован" } && engine.Calls.Last() == "stop"
                  && model.Status == StatusKind.Paused && recorder.SessionRegion is not null,
                  "экран заблокирован: запись на паузе, текущий файл закрыт, рамка остаётся (оранжевая)");
            Pass(3600);
            Check(recorder.State == RecorderState.Paused && recorder.Elapsed == TimeSpan.FromSeconds(60) && notices.Count == 0,
                  "час под блокировкой: пауза держится, время записи не идёт");
            platform.Locked = false;
            recorder.Resume(PauseReason.ScreenLocked);
            Pass(30);
            Check(recorder is { State: RecorderState.Recording, StatusText: "Идёт запись" } && platform.Engines.Last() == engine
                  && engine.Calls.Count(call => call.StartsWith("start")) == 2 && recorder.Elapsed == TimeSpan.FromSeconds(90),
                  "разблокировали: запись продолжается в той же сессии, в счёт идёт только записанное время (1:30)");

            // Several reasons at once.
            recorder.Pause(PauseReason.DisplaySleep);
            recorder.Pause(PauseReason.ScreenLocked);
            recorder.Pause(PauseReason.ScreenLocked);
            platform.Locked = true;
            Check(recorder.StatusText == "Пауза: экран заблокирован, дисплей выключен" && engine.Calls.Count(call => call == "stop") == 2,
                  "дисплей погас, потом блокировка: причины перечислены, захват остановлен один раз");
            recorder.Resume(PauseReason.DisplaySleep);
            Check(recorder is { State: RecorderState.Paused, StatusText: "Пауза: экран заблокирован" }, "дисплей включился, но экран ещё заблокирован: пауза");
            recorder.MarkBug();
            Check(marked == 1 && recorder.BugsMarked == 1, "«здесь баг» на паузе помечает последний записанный файл");
            platform.Locked = false;
            recorder.Resume(PauseReason.ScreenLocked);
            Check(recorder.State == RecorderState.Recording, "последняя причина снята: запись идёт");

            recorder.Pause(PauseReason.SystemSleep);
            recorder.Pause(PauseReason.UserSwitched);
            Check(recorder.StatusText == "Пауза: компьютер в режиме сна, активен другой пользователь", "сон и смена пользователя тоже ставят паузу");
            recorder.Resume(PauseReason.SystemSleep);
            recorder.Resume(PauseReason.UserSwitched);

            // Messages from Windows that never came.
            recorder.Pause(PauseReason.SystemSleep);
            Pass(1);
            Check(recorder.State == RecorderState.Paused, "компьютер засыпает: пауза");
            Pass(8 * 3600);
            Check(recorder.State == RecorderState.Recording, "проснулся, а сообщение о пробуждении потерялось: запись продолжается сама");
            platform.Locked = true;
            Pass(31);
            Check(recorder is { State: RecorderState.Paused, StatusText: "Пауза: экран заблокирован" },
                  "сообщение о блокировке потерялось: через полминуты запись всё равно на паузе");
            platform.Locked = false;
            Pass(31);
            Check(recorder.State == RecorderState.Recording, "и снимается с паузы, когда экран разблокирован");

            // A missed "unlocked" message.
            recorder.Pause(PauseReason.ScreenLocked);
            Pass(31);
            Check(recorder.State == RecorderState.Recording, "сообщение о разблокировке потерялось: через полминуты запись продолжается сама");
            platform.Locked = null;
            recorder.Pause(PauseReason.ScreenLocked);
            Pass(31);
            Check(recorder.State == RecorderState.Paused, "система не говорит, заблокирован ли экран: пауза не снимается наугад");
            platform.Locked = false;
            recorder.Resume(PauseReason.ScreenLocked);
            recorder.Stop();
            Check(recorder.State == RecorderState.Idle && engine.Calls.TakeLast(3).SequenceEqual(["stop", "wait", "dispose"]), "стоп после всех пауз");

            // Locked while the capture is still starting; a stale pause does not hold a new recording.
            recorder.Pause(PauseReason.ScreenLocked);
            Begin();
            Check(recorder.State == RecorderState.Recording, "пауза, оставшаяся с прошлого раза, не мешает начать новую запись");
            recorder.Stop();
            var gate = new TaskCompletionSource();
            platform.StartGate = gate.Task;
            Begin();
            recorder.Pause(PauseReason.ScreenLocked);
            Check(recorder.State == RecorderState.Starting, "блокировка во время запуска ждёт конца запуска");
            gate.SetResult();
            platform.StartGate = null;
            Check(recorder.State == RecorderState.Paused && engine.Calls.Last() == "stop", "запуск закончился: запись сразу на паузе");
            recorder.Stop();
            Check(recorder.State == RecorderState.Idle && !recorder.SessionFolder!.Contains("нет") && !Directory.Exists(recorder.SessionFolder),
                  "стоп на паузе; сессия без файлов не оставляет папки");

            // The capture breaks.
            Begin();
            engine.OnStreamStopped!(new InvalidOperationException("Сбой видеодрайвера"));
            Check(recorder is { State: RecorderState.Recording, Message: null } && platform.Engines.Last() == engine
                  && engine.Calls.Count(call => call.StartsWith("start")) == 2 && notices.Count == 0,
                  "захват оборвался: перезапущен без шума, запись идёт");
            engine.OnStreamStopped!(new InvalidOperationException("Сбой видеодрайвера"));
            engine.OnStreamStopped!(new InvalidOperationException("Сбой видеодрайвера"));
            Check(recorder.State == RecorderState.Recording && engine.Calls.Count(call => call.StartsWith("start")) == 4, "второй и третий обрыв подряд: ещё перезапускаем");
            engine.OnStreamStopped!(new InvalidOperationException("Сбой видеодрайвера"));
            Check(recorder is { State: RecorderState.Idle, Message: "Запись прервалась: Сбой видеодрайвера" }
                  && notices.SequenceEqual(["Запись остановлена: Запись прервалась: Сбой видеодрайвера"]),
                  "четвёртый обрыв за пять минут: запись остановлена, причина в окне и в уведомлении Windows");
            notices.Clear();

            Begin();
            for (var i = 0; i < 6; i++)
            {
                engine.OnStreamStopped!(new InvalidOperationException("Сбой видеодрайвера"));
                Pass(6 * 60);
            }
            Check(recorder.State == RecorderState.Recording && notices.Count == 0, "редкие обрывы (раз в шесть минут) запись не останавливают");
            platform.StartError = new InvalidOperationException("Видеокарта недоступна");
            engine.OnStreamStopped!(new InvalidOperationException("Сбой видеодрайвера"));
            platform.StartError = null;
            Check(recorder is { State: RecorderState.Idle, Message: "Запись прервалась: Видеокарта недоступна" } && notices.Count == 1,
                  "перезапуск не удаётся три раза подряд: запись остановлена с последней причиной");
            notices.Clear();

            Begin();
            recorder.Pause(PauseReason.ScreenLocked);
            platform.StartError = new InvalidOperationException("Видеокарта недоступна");
            recorder.Resume(PauseReason.ScreenLocked);
            platform.StartError = null;
            Check(recorder is { State: RecorderState.Idle, Message: "Не удалось продолжить запись после паузы: Видеокарта недоступна" } && notices.Count == 1,
                  "после паузы захват не запустился: запись остановлена, пользователь извещён");
            notices.Clear();

            // The monitor with the region goes away.
            settings.Region = Regions.FromSelection(lg, new PixelRect(100, 50, 400, 300)).Region;
            Begin();
            platform.Monitors = [dell];
            engine.OnStreamStopped!(new InvalidOperationException("Монитор отключён или Windows прекратила запись экрана."));
            Check(recorder is { State: RecorderState.Paused, StatusText: "Пауза: экран отключён" } && notices.Count == 0,
                  "монитор с областью пропал: пауза, а не остановка (монитор мог просто уснуть)");
            Pass(10);
            platform.Monitors = [dell, lg];
            recorder.DisplaysChanged();
            Check(recorder.State == RecorderState.Recording && engine.Calls.Last().StartsWith("start LG FULL HD 100,50 400×300") && platform.Engines.Last() == engine,
                  "монитор вернулся через 10 секунд: запись продолжается");

            platform.Monitors = [dell];
            recorder.DisplaysChanged();
            Check(recorder.State == RecorderState.Paused && engine.Calls.Last() == "stop", "Windows сообщила, что монитор отключён: пауза");
            Pass(2);
            Pass(29);
            Check(recorder.State == RecorderState.Paused, "29 секунд без монитора: ещё ждём");
            Pass(2);
            Check(recorder is { State: RecorderState.Idle, Message: "Экран «LG FULL HD» отключён — запись остановлена." }
                  && notices.SequenceEqual(["Запись остановлена: Экран «LG FULL HD» отключён — запись остановлена."]),
                  "монитора нет полминуты: запись остановлена, пользователь извещён");
            notices.Clear();

            platform.Monitors = [dell, lg];
            Begin();
            platform.Locked = true;
            recorder.Pause(PauseReason.ScreenLocked);
            platform.Monitors = [dell];
            recorder.DisplaysChanged();
            Pass(3600);
            Check(recorder is { State: RecorderState.Paused, StatusText: "Пауза: экран заблокирован" } && notices.Count == 0,
                  "монитор уснул под блокировкой и пропал из системы на час: запись не остановлена");
            platform.Locked = false;
            recorder.Resume(PauseReason.ScreenLocked);
            Check(recorder is { State: RecorderState.Paused, StatusText: "Пауза: экран отключён" }, "разблокировали, а монитор ещё не проснулся: ждём его");
            platform.Monitors = [dell, lg];
            Pass(4);
            Check(recorder.State == RecorderState.Recording && notices.Count == 0, "монитор проснулся: запись продолжается без участия пользователя");
            recorder.Stop();

            // Resolution and arrangement.
            settings.Region = null;
            Begin();
            Check(engine.Configuration is { FirstIndex: 1, Encoder: { Width: 1706, Height: 960 } }, "весь основной монитор 2560×1440 при 150 %: кадр 1706×960");
            engine.NextFileIndex = 4;
            var before = engine;
            var smaller = dell with { Width = 1920, Height = 1080, Scaling = 1.0 };
            platform.Monitors = [smaller, lg];
            recorder.DisplaysChanged();
            engine = platform.Engines.Last();
            Check(engine != before && before.Calls.Skip(1).SequenceEqual(["stop", "wait", "dispose"])
                  && engine.Configuration is { FirstIndex: 4, Encoder: { Width: 1920, Height: 1080 } } && engine.Configuration.Directory == recorder.SessionFolder
                  && recorder is { State: RecorderState.Recording, SessionRegion.Area: { Width: 1920, Height: 1080 } } && notices.Count == 0,
                  "разрешение монитора сменилось: запись продолжается в той же папке с новым размером кадра, файлы нумеруются дальше (с 004)");
            recorder.DisplaysChanged();
            Check(engine.Calls.Count == 1, "сообщение Windows о мониторах без перемен для нашей области ничего не трогает");
            platform.Monitors = [smaller with { Handle = 77, X = -1920 }, lg];
            recorder.DisplaysChanged();
            Check(platform.Engines.Last() == engine && engine.Calls.Count == 3 && engine.Calls[1] == "stop" && engine.Calls[2].StartsWith("start")
                  && recorder.SessionRegion!.ScreenRect.X == -1920,
                  "монитор переставлен на рабочем столе: захват перенастроен, рамка переехала, файлы те же");
            recorder.Stop();
            platform.Monitors = [dell, lg];

            // Disk space.
            platform.Free = 1_500_000_000;
            recorder.Start();
            Check(recorder is { State: RecorderState.Idle, Message: "На диске меньше 2 ГБ свободного места — освободите место или выберите другую папку." },
                  "на диске меньше 2 ГБ: запись не начинается");
            platform.Free = null;
            Begin();
            Pass(31);
            Check(recorder.State == RecorderState.Recording, "свободное место узнать не удалось (сетевая папка): запись разрешена");
            platform.Free = 1_900_000_000;
            Pass(31);
            Check(recorder is { State: RecorderState.Idle, Message: "На диске осталось меньше 2 ГБ — запись остановлена." }
                  && notices.SequenceEqual(["Запись остановлена: На диске осталось меньше 2 ГБ — запись остановлена."]),
                  "место кончается во время записи: запись остановлена заранее, пользователь извещён");
            platform.Free = 500_000_000_000;
            notices.Clear();

            // Old recordings.
            string OldSession(string name, int daysAgo, bool ours)
            {
                var folder = Path.Combine(records, name);
                Directory.CreateDirectory(folder);
                if (ours) new SessionMarker(name, now.AddDays(-daysAgo)).Write(folder);
                File.WriteAllBytes(Path.Combine(folder, "запись.mp4"), [1]);
                foreach (var file in Directory.GetFiles(folder)) File.SetLastWriteTime(file, now.AddDays(-daysAgo));
                Directory.SetLastWriteTime(folder, now.AddDays(-daysAgo));
                return folder;
            }

            var expired = OldSession("Старая сессия", 10, ours: true);
            var recent = OldSession("Вчерашняя сессия", 1, ours: true);
            var foreign = OldSession("Чужая папка", 400, ours: false);
            Pass(3601);
            Check(Directory.Exists(expired), "автоудаление выключено: старые записи на месте");
            settings.AutoDeleteEnabled = true;
            settings.RetentionDays = 3;
            Pass(3601);
            Check(!Directory.Exists(expired) && Directory.Exists(recent) && Directory.Exists(foreign),
                  "раз в час, даже без записи: сессия старше 3 дней удалена, вчерашняя и чужая папка целы");
            expired = OldSession("Старая сессия 2", 10, ours: true);
            Begin();
            var active = recorder.SessionFolder!;
            Check(!Directory.Exists(expired), "старые записи убираются и при каждом старте записи");
            File.WriteAllBytes(Path.Combine(active, "файл.mp4"), [1]);
            foreach (var file in Directory.GetFiles(active)) File.SetLastWriteTime(file, now.AddDays(-30));
            Directory.SetLastWriteTime(active, now.AddDays(-30));
            Pass(3601);
            Check(Directory.Exists(active) && recorder.State == RecorderState.Recording, "папку идущей сессии автоудаление не трогает, что бы ни показывали даты");
            recorder.Stop();
        }

        // ---------------------------------------------------------------------------------------
        Console.WriteLine("\n18. Сообщения Windows о сеансе и питании");
        {
            static string Read(SystemSignal? signal) => signal is { } known ? $"{(known.Holds ? "пауза" : "продолжить")}: {known.Reason.Text()}" : "—";

            Check(Read(SystemSignals.FromSessionChange(7)) == "пауза: экран заблокирован" && Read(SystemSignals.FromSessionChange(8)) == "продолжить: экран заблокирован",
                  "блокировка и разблокировка экрана");
            Check(Read(SystemSignals.FromSessionChange(2)) == "пауза: активен другой пользователь" && Read(SystemSignals.FromSessionChange(4)) == "пауза: активен другой пользователь"
                  && Read(SystemSignals.FromSessionChange(1)) == "продолжить: активен другой пользователь" && Read(SystemSignals.FromSessionChange(3)) == "продолжить: активен другой пользователь",
                  "экран ушёл к другому пользователю или удалённому рабочему столу и вернулся");
            Check(SystemSignals.FromSessionChange(5) is null && SystemSignals.FromSessionChange(6) is null && SystemSignals.FromSessionChange(0) is null,
                  "вход и выход других пользователей нас не касаются");
            Check(Read(SystemSignals.FromPowerEvent(4)) == "пауза: компьютер в режиме сна" && Read(SystemSignals.FromPowerEvent(0x12)) == "продолжить: компьютер в режиме сна"
                  && Read(SystemSignals.FromPowerEvent(7)) == "продолжить: компьютер в режиме сна" && SystemSignals.FromPowerEvent(0xA) is null,
                  "сон и пробуждение; переход на батарею — не причина для паузы");
            var display = new Guid("6FE69556-704A-47A0-8F24-C28D936FDA47");
            Check(Read(SystemSignals.FromPowerSetting(display, 0)) == "пауза: дисплей выключен" && Read(SystemSignals.FromPowerSetting(display, 1)) == "продолжить: дисплей выключен"
                  && Read(SystemSignals.FromPowerSetting(display, 2)) == "продолжить: дисплей выключен" && SystemSignals.FromPowerSetting(Guid.NewGuid(), 0) is null,
                  "дисплей выключен, включён, приглушён; чужие настройки питания пропускаются");
        }

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        Console.WriteLine(failures == 0 ? "\nВсе проверки приложения пройдены." : $"\nПровалено проверок приложения: {failures}");
        return failures;
    }
}

/// <summary>Monitors and capture engines made of air: what the recorder asks of the system is written down.</summary>
internal sealed class FakePlatform : IRecordingPlatform
{
    public IReadOnlyList<DisplayInfo> Monitors { get; set; } = [];
    public List<FakeRecordingEngine> Engines { get; } = [];

    /// <summary>Every capture start fails with this while it is set.</summary>
    public Exception? StartError { get; set; }

    /// <summary>A capture start does not complete until this does.</summary>
    public Task? StartGate { get; set; }

    public long? Free { get; set; } = 500_000_000_000;
    public bool? Locked { get; set; } = false;

    public IReadOnlyList<DisplayInfo> Displays() => Monitors;

    public IRecordingEngine CreateEngine(SegmentedVideoWriter.Configuration configuration,
                                         Action<SegmentedVideoWriter.Segment> onSegmentFinished, Action<Exception> onWriterFailure)
    {
        var engine = new FakeRecordingEngine(this, configuration, onSegmentFinished, onWriterFailure);
        Engines.Add(engine);
        return engine;
    }

    public long? FreeSpace(string folder) => Free;

    public bool? IsSessionLocked() => Locked;
}

internal sealed class FakeRecordingEngine(FakePlatform platform, SegmentedVideoWriter.Configuration configuration,
                                          Action<SegmentedVideoWriter.Segment> onSegmentFinished, Action<Exception> onWriterFailure) : IRecordingEngine
{
    public SegmentedVideoWriter.Configuration Configuration { get; } = configuration;
    public Action<SegmentedVideoWriter.Segment> OnSegmentFinished { get; } = onSegmentFinished;
    public Action<Exception> OnWriterFailure { get; } = onWriterFailure;
    public List<string> Calls { get; } = [];
    public Exception? StopError { get; set; }
    public SegmentedVideoWriter.BugMark NextMark { get; set; } = new("файл_БАГ.mp4", null);

    public Action<Exception>? OnStreamStopped { get; set; }

    public int NextFileIndex { get; set; } = 1;

    public async Task StartStreamAsync(ResolvedRegion region, int fps, bool showsCursor)
    {
        Calls.Add($"start {region.Display.Name} {region.Area.X},{region.Area.Y} {region.Area.Width}×{region.Area.Height} {fps} к/с "
                  + (showsCursor ? "с курсором" : "без курсора"));
        if (platform.StartGate is { } gate) await gate;
        if (platform.StartError is { } error) throw error;
    }

    public Task StopStreamAsync()
    {
        Calls.Add("stop");
        return StopError is null ? Task.CompletedTask : Task.FromException(StopError);
    }

    public Task<SegmentedVideoWriter.BugMark> MarkBugAsync() => Task.FromResult(NextMark);

    public Task WaitForPendingFilesAsync()
    {
        Calls.Add("wait");
        return Task.CompletedTask;
    }

    public void Dispose() => Calls.Add("dispose");
}
