namespace QARecorder.Core;

/// <summary>Deletes session folders whose last recorded file is older than the retention period.</summary>
public static class RetentionCleaner
{
    /// <summary>
    /// Looks only at direct subfolders of <paramref name="root"/> that carry a <see cref="SessionMarker"/>;
    /// anything else in the user's folder is left alone. Returns the folders it removed.
    /// </summary>
    public static IReadOnlyList<string> RemoveExpiredSessions(string root, int olderThanDays,
                                                              DateTime? now = null, string? excluding = null)
    {
        var removed = new List<string>();
        if (olderThanDays <= 0) return removed;

        string[] children;
        try
        {
            children = Directory.GetDirectories(root);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return removed;
        }

        var cutoff = (now ?? DateTime.Now).ToUniversalTime().AddDays(-olderThanDays);
        var active = excluding is null ? null : Normalized(excluding);
        foreach (var folder in children)
        {
            try
            {
                var attributes = File.GetAttributes(folder);
                // Never follow links or junctions out of the user's folder.
                if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Hidden)) continue;
                if (active is not null && string.Equals(Normalized(folder), active, PathComparison)) continue;
                if (!SessionMarker.Exists(folder) || LastActivity(folder) >= cutoff) continue;
                Directory.Delete(folder, recursive: true);
                removed.Add(folder);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A file is open in a player or the folder is gone already: try again next time.
            }
        }
        return removed;
    }

    /// <summary>Latest modification time (UTC) among the folder and its files, i.e. when the session ended.</summary>
    internal static DateTime LastActivity(string folder)
    {
        var latest = Directory.GetLastWriteTimeUtc(folder);
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var modified = File.GetLastWriteTimeUtc(file);
            if (modified > latest) latest = modified;
        }
        return latest;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static string Normalized(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
