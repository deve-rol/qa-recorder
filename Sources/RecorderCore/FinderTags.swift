import Foundation

/// Finder tags. Finder keeps them in an extended attribute as a list of "name\ncolour";
/// the public API (`tagNames`) cannot set a colour, so the attribute is written directly.
/// Spotlight indexes it: Finder search and the sidebar "Tags" find such files.
public enum FinderTags {
    public static let bug = "Баг"
    /// Finder colour index: 1 grey, 2 green, 3 purple, 4 blue, 5 yellow, 6 red, 7 orange.
    public static let red = 6

    private static let attribute = "com.apple.metadata:_kMDItemUserTags"

    public static func add(_ name: String, color: Int, to url: URL) {
        var tags = read(url)
        guard !tags.contains(where: { $0.split(separator: "\n").first.map(String.init) == name }) else { return }
        tags.append("\(name)\n\(color)")
        guard let data = try? PropertyListSerialization.data(fromPropertyList: tags, format: .binary, options: 0)
        else { return }
        _ = data.withUnsafeBytes { setxattr(url.path, attribute, $0.baseAddress, data.count, 0, 0) }
    }

    private static func read(_ url: URL) -> [String] {
        let size = getxattr(url.path, attribute, nil, 0, 0, 0)
        guard size > 0 else { return [] }
        var data = Data(count: size)
        let read = data.withUnsafeMutableBytes { getxattr(url.path, attribute, $0.baseAddress, size, 0, 0) }
        guard read == size else { return [] }
        return (try? PropertyListSerialization.propertyList(from: data, format: nil)) as? [String] ?? []
    }
}
