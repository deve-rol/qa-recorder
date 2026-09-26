import Foundation

/// Names of session folders and segment files:
/// `<Заголовок>_2026-09-26_14-05-12/<Заголовок>_2026-09-26_14-05-12_001.mp4`
public enum FileNaming {
    public static let fallbackTitle = "Запись"

    /// Makes a title safe for a file name: no path separators, no characters Finder or Windows reject.
    public static func sanitizedTitle(_ raw: String) -> String {
        let forbidden = CharacterSet(charactersIn: "/\\:*?\"<>|").union(.controlCharacters).union(.newlines)
        var title = raw.trimmingCharacters(in: .whitespacesAndNewlines)
            .components(separatedBy: forbidden).joined(separator: "-")
        title = title.split(separator: " ", omittingEmptySubsequences: true).joined(separator: " ")
        while title.hasPrefix(".") || title.hasPrefix("-") { title.removeFirst() }
        if title.count > 80 { title = String(title.prefix(80)) }
        title = title.trimmingCharacters(in: .whitespaces)
        return title.isEmpty ? fallbackTitle : title
    }

    public static func timestamp(_ date: Date) -> String {
        stampFormatter.string(from: date)
    }

    public static func sessionFolderName(title: String, start: Date) -> String {
        "\(sanitizedTitle(title))_\(timestamp(start))"
    }

    public static func segmentFileName(title: String, index: Int, start: Date) -> String {
        "\(sanitizedTitle(title))_\(timestamp(start))_\(String(format: "%03d", index)).mp4"
    }

    public static let bugSuffix = "_БАГ"

    /// A file with a bug mark: `<Заголовок>_2026-09-26_14-05-12_007_БАГ.mp4`. The mark goes last,
    /// so sorting by name keeps files in chronological order.
    public static func bugFileName(_ name: String) -> String {
        let base = (name as NSString).deletingPathExtension
        guard !base.hasSuffix(bugSuffix) else { return name }
        let ext = (name as NSString).pathExtension
        return base + bugSuffix + (ext.isEmpty ? "" : "." + ext)
    }

    /// Creates a new session folder inside `root`, adding " (2)", " (3)"… if the name is taken,
    /// and marks it as ours so retention cleanup never touches foreign folders.
    public static func createSessionFolder(in root: URL, title: String, start: Date) throws -> URL {
        let fm = FileManager.default
        let base = sessionFolderName(title: title, start: start)
        var candidate = root.appendingPathComponent(base, isDirectory: true)
        var attempt = 2
        while fm.fileExists(atPath: candidate.path) {
            candidate = root.appendingPathComponent("\(base) (\(attempt))", isDirectory: true)
            attempt += 1
        }
        try fm.createDirectory(at: candidate, withIntermediateDirectories: false)
        try SessionMarker(title: sanitizedTitle(title), startedAt: start).write(to: candidate)
        return candidate
    }

    private static let stampFormatter: DateFormatter = {
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyy-MM-dd_HH-mm-ss"
        return formatter
    }()
}

/// Hidden file inside every session folder. Only folders that contain it are ever auto-deleted.
public struct SessionMarker: Codable, Equatable {
    public static let fileName = ".qa-recorder-session"

    public var app = "QA Recorder"
    public var version = 1
    public var title: String
    public var startedAt: Date

    public init(title: String, startedAt: Date) {
        self.title = title
        self.startedAt = startedAt
    }

    public func write(to folder: URL) throws {
        let encoder = JSONEncoder()
        encoder.dateEncodingStrategy = .iso8601
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        try encoder.encode(self).write(to: folder.appendingPathComponent(Self.fileName), options: .atomic)
    }

    public static func exists(in folder: URL) -> Bool {
        FileManager.default.fileExists(atPath: folder.appendingPathComponent(fileName).path)
    }
}
