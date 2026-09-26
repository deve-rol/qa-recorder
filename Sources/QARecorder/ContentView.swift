import RecorderCore
import SwiftUI

struct WindowActions {
    let chooseFolder: () -> Void
    let selectRegion: () -> Void
    let useFullScreen: () -> Void
    let toggleRecording: () -> Void
    let markBug: () -> Void
}

/// The main window: session settings, quality, retention and the start/stop button.
struct ContentView: View {
    @ObservedObject var settings: AppSettings
    @ObservedObject var recorder: RecorderController
    let actions: WindowActions

    var body: some View {
        VStack(spacing: 0) {
            Form {
                sessionSection
                recordingSection
                retentionSection
            }
            .formStyle(.grouped)
            .disabled(recorder.isActive)

            Divider()
            footer
        }
        .frame(minWidth: 520, idealWidth: 560, minHeight: 600, idealHeight: 840)
    }

    // MARK: Sections

    private var sessionSection: some View {
        Section {
            TextField("Заголовок", text: $settings.title, prompt: Text("Например: Регресс 2.14 — корзина"))

            LabeledContent("Папка для записей") {
                HStack {
                    if let path = settings.outputFolderPath {
                        Text((path as NSString).abbreviatingWithTildeInPath)
                            .lineLimit(1)
                            .truncationMode(.middle)
                            .help(path)
                    } else {
                        Text("Не выбрана").foregroundStyle(.red)
                    }
                    Button("Выбрать…", action: actions.chooseFolder)
                }
            }

            LabeledContent("Область записи") {
                HStack {
                    regionDescription
                    Button("Выбрать…", action: actions.selectRegion)
                    if let region = settings.region, !region.isFullScreen {
                        Button("Весь экран", action: actions.useFullScreen)
                    }
                }
            }
        } header: {
            Text("Сессия")
        } footer: {
            Text("Заголовок попадает в имя папки сессии и каждого файла. На каждую запись создаётся отдельная папка.")
                .foregroundStyle(.secondary)
        }
    }

    private var recordingSection: some View {
        Section("Запись") {
            LabeledContent("Длина одного файла") {
                numberField($settings.segmentMinutes, range: AppSettings.segmentMinutesRange,
                            unit: Format.plural(settings.segmentMinutes, "минута", "минуты", "минут"))
            }
            Picker("Кадров в секунду", selection: $settings.fps) {
                ForEach(AppSettings.frameRates, id: \.self) { Text("\($0)").tag($0) }
            }
            Picker("Чёткость", selection: $settings.scale) {
                Text("Обычная (1x) — легче").tag(CaptureScale.standard)
                Text("Retina (2x) — чётче, тяжелее").tag(CaptureScale.retina)
            }
            Picker("Качество", selection: $settings.quality) {
                Text("Экономное").tag(QualityPreset.economy)
                Text("Стандартное").tag(QualityPreset.standard)
                Text("Высокое").tag(QualityPreset.high)
            }
            Toggle("Показывать курсор мыши", isOn: $settings.showsCursor)
            if let resolved = settings.effectiveRegion?.resolve() {
                let encoder = settings.encoderSettings(for: resolved)
                Text("Кадр \(encoder.width) × \(encoder.height). Верхний предел — ≈ \(Format.megabytes(encoder.megabytesPerHour)) "
                     + "в час, если на экране всё время что-то движется. В обычной работе файлы в разы меньше: "
                     + "пока экран не меняется, запись почти ничего не весит.")
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }
        }
    }

    private var retentionSection: some View {
        Section {
            Toggle("Удалять старые записи автоматически", isOn: $settings.autoDeleteEnabled)
            LabeledContent("Хранить записи") {
                numberField($settings.retentionDays, range: AppSettings.retentionDaysRange,
                            unit: Format.plural(settings.retentionDays, "день", "дня", "дней"))
            }
            .disabled(!settings.autoDeleteEnabled)
        } header: {
            Text("Хранение")
        } footer: {
            Text("Папка сессии удаляется целиком, когда с её последнего файла прошло указанное число дней. "
                 + "Удаляются только папки, созданные QA Recorder.")
                .foregroundStyle(.secondary)
        }
    }

    private var footer: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(alignment: .center, spacing: 10) {
                Circle()
                    .fill(statusColor)
                    .frame(width: 10, height: 10)
                VStack(alignment: .leading, spacing: 2) {
                    Text(recorder.statusText).font(.headline)
                    if recorder.isActive || recorder.filesWritten > 0 {
                        Text("\(Format.duration(recorder.elapsed)) · файлов: \(recorder.filesWritten) · "
                             + Format.bytes(recorder.bytesWritten)
                             + (recorder.bugsMarked > 0 ? " · багов: \(recorder.bugsMarked)" : ""))
                            .font(.callout)
                            .foregroundStyle(.secondary)
                            .monospacedDigit()
                    }
                }
                Spacer()
                if let folder = folderToOpen {
                    Button("Открыть папку") { NSWorkspace.shared.open(folder) }
                }
            }

            if let message = recorder.message {
                Text(message)
                    .font(.callout)
                    .foregroundStyle(.red)
                    .fixedSize(horizontal: false, vertical: true)
            }

            HStack(spacing: 10) {
                if recorder.isActive {
                    Button(action: actions.markBug) {
                        Label("Здесь баг", systemImage: "ladybug.fill")
                            .frame(maxWidth: .infinity)
                    }
                    .buttonStyle(.bordered)
                    .controlSize(.large)
                    .disabled(!canMarkBug)
                    .help("Файл с этим моментом получит в конце имени «_БАГ» и красный тег Finder «Баг». "
                          + "Если файл начался меньше 30 секунд назад, помечается и предыдущий.")
                }
                Button(action: actions.toggleRecording) {
                    Label(recorder.isActive ? "Остановить запись" : "Начать запись",
                          systemImage: recorder.isActive ? "stop.fill" : "record.circle")
                        .frame(maxWidth: .infinity)
                }
                .buttonStyle(.borderedProminent)
                .tint(recorder.isActive ? .red : .accentColor)
                .controlSize(.large)
                .disabled(isButtonDisabled)
            }

            if settings.outputFolderPath == nil && !recorder.isActive {
                Text("Чтобы начать, выберите папку для записей.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            } else {
                Text("\(GlobalHotKey.toggleRecording.display) — начать или остановить запись,  "
                     + "\(GlobalHotKey.markBug.display) — «здесь баг». Работают из любого приложения.")
                    .font(.caption)
                    .foregroundStyle(.secondary)
            }
        }
        .padding(16)
    }

    // MARK: Helpers

    @ViewBuilder
    private var regionDescription: some View {
        if let region = settings.effectiveRegion {
            if region.resolve() == nil {
                Text("Экран «\(region.displayName)» не подключён").foregroundStyle(.red)
            } else if region.isFullScreen {
                Text("Весь экран «\(region.displayName)»").lineLimit(1).truncationMode(.tail)
            } else {
                Text("\(Int(region.rect.width)) × \(Int(region.rect.height)) на «\(region.displayName)»")
                    .lineLimit(1).truncationMode(.tail)
            }
        } else {
            Text("Нет доступных экранов").foregroundStyle(.red)
        }
    }

    private func numberField(_ value: Binding<Int>, range: ClosedRange<Int>, unit: String) -> some View {
        HStack(spacing: 6) {
            TextField("", value: value, format: .number)
                .labelsHidden()
                .multilineTextAlignment(.trailing)
                .frame(width: 48)
            Stepper("", value: value, in: range).labelsHidden()
            Text(unit).frame(width: 60, alignment: .leading)
        }
    }

    private var statusColor: Color {
        switch recorder.state {
        case .idle: .secondary
        case .starting, .recording, .stopping: .red
        case .paused: .orange
        }
    }

    private var isButtonDisabled: Bool {
        switch recorder.state {
        case .starting, .stopping: true
        case .idle: settings.outputFolderPath == nil
        case .recording, .paused: false
        }
    }

    private var canMarkBug: Bool {
        switch recorder.state {
        case .recording, .paused: true
        case .idle, .starting, .stopping: false
        }
    }

    private var folderToOpen: URL? {
        let candidates = [recorder.sessionFolder, settings.outputFolder].compactMap { $0 }
        return candidates.first { FileManager.default.fileExists(atPath: $0.path) }
    }
}

enum Format {
    /// Russian plural forms: 1 минута, 2 минуты, 5 минут.
    static func plural(_ n: Int, _ one: String, _ few: String, _ many: String) -> String {
        let mod10 = n % 10
        let mod100 = n % 100
        if mod10 == 1 && mod100 != 11 { return one }
        if (2...4).contains(mod10) && !(12...14).contains(mod100) { return few }
        return many
    }

    static func duration(_ interval: TimeInterval) -> String {
        let total = Int(interval)
        return String(format: "%d:%02d:%02d", total / 3600, total / 60 % 60, total % 60)
    }

    static func bytes(_ bytes: Int64) -> String {
        megabytes(Double(bytes) / 1_000_000)
    }

    static func megabytes(_ megabytes: Double) -> String {
        let text = megabytes >= 1000
            ? String(format: "%.1f ГБ", megabytes / 1000)
            : megabytes >= 10 ? String(format: "%.0f МБ", megabytes) : String(format: "%.1f МБ", megabytes)
        return text.replacingOccurrences(of: ".", with: ",")
    }
}
