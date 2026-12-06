using System.Globalization;

namespace QARecorder.Core;

/// <summary>Texts shown in the window and the tray menu.</summary>
public static class Format
{
    /// <summary>Russian plural forms: 1 минута, 2 минуты, 5 минут.</summary>
    public static string Plural(int n, string one, string few, string many)
    {
        var mod10 = Math.Abs(n) % 10;
        var mod100 = Math.Abs(n) % 100;
        if (mod10 == 1 && mod100 != 11) return one;
        if (mod10 is >= 2 and <= 4 && mod100 is not (>= 12 and <= 14)) return few;
        return many;
    }

    /// <summary>0:07:42</summary>
    public static string Duration(TimeSpan interval)
    {
        var total = (long)interval.TotalSeconds;
        return string.Create(CultureInfo.InvariantCulture, $"{total / 3600}:{total / 60 % 60:00}:{total % 60:00}");
    }

    /// <summary>
    /// Shortens a long folder path in the middle, by whole folder names: the drive and the last
    /// folders are what one recognises it by. «C:\…\Проекты\QA\Записи экрана»
    /// </summary>
    public static string ShortPath(string path, int maxLength)
    {
        if (path.Length <= maxLength) return path;
        var separator = path.Contains('\\') ? '\\' : '/';
        // The drive, or the server of a network path.
        var headEnd = path.IndexOf(separator, path.StartsWith(@"\\", StringComparison.Ordinal) ? 2 : 0);
        if (headEnd < 0) return MiddleEllipsis(path, maxLength);
        var head = path[..headEnd];

        var tailStart = path.Length;
        while (true)
        {
            var previous = path.LastIndexOf(separator, tailStart - 1);
            if (previous <= headEnd || head.Length + 2 + (path.Length - previous) > maxLength) break;
            tailStart = previous;
        }
        return tailStart == path.Length ? MiddleEllipsis(path, maxLength) : $"{head}{separator}…{path[tailStart..]}";
    }

    public static string MiddleEllipsis(string text, int maxLength)
    {
        if (text.Length <= maxLength || maxLength < 5) return text;
        var tail = (maxLength - 1) * 2 / 3;
        var head = maxLength - 1 - tail;
        return string.Concat(text.AsSpan(0, head), "…", text.AsSpan(text.Length - tail));
    }

    public static string Bytes(long bytes) => Megabytes(bytes / 1_000_000.0);

    public static string Megabytes(double megabytes)
    {
        var text = megabytes >= 1000
            ? string.Create(CultureInfo.InvariantCulture, $"{megabytes / 1000:0.0} ГБ")
            : megabytes >= 10
                ? string.Create(CultureInfo.InvariantCulture, $"{megabytes:0} МБ")
                : string.Create(CultureInfo.InvariantCulture, $"{megabytes:0.0} МБ");
        return text.Replace('.', ',');
    }
}
