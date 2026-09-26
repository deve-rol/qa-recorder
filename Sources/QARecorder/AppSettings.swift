import Foundation
import RecorderCore

enum CaptureScale: String, CaseIterable, Codable {
    /// One pixel per point: four times fewer pixels than Retina, text stays readable.
    case standard
    case retina
}

/// User settings, persisted in UserDefaults.
@MainActor
final class AppSettings: ObservableObject {
    static let segmentMinutesRange = 1...60
    static let retentionDaysRange = 1...365
    static let frameRates = [5, 10, 15, 24, 30]

    @Published var title: String { didSet { store(title, .title) } }
    /// No default: the user must pick a folder before the first recording.
    @Published var outputFolderPath: String? { didSet { store(outputFolderPath, .outputFolderPath) } }
    /// `nil` means the whole primary display.
    @Published var region: CaptureRegion? { didSet { storeCodable(region, .region) } }
    @Published var segmentMinutes: Int {
        didSet {
            if !Self.segmentMinutesRange.contains(segmentMinutes) { segmentMinutes = segmentMinutes.clamped(to: Self.segmentMinutesRange) }
            store(segmentMinutes, .segmentMinutes)
        }
    }
    @Published var fps: Int { didSet { store(fps, .fps) } }
    @Published var scale: CaptureScale { didSet { store(scale.rawValue, .scale) } }
    @Published var quality: QualityPreset { didSet { store(quality.rawValue, .quality) } }
    @Published var showsCursor: Bool { didSet { store(showsCursor, .showsCursor) } }
    @Published var autoDeleteEnabled: Bool { didSet { store(autoDeleteEnabled, .autoDeleteEnabled) } }
    @Published var retentionDays: Int {
        didSet {
            if !Self.retentionDaysRange.contains(retentionDays) { retentionDays = retentionDays.clamped(to: Self.retentionDaysRange) }
            store(retentionDays, .retentionDays)
        }
    }

    private let defaults: UserDefaults

    private enum Key: String {
        case title, outputFolderPath, region, segmentMinutes, fps, scale, quality, showsCursor
        case autoDeleteEnabled, retentionDays
    }

    init(defaults: UserDefaults = .standard) {
        self.defaults = defaults
        title = defaults.string(forKey: Key.title.rawValue) ?? ""
        outputFolderPath = defaults.string(forKey: Key.outputFolderPath.rawValue)
        region = defaults.data(forKey: Key.region.rawValue).flatMap { try? JSONDecoder().decode(CaptureRegion.self, from: $0) }
        segmentMinutes = (defaults.object(forKey: Key.segmentMinutes.rawValue) as? Int)
            .map { $0.clamped(to: Self.segmentMinutesRange) } ?? 1
        fps = (defaults.object(forKey: Key.fps.rawValue) as? Int).flatMap { Self.frameRates.contains($0) ? $0 : nil } ?? 10
        scale = defaults.string(forKey: Key.scale.rawValue).flatMap(CaptureScale.init) ?? .standard
        quality = defaults.string(forKey: Key.quality.rawValue).flatMap(QualityPreset.init) ?? .standard
        showsCursor = defaults.object(forKey: Key.showsCursor.rawValue) as? Bool ?? true
        autoDeleteEnabled = defaults.object(forKey: Key.autoDeleteEnabled.rawValue) as? Bool ?? true
        retentionDays = (defaults.object(forKey: Key.retentionDays.rawValue) as? Int)
            .map { $0.clamped(to: Self.retentionDaysRange) } ?? 3
    }

    var outputFolder: URL? {
        outputFolderPath.map { URL(fileURLWithPath: $0, isDirectory: true) }
    }

    /// The region that will actually be recorded: the chosen one or the whole primary display.
    var effectiveRegion: CaptureRegion? {
        region ?? CaptureRegion.defaultRegion
    }

    func encoderSettings(for region: ResolvedRegion) -> EncoderSettings {
        let size = EncoderSettings.frameSize(points: region.rect.size, pixelsPerPoint: region.pixelsPerPoint(for: scale))
        return EncoderSettings(width: size.width, height: size.height, fps: fps, quality: quality)
    }

    private func store(_ value: Any?, _ key: Key) {
        defaults.set(value, forKey: key.rawValue)
    }

    private func storeCodable<T: Encodable>(_ value: T?, _ key: Key) {
        defaults.set(value.flatMap { try? JSONEncoder().encode($0) }, forKey: key.rawValue)
    }
}

extension Comparable {
    func clamped(to range: ClosedRange<Self>) -> Self {
        min(max(self, range.lowerBound), range.upperBound)
    }
}
