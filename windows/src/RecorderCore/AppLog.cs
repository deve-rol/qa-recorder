using System.Globalization;

namespace QARecorder.Core;

/// <summary>
/// A plain text log next to the settings. Nobody watches a console in a tray application, so
/// this file is what a user sends when something went wrong.
/// </summary>
public static class AppLog
{
    private const long MaxBytes = 1_000_000;
    private static readonly Lock Gate = new();
    private static string? path;

    /// <summary><c>%LocalAppData%\QA Recorder\log.txt</c></summary>
    public static string DefaultPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QA Recorder", "log.txt");

    /// <summary>Where the log goes; <c>null</c> until <see cref="Start"/>, and then nothing is written.</summary>
    public static string? Path
    {
        get
        {
            lock (Gate) return path;
        }
    }

    /// <summary>Starts logging into <paramref name="file"/>. A log that grew large is kept once as «.old».</summary>
    public static void Start(string file)
    {
        lock (Gate)
        {
            try
            {
                if (System.IO.Path.GetDirectoryName(file) is { Length: > 0 } folder) Directory.CreateDirectory(folder);
                if (File.Exists(file) && new FileInfo(file).Length > MaxBytes) File.Move(file, file + ".old", overwrite: true);
                path = file;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                path = null;
            }
        }
    }

    public static void Info(string message) => Write("INFO ", message, null);

    public static void Error(string message, Exception? error = null) => Write("ERROR", message, error);

    private static void Write(string level, string message, Exception? error)
    {
        lock (Gate)
        {
            if (path is null) return;
            try
            {
                var line = string.Create(CultureInfo.InvariantCulture, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {level} {message}");
                if (error is not null) line += Environment.NewLine + error;
                File.AppendAllText(path, line + Environment.NewLine);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // A log that cannot be written must not take the recording down with it.
            }
        }
    }
}
