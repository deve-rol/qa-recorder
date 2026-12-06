using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace QARecorder.Core;

/// <summary>
/// Names of session folders and segment files:
/// <c>&lt;Заголовок&gt;_2026-09-26_14-05-12\&lt;Заголовок&gt;_2026-09-26_14-05-12_001.mp4</c>.
/// Same scheme as the macOS app, so recordings from both look alike.
/// </summary>
public static class FileNaming
{
    public const string FallbackTitle = "Запись";
    public const string BugSuffix = "_БАГ";

    private const int MaxTitleLength = 80;
    private const string Forbidden = "/\\:*?\"<>|";

    /// <summary>Makes a title safe for a file name: no path separators, no characters Windows rejects.</summary>
    public static string SanitizedTitle(string raw)
    {
        var builder = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            builder.Append(IsForbidden(ch) ? '-' : ch);
        }
        var title = string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        title = title.TrimStart('.', '-');

        // Cut by whole characters: a surrogate pair or an emoji sequence must not be split.
        var elements = new StringInfo(title);
        if (elements.LengthInTextElements > MaxTitleLength)
        {
            title = elements.SubstringByTextElements(0, MaxTitleLength);
        }
        title = title.Trim();
        return title.Length == 0 ? FallbackTitle : title;
    }

    public static string Timestamp(DateTime date) =>
        date.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);

    public static string SessionFolderName(string title, DateTime start) =>
        $"{SanitizedTitle(title)}_{Timestamp(start)}";

    public static string SegmentFileName(string title, int index, DateTime start) =>
        $"{SanitizedTitle(title)}_{Timestamp(start)}_{index.ToString("D3", CultureInfo.InvariantCulture)}.mp4";

    /// <summary>
    /// A file with a bug mark: <c>&lt;Заголовок&gt;_2026-09-26_14-05-12_007_БАГ.mp4</c>. The mark goes last,
    /// so sorting by name keeps files in chronological order.
    /// </summary>
    public static string BugFileName(string name)
    {
        var extension = Path.GetExtension(name);
        var baseName = name[..^extension.Length];
        return baseName.EndsWith(BugSuffix, StringComparison.Ordinal) ? name : baseName + BugSuffix + extension;
    }

    /// <summary>
    /// Creates a new session folder inside <paramref name="root"/>, adding " (2)", " (3)"… if the name
    /// is taken, and marks it as ours so retention cleanup never touches foreign folders.
    /// </summary>
    public static string CreateSessionFolder(string root, string title, DateTime start)
    {
        var baseName = SessionFolderName(title, start);
        var candidate = Path.Combine(root, baseName);
        for (var attempt = 2; Directory.Exists(candidate) || File.Exists(candidate); attempt++)
        {
            candidate = Path.Combine(root, $"{baseName} ({attempt})");
        }
        Directory.CreateDirectory(candidate);
        new SessionMarker(SanitizedTitle(title), start).Write(candidate);
        return candidate;
    }

    /// <summary>A session stopped before the first file was written leaves nothing but the marker.</summary>
    public static void RemoveSessionFolderIfEmpty(string folder)
    {
        try
        {
            if (Directory.EnumerateFileSystemEntries(folder).All(entry => Path.GetFileName(entry) == SessionMarker.FileName))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Nothing to clean up, or the folder is in use: leave it to the retention cleanup.
        }
    }

    private static bool IsForbidden(char ch) =>
        Forbidden.Contains(ch) || char.GetUnicodeCategory(ch) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}

/// <summary>Hidden file inside every session folder. Only folders that contain it are ever auto-deleted.</summary>
public sealed record SessionMarker(string Title, DateTimeOffset StartedAt)
{
    public const string FileName = ".qa-recorder-session";

    public string App { get; init; } = "QA Recorder";
    public int Version { get; init; } = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public SessionMarker(string title, DateTime startedAt)
        : this(title, new DateTimeOffset(startedAt.ToUniversalTime()))
    {
    }

    public void Write(string folder)
    {
        var path = Path.Combine(folder, FileName);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
        if (OperatingSystem.IsWindows())
        {
            // A leading dot hides a file on macOS only; Explorer needs the attribute.
            File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Hidden);
        }
    }

    public static bool Exists(string folder) => File.Exists(Path.Combine(folder, FileName));
}
