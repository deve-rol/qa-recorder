import Foundation

/// Deletes session folders whose last recorded file is older than the retention period.
public enum RetentionCleaner {
    /// Looks only at direct subfolders of `root` that carry a `SessionMarker`;
    /// anything else in the user's folder is left alone.
    @discardableResult
    public static func removeExpiredSessions(in root: URL, olderThanDays days: Int,
                                             now: Date = Date(), excluding active: URL? = nil) -> [URL] {
        let fm = FileManager.default
        let keys: [URLResourceKey] = [.isDirectoryKey, .isSymbolicLinkKey]
        guard days > 0,
              let children = try? fm.contentsOfDirectory(at: root, includingPropertiesForKeys: keys,
                                                         options: [.skipsHiddenFiles])
        else { return [] }

        let cutoff = now.addingTimeInterval(-Double(days) * 86_400)
        let activePath = active?.resolvingSymlinksInPath().path
        var removed: [URL] = []
        for folder in children {
            let values = try? folder.resourceValues(forKeys: Set(keys))
            guard values?.isDirectory == true, values?.isSymbolicLink != true,
                  folder.resolvingSymlinksInPath().path != activePath,
                  SessionMarker.exists(in: folder),
                  lastActivity(in: folder) < cutoff
            else { continue }
            if (try? fm.removeItem(at: folder)) != nil {
                removed.append(folder)
            }
        }
        return removed
    }

    /// Latest modification date among the folder and its files, i.e. when the session ended.
    static func lastActivity(in folder: URL) -> Date {
        let fm = FileManager.default
        let key = URLResourceKey.contentModificationDateKey
        var latest = (try? folder.resourceValues(forKeys: [key]).contentModificationDate) ?? .distantPast
        let files = (try? fm.contentsOfDirectory(at: folder, includingPropertiesForKeys: [key])) ?? []
        for file in files {
            if let date = try? file.resourceValues(forKeys: [key]).contentModificationDate, date > latest {
                latest = date
            }
        }
        return latest
    }
}
