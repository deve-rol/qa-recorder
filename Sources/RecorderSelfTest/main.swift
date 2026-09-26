import AVFoundation
import CoreMedia
import CoreVideo
import Foundation
import RecorderCore

// Self-check of RecorderCore on synthetic frames with a simulated clock.
// Run: swift run RecorderSelfTest

var failures = 0

func check(_ condition: Bool, _ message: String) {
    if condition {
        print("  ✓ \(message)")
    } else {
        failures += 1
        print("  ✗ \(message)")
    }
}

func t(_ seconds: Double) -> CMTime { CMTime(seconds: seconds, preferredTimescale: 1_000_000) }

// MARK: - Synthetic "screen": a page of text lines, a blinking caret, typing, page switches, scrolling

final class FakeScreen {
    let width: Int
    let height: Int
    private let pool: CVPixelBufferPool
    private var pageCache: [Int: [UInt8]] = [:]

    init(width: Int, height: Int) {
        self.width = width
        self.height = height
        let attributes: [String: Any] = [
            kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
            kCVPixelBufferWidthKey as String: width,
            kCVPixelBufferHeightKey as String: height,
            kCVPixelBufferIOSurfacePropertiesKey as String: [:] as [String: Any],
        ]
        var pool: CVPixelBufferPool?
        CVPixelBufferPoolCreate(nil, nil, attributes as CFDictionary, &pool)
        self.pool = pool!
    }

    /// Luma of a page: white background with pseudo-random "words" on text lines.
    private func page(_ number: Int) -> [UInt8] {
        if let cached = pageCache[number] { return cached }
        var luma = [UInt8](repeating: 235, count: width * height)
        var rng = SplitMix(seed: UInt64(number) &* 7919 &+ 17)
        for line in stride(from: 60, to: height * 3, by: 22) {
            var x = 40
            while x < width - 80 {
                let word = Int(rng.next() % 70) + 10
                for y in line..<(line + 11) where y < height * 3 {
                    for px in x..<min(x + word, width) {
                        luma[(y % height) * width + px] = 40
                    }
                }
                x += word + 8
            }
        }
        pageCache[number] = luma
        return luma
    }

    func frame(page number: Int, scroll: Int = 0, typed: Int = 0, caretVisible: Bool = true) -> CVPixelBuffer {
        var buffer: CVPixelBuffer?
        CVPixelBufferPoolCreatePixelBuffer(nil, pool, &buffer)
        let pixelBuffer = buffer!
        CVPixelBufferLockBaseAddress(pixelBuffer, [])
        defer { CVPixelBufferUnlockBaseAddress(pixelBuffer, []) }

        let source = page(number)
        let yBase = CVPixelBufferGetBaseAddressOfPlane(pixelBuffer, 0)!.assumingMemoryBound(to: UInt8.self)
        let yStride = CVPixelBufferGetBytesPerRowOfPlane(pixelBuffer, 0)
        source.withUnsafeBufferPointer { src in
            for row in 0..<height {
                let from = ((row + scroll) % height) * width
                (yBase + row * yStride).update(from: src.baseAddress! + from, count: width)
            }
        }
        // Typed characters in an input field, then the caret.
        let fieldY = height - 80
        for char in 0..<typed {
            fill(yBase, yStride, x: 60 + char * 11, y: fieldY, w: 8, h: 14, value: 30)
        }
        if caretVisible {
            fill(yBase, yStride, x: 60 + typed * 11, y: fieldY - 2, w: 2, h: 18, value: 16)
        }

        let uvBase = CVPixelBufferGetBaseAddressOfPlane(pixelBuffer, 1)!.assumingMemoryBound(to: UInt8.self)
        let uvStride = CVPixelBufferGetBytesPerRowOfPlane(pixelBuffer, 1)
        for row in 0..<(height / 2) {
            (uvBase + row * uvStride).update(repeating: 128, count: width)
        }
        return pixelBuffer
    }

    private func fill(_ base: UnsafeMutablePointer<UInt8>, _ stride: Int, x: Int, y: Int, w: Int, h: Int, value: UInt8) {
        for row in max(0, y)..<min(height, y + h) {
            (base + row * stride + max(0, x)).update(repeating: value, count: max(0, min(width, x + w) - max(0, x)))
        }
    }
}

struct SplitMix {
    var state: UInt64
    init(seed: UInt64) { state = seed }
    mutating func next() -> UInt64 {
        state &+= 0x9E37_79B9_7F4A_7C15
        var z = state
        z = (z ^ (z >> 30)) &* 0xBF58_476D_1CE4_E5B9
        z = (z ^ (z >> 27)) &* 0x94D0_49BB_1331_11EB
        return z ^ (z >> 31)
    }
}

// MARK: - Helpers

func makeWriter(dir: URL, fps: Int = 10, quality: QualityPreset = .standard, segment: Double = 60,
                width: Int = 640, height: Int = 400, fragment: Double = 5,
                date: Date) -> (SegmentedVideoWriter, Box<[SegmentedVideoWriter.Segment]>, Box<[Error]>) {
    var encoder = EncoderSettings(width: width, height: height, fps: fps, quality: quality)
    encoder.fragmentInterval = fragment
    var config = SegmentedVideoWriter.Configuration(directory: dir, title: "Тест: корзина/оплата",
                                                    encoder: encoder, segmentDuration: segment)
    config.waitForEncoder = true
    let writer = SegmentedVideoWriter(configuration: config, referenceHostTime: .zero, referenceDate: date)
    let finished = Box<[SegmentedVideoWriter.Segment]>([])
    let errors = Box<[Error]>([])
    let lock = NSLock()
    writer.onSegmentFinished = { segment in lock.withLock { finished.value.append(segment) } }
    writer.onFailure = { error in lock.withLock { errors.value.append(error) } }
    return (writer, finished, errors)
}

final class Box<T>: @unchecked Sendable {
    var value: T
    init(_ value: T) { self.value = value }
}

func waitIdle(_ writer: SegmentedVideoWriter) {
    let done = DispatchSemaphore(value: 0)
    writer.notifyWhenIdle(queue: .global()) { done.signal() }
    done.wait()
}

struct FileReport {
    let duration: Double
    let size: CGSize
    let decodedFrames: Int
    let readerError: Error?
}

func inspect(_ url: URL) async throws -> FileReport {
    let asset = AVURLAsset(url: url)
    let duration = try await asset.load(.duration).seconds
    guard let track = try await asset.loadTracks(withMediaType: .video).first else {
        return FileReport(duration: duration, size: .zero, decodedFrames: 0, readerError: nil)
    }
    let size = try await track.load(.naturalSize)
    let reader = try AVAssetReader(asset: asset)
    let output = AVAssetReaderTrackOutput(track: track, outputSettings: [
        kCVPixelBufferPixelFormatTypeKey as String: kCVPixelFormatType_420YpCbCr8BiPlanarVideoRange,
    ])
    reader.add(output)
    reader.startReading()
    var frames = 0
    while let sample = output.copyNextSampleBuffer() {
        if CMSampleBufferGetImageBuffer(sample) != nil { frames += 1 }
    }
    return FileReport(duration: duration, size: size, decodedFrames: frames,
                      readerError: reader.status == .failed ? reader.error : nil)
}

func mp4Files(in dir: URL) -> [URL] {
    ((try? FileManager.default.contentsOfDirectory(at: dir, includingPropertiesForKeys: nil)) ?? [])
        .filter { $0.pathExtension == "mp4" }
        .sorted { $0.lastPathComponent < $1.lastPathComponent }
}

func approx(_ a: Double, _ b: Double, _ tolerance: Double = 0.15) -> Bool { abs(a - b) <= tolerance }

let referenceDate = ISO8601DateFormatter().date(from: "2026-09-26T10:00:00Z")!

// MARK: - Crash child: writes ~22 s of video, then waits to be killed with SIGKILL

if CommandLine.arguments.count == 3, CommandLine.arguments[1] == "--crash-child" {
    let dir = URL(fileURLWithPath: CommandLine.arguments[2])
    let (writer, _, _) = makeWriter(dir: dir, date: referenceDate)
    let screen = FakeScreen(width: 640, height: 400)
    for i in 0..<220 {
        writer.append(screen.frame(page: i / 50, typed: i % 40), at: t(Double(i) / 10))
    }
    sleep(2)
    print("READY")
    fflush(stdout)
    while true { sleep(60) }
}

let root = FileManager.default.temporaryDirectory.appendingPathComponent("qa-recorder-selftest-\(getpid())")
try? FileManager.default.removeItem(at: root)
try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)

// MARK: 1. File naming

print("1. Имена файлов")
let sanitized = FileNaming.sanitizedTitle("  Регресс 2.14 / корзина: оплата\n ")
check(!sanitized.contains("/") && !sanitized.contains(":") && !sanitized.contains("\n"),
      "запрещённые символы убраны: «\(sanitized)»")
check(FileNaming.sanitizedTitle("   ") == FileNaming.fallbackTitle, "пустой заголовок → «\(FileNaming.fallbackTitle)»")
check(FileNaming.sanitizedTitle("../secret") == "secret", "нельзя выйти из папки через «..»")

// MARK: 2. Segmentation on a simulated timeline

print("2. Нарезка: статичный экран, пауза со сном, нарезка «на лету»")
do {
    let dir = root.appendingPathComponent("segments")
    try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    let (writer, finished, errors) = makeWriter(dir: dir, date: referenceDate)
    let screen = FakeScreen(width: 640, height: 400)

    // 0–20 s activity, 20–90 s static screen (no frames at all), 90–110 s activity.
    var clock = 0.0
    while clock < 110 {
        let active = clock < 20 || clock >= 90
        if active {
            writer.append(screen.frame(page: Int(clock) / 7, typed: Int(clock * 10) % 50), at: t(clock))
        }
        if Int(clock * 10) % 5 == 0 { writer.tick(now: t(clock)) }
        clock = (clock * 10 + 1).rounded() / 10
    }
    // Screen locked at 110 s, Mac asleep for an hour; the host clock resumes at 200 s.
    writer.closeSegment(at: t(110))
    writer.setClockReference(hostTime: t(200), date: referenceDate.addingTimeInterval(3600))
    // 200–275 s continuous activity: the 260 s boundary is crossed by a frame, not by tick().
    clock = 200
    while clock < 275 {
        writer.append(screen.frame(page: Int(clock) / 5, typed: Int(clock * 10) % 50), at: t(clock))
        if Int(clock * 10) % 5 == 0 { writer.tick(now: t(clock)) }
        clock = (clock * 10 + 1).rounded() / 10
    }
    writer.closeSegment(at: t(275))
    waitIdle(writer)

    check(errors.value.isEmpty, "ошибок записи нет \(errors.value)")
    let files = mp4Files(in: dir)
    check(files.count == 4, "создано 4 файла (создано \(files.count))")
    let expected: [(name: String, duration: Double, frames: Int)] = [
        // 200 frames + 2 sharpening repeats once the screen went still at 20 s.
        ("Тест- корзина-оплата_\(FileNaming.timestamp(referenceDate))_001.mp4", 60, 202),
        ("Тест- корзина-оплата_\(FileNaming.timestamp(referenceDate.addingTimeInterval(60)))_002.mp4", 50, 201),
        ("Тест- корзина-оплата_\(FileNaming.timestamp(referenceDate.addingTimeInterval(3600)))_003.mp4", 60, 600),
        ("Тест- корзина-оплата_\(FileNaming.timestamp(referenceDate.addingTimeInterval(3660)))_004.mp4", 15, 150),
    ]
    for (file, want) in zip(files, expected) {
        let report = try await inspect(file)
        check(file.lastPathComponent == want.name, "имя \(file.lastPathComponent)")
        check(approx(report.duration, want.duration),
              "  длительность \(String(format: "%.2f", report.duration)) с (ждём \(Int(want.duration)))")
        check(report.decodedFrames == want.frames && report.readerError == nil,
              "  кадров декодировано \(report.decodedFrames) (ждём \(want.frames))")
        check(report.size == CGSize(width: 640, height: 400), "  размер кадра \(report.size)")
    }
    check(finished.value.count == 4 && finished.value.allSatisfy { $0.bytes > 0 },
          "уведомления о готовых файлах пришли для всех")
}

// MARK: 3. Crash safety

print("3. Аварийное завершение: процесс убит посреди файла")
do {
    let dir = root.appendingPathComponent("crash")
    try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    let child = Process()
    child.executableURL = URL(fileURLWithPath: CommandLine.arguments[0]).standardizedFileURL
    child.arguments = ["--crash-child", dir.path]
    let pipe = Pipe()
    child.standardOutput = pipe
    try child.run()
    var output = ""
    while !output.contains("READY") {
        let data = pipe.fileHandleForReading.availableData
        if data.isEmpty { break }
        output += String(decoding: data, as: UTF8.self)
    }
    kill(child.processIdentifier, SIGKILL)
    child.waitUntilExit()

    let files = mp4Files(in: dir)
    check(files.count == 1, "после сбоя остался 1 файл")
    if let file = files.first {
        let report = try await inspect(file)
        check(report.decodedFrames >= 150 && report.readerError == nil,
              "файл читается: \(report.decodedFrames) кадров, \(String(format: "%.1f", report.duration)) с из 22 записанных")
    }
}

// MARK: 4. Retention

print("4. Автоудаление")
do {
    let dir = root.appendingPathComponent("retention")
    let fm = FileManager.default
    func session(_ name: String, daysAgo: Double, marker: Bool) throws -> URL {
        let folder = dir.appendingPathComponent(name)
        try fm.createDirectory(at: folder, withIntermediateDirectories: true)
        if marker { try SessionMarker(title: name, startedAt: Date()).write(to: folder) }
        let file = folder.appendingPathComponent("video.mp4")
        try Data([1, 2, 3]).write(to: file)
        let date = Date().addingTimeInterval(-daysAgo * 86_400)
        for item in [file, folder.appendingPathComponent(SessionMarker.fileName), folder] where fm.fileExists(atPath: item.path) {
            try fm.setAttributes([.modificationDate: date], ofItemAtPath: item.path)
        }
        return folder
    }
    let expired = try session("expired", daysAgo: 11, marker: true)
    let fresh = try session("fresh", daysAgo: 5, marker: true)
    let foreign = try session("foreign", daysAgo: 30, marker: false)
    let active = try session("active", daysAgo: 30, marker: true)
    let removed = RetentionCleaner.removeExpiredSessions(in: dir, olderThanDays: 10, excluding: active)
    check(removed.map(\.lastPathComponent) == ["expired"], "удалена только просроченная сессия: \(removed.map(\.lastPathComponent))")
    check(!fm.fileExists(atPath: expired.path), "папка старше 10 дней удалена")
    check(fm.fileExists(atPath: fresh.path), "папка младше 10 дней осталась")
    check(fm.fileExists(atPath: foreign.path), "чужая папка без метки не тронута")
    check(fm.fileExists(atPath: active.path), "текущая сессия не тронута")
}

// MARK: 5. Bug marks

print("5. «Здесь баг»")
do {
    let dir = root.appendingPathComponent("bugs")
    try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    let (writer, finished, errors) = makeWriter(dir: dir, date: referenceDate)
    let screen = FakeScreen(width: 640, height: 400)
    var marks: [Double: SegmentedVideoWriter.BugMark] = [:]
    var clock = 0.0
    while clock < 200 {
        writer.append(screen.frame(page: Int(clock) / 5, typed: Int(clock * 10) % 50), at: t(clock))
        if Int(clock * 10) % 5 == 0 { writer.tick(now: t(clock)) }
        // 45 s: in the middle of file 1. 62 s: 2 s into file 2, so file 1 is marked too.
        // 66 s: a second mark in file 2.
        for moment in [45.0, 62.0, 66.0] where abs(clock - moment) < 0.001 {
            marks[moment] = writer.markBug(at: t(clock))
        }
        clock = (clock * 10 + 1).rounded() / 10
    }
    writer.closeSegment(at: t(200))
    waitIdle(writer)
    // Paused: the mark goes to the last written file, renamed right away.
    let pausedMark = writer.markBug(at: t(205))

    func name(_ index: Int, _ start: Double, bug: Bool) -> String {
        "Тест- корзина-оплата_\(FileNaming.timestamp(referenceDate.addingTimeInterval(start)))_"
            + String(format: "%03d", index) + (bug ? FileNaming.bugSuffix : "") + ".mp4"
    }
    check(errors.value.isEmpty, "ошибок записи нет")
    check(marks[45]?.currentFile == name(1, 0, bug: true) && marks[45]?.previousFile == nil,
          "отметка на 45 с помечает текущий файл")
    check(marks[62]?.currentFile == name(2, 60, bug: true) && marks[62]?.previousFile == name(1, 0, bug: true),
          "отметка в начале файла помечает и предыдущий")
    check(marks[66]?.currentFile == name(2, 60, bug: true), "повторная отметка в том же файле ничего не ломает")
    check(pausedMark.currentFile == nil && pausedMark.previousFile == name(4, 180, bug: true),
          "на паузе помечается последний записанный файл")

    let files = mp4Files(in: dir).map(\.lastPathComponent)
    // Every file keeps the configured length; only the last one, cut by the stop, is shorter.
    let expected: [(name: String, duration: Double)] = [
        (name(1, 0, bug: true), 60), (name(2, 60, bug: true), 60), (name(3, 120, bug: false), 60),
        (name(4, 180, bug: true), 20),
    ]
    check(files == expected.map(\.name), "по имени файлы идут по порядку записи: \(files)")
    for want in expected where files.contains(want.name) {
        let url = dir.appendingPathComponent(want.name)
        let report = try await inspect(url)
        let tags = (try? url.resourceValues(forKeys: [.tagNamesKey]).tagNames) ?? []
        let isBug = want.name.hasSuffix(FileNaming.bugSuffix + ".mp4")
        check(approx(report.duration, want.duration) && report.readerError == nil && tags == (isBug ? [FinderTags.bug] : []),
              "  \(want.name.suffix(isBug ? 11 : 7)): \(String(format: "%.2f", report.duration)) с "
              + "(ждём \(Int(want.duration))), теги Finder: \(tags)")
    }
    let second = finished.value.first { $0.index == 2 }
    check(second?.isBug == true && second?.url.lastPathComponent == name(2, 60, bug: true),
          "уведомление о готовом файле сообщает новое имя")
}

// MARK: 6. File size on screen-like content

print("6. Размер: минута «работы QA» (печать, мигающий курсор, 2 смены страницы, 5 с прокрутки), 1440×900, 10 к/с")
for quality in QualityPreset.allCases {
    let dir = root.appendingPathComponent("size-\(quality.rawValue)")
    try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    let (writer, finished, _) = makeWriter(dir: dir, quality: quality, width: 1440, height: 900, date: referenceDate)
    let screen = FakeScreen(width: 1440, height: 900)
    var lastState = ""
    for step in 0..<600 {
        let clock = Double(step) / 10
        let page = clock < 20 ? 0 : clock < 40 ? 1 : 2
        let scroll = clock >= 45 && clock < 50 ? Int((clock - 45) * 10) * 20 : clock >= 50 ? 1000 : 0
        let typed = clock >= 5 && clock < 15 ? Int((clock - 5) * 5) : clock >= 15 ? 50 : 0
        let caret = Int(clock * 2) % 2 == 0
        // ScreenCaptureKit only delivers a frame when the picture changed.
        let state = "\(page)-\(scroll)-\(typed)-\(caret)"
        if state != lastState {
            writer.append(screen.frame(page: page, scroll: scroll, typed: typed, caretVisible: caret), at: t(clock))
            lastState = state
        }
        if step % 5 == 0 { writer.tick(now: t(clock)) }
    }
    writer.closeSegment(at: t(60))
    waitIdle(writer)
    let bytes = finished.value.first?.bytes ?? 0
    let perHour = Double(bytes) * 60 / 1_000_000
    let limit = EncoderSettings(width: 1440, height: 900, fps: 10, quality: quality).megabytesPerHour
    print(String(format: "  %@: %.2f МБ за минуту → ≈ %.0f МБ в час (оценка в настройках: до %.0f МБ/ч)",
                 quality.rawValue, Double(bytes) / 1_000_000, perHour, limit))
}

try? FileManager.default.removeItem(at: root)
print(failures == 0 ? "\nВсе проверки пройдены." : "\nПровалено проверок: \(failures)")
exit(failures == 0 ? 0 : 1)
