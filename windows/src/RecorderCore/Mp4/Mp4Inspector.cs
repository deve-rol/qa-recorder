using System.Buffers.Binary;
using System.Text;

namespace QARecorder.Core.Mp4;

/// <summary>What <see cref="Mp4Inspector"/> found in a video file.</summary>
/// <param name="IsComplete">The file was finished properly: it has the full index of an ordinary MP4.</param>
/// <param name="Frames">Pictures that can be read: all of them, or after a crash those in whole pieces.</param>
/// <param name="Problems">Empty if the structure is sound.</param>
public sealed record Mp4Report(bool IsComplete, int Width, int Height, int Frames, int Keyframes,
                               TimeSpan Duration, IReadOnlyList<string> Problems)
{
    public bool IsSound => Problems.Count == 0 && Frames > 0;
}

/// <summary>
/// Reads back the files written by <see cref="Mp4FileWriter"/>, finished or cut short by a crash,
/// and checks that every picture is where the index says. Used by the self-tests.
/// </summary>
public static class Mp4Inspector
{
    private readonly record struct Box(string Type, long Start, long PayloadStart, long End);

    public static Mp4Report Inspect(string path)
    {
        var problems = new List<string>();
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        byte[]? index = null;
        byte[]? fragmentedHeader = null;
        var pieces = new List<(byte[] Moof, long MoofStart, Box Mdat)>();
        byte[]? openMoof = null;
        long openMoofStart = 0;
        var truncated = false;

        long position = 0;
        while (TryReadBox(file, position, out var box))
        {
            if (box.End > file.Length)
            {
                truncated = true;
                break;
            }
            switch (box.Type)
            {
                case "moov":
                    var moov = ReadBytes(file, box.PayloadStart, box.End);
                    if (Find(moov, "mvex").IsEmpty) index = moov;
                    else fragmentedHeader = moov;
                    break;
                case "moof":
                    openMoof = ReadBytes(file, box.PayloadStart, box.End);
                    openMoofStart = box.Start;
                    break;
                case "mdat" when openMoof is not null:
                    pieces.Add((openMoof, openMoofStart, box));
                    openMoof = null;
                    break;
            }
            position = box.End;
        }

        if (index is not null)
        {
            return InspectComplete(file, index, problems);
        }
        if (fragmentedHeader is null)
        {
            problems.Add("в файле нет заголовка видео (moov)");
            return new Mp4Report(false, 0, 0, 0, 0, TimeSpan.Zero, problems);
        }
        if (!truncated && pieces.Count == 0) problems.Add("в файле нет ни одного фрагмента");
        return InspectFragments(file, fragmentedHeader, pieces, problems);
    }

    // An ordinary MP4: sample tables in moov.
    private static Mp4Report InspectComplete(FileStream file, byte[] moov, List<string> problems)
    {
        var (width, height, timescale) = ReadTrackHeader(moov, problems);
        var stbl = Find(moov, "trak", "mdia", "minf", "stbl");
        var mdhd = Find(moov, "trak", "mdia", "mdhd");
        var declared = mdhd.Length >= 20 ? U32(mdhd, 16) : 0;

        var stts = Find(stbl, "stts");
        var stsz = Find(stbl, "stsz");
        var stsc = Find(stbl, "stsc");
        var stco = Find(stbl, "stco");
        var co64 = Find(stbl, "co64");
        var offsets = stco.IsEmpty ? co64 : stco;
        var stss = Find(stbl, "stss");
        if (stts.IsEmpty || stsz.IsEmpty || stsc.IsEmpty || offsets.IsEmpty)
        {
            problems.Add("в индексе не хватает таблиц кадров");
            return new Mp4Report(true, width, height, 0, 0, TimeSpan.Zero, problems);
        }

        long total = 0;
        long timed = 0;
        for (var i = 0; i < U32(stts, 4); i++)
        {
            timed += U32(stts, 8 + i * 8);
            total += (long)U32(stts, 8 + i * 8) * U32(stts, 12 + i * 8);
        }
        var count = (int)U32(stsz, 8);
        if (timed != count) problems.Add($"длительности заданы для {timed} кадров из {count}");
        if (declared != total) problems.Add($"длительность в заголовке {declared} не равна сумме кадров {total}");

        // Walk the chunks the way a player does and check that every picture lies inside the file.
        var chunkCount = (int)U32(offsets, 4);
        var runs = (int)U32(stsc, 4);
        var sample = 0;
        for (var chunk = 0; chunk < chunkCount && problems.Count < 5; chunk++)
        {
            var run = 0;
            while (run + 1 < runs && U32(stsc, 8 + (run + 1) * 12) <= chunk + 1) run++;
            var perChunk = (int)U32(stsc, 12 + run * 12);
            var offset = stco.IsEmpty ? (long)U64(co64, 8 + chunk * 8) : U32(stco, 8 + chunk * 4);
            for (var i = 0; i < perChunk && sample < count; i++, sample++)
            {
                var size = U32(stsz, 12 + sample * 4);
                CheckSample(file, offset, size, sample + 1, problems);
                offset += size;
            }
        }
        if (sample != count) problems.Add($"по индексу найдено {sample} кадров из {count}");

        var keyframes = stss.IsEmpty ? count : (int)U32(stss, 4);
        if (!stss.IsEmpty && (keyframes == 0 || U32(stss, 8) != 1)) problems.Add("файл начинается не с ключевого кадра");
        return new Mp4Report(true, width, height, count, keyframes, Seconds(total, timescale), problems);
    }

    // A file cut short: the header and whole moof + mdat pieces.
    private static Mp4Report InspectFragments(FileStream file, byte[] header,
                                              List<(byte[] Moof, long MoofStart, Box Mdat)> pieces, List<string> problems)
    {
        var (width, height, timescale) = ReadTrackHeader(header, problems);
        var frames = 0;
        var keyframes = 0;
        long end = 0;
        long expectedStart = 0;
        foreach (var (moof, moofStart, mdat) in pieces)
        {
            var traf = Find(moof, "traf");
            var tfdt = Find(traf, "tfdt");
            var trun = Find(traf, "trun");
            if (tfdt.Length < 12 || trun.Length < 12)
            {
                problems.Add("фрагмент без времени или списка кадров");
                break;
            }
            var start = (long)U64(tfdt, 4);
            if (start != expectedStart) problems.Add($"фрагмент начинается на {start}, а предыдущий закончился на {expectedStart}");
            var samples = (int)U32(trun, 4);
            var offset = moofStart + U32(trun, 8);
            if (offset != mdat.PayloadStart) problems.Add("кадры фрагмента начинаются не в начале его данных");
            var time = start;
            for (var i = 0; i < samples && problems.Count < 5; i++)
            {
                var duration = U32(trun, 12 + i * 12);
                var size = U32(trun, 16 + i * 12);
                var flags = U32(trun, 20 + i * 12);
                CheckSample(file, offset, size, frames + 1, problems);
                if (offset + size > mdat.End) problems.Add($"кадр {frames + 1} выходит за границу фрагмента");
                if ((flags & 0x0001_0000) == 0) keyframes++;
                if (frames == 0 && (flags & 0x0001_0000) != 0) problems.Add("файл начинается не с ключевого кадра");
                offset += size;
                time += duration;
                frames++;
            }
            expectedStart = time;
            end = time;
        }
        return new Mp4Report(false, width, height, frames, keyframes, Seconds(end, timescale), problems);
    }

    /// <summary>A picture is a row of NAL units, each behind its 4-byte length; they must fill it exactly.</summary>
    private static void CheckSample(FileStream file, long offset, uint size, int number, List<string> problems)
    {
        if (size < 5 || offset < 0 || offset + size > file.Length)
        {
            problems.Add($"кадр {number} лежит за пределами файла");
            return;
        }
        var data = ReadBytes(file, offset, offset + size);
        var position = 0;
        while (position + 4 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(position));
            if (length == 0 || length > (uint)(data.Length - position - 4)) break;
            position += 4 + (int)length;
        }
        if (position != data.Length) problems.Add($"кадр {number} повреждён");
    }

    private static (int Width, int Height, uint Timescale) ReadTrackHeader(byte[] moov, List<string> problems)
    {
        var mdhd = Find(moov, "trak", "mdia", "mdhd");
        var stsd = Find(moov, "trak", "mdia", "minf", "stbl", "stsd");
        if (mdhd.Length < 20 || stsd.Length < 44 || Encoding.ASCII.GetString(stsd.Slice(12, 4)) != "avc1")
        {
            problems.Add("в заголовке нет описания видео H.264");
            return (0, 0, 1);
        }
        var timescale = Math.Max(U32(mdhd, 12), 1);
        return (BinaryPrimitives.ReadUInt16BigEndian(stsd[40..]), BinaryPrimitives.ReadUInt16BigEndian(stsd[42..]), timescale);
    }

    /// <summary>Payload of the box found by walking <paramref name="path"/> from <paramref name="data"/>; empty if absent.</summary>
    private static ReadOnlySpan<byte> Find(ReadOnlySpan<byte> data, params string[] path)
    {
        foreach (var type in path)
        {
            var found = false;
            var position = 0;
            while (position + 8 <= data.Length)
            {
                var size = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(data[position..]), int.MaxValue);
                if (size < 8 || size > data.Length - position) break;
                if (Encoding.ASCII.GetString(data.Slice(position + 4, 4)) == type)
                {
                    data = data.Slice(position + 8, size - 8);
                    found = true;
                    break;
                }
                position += size;
            }
            if (!found) return default;
        }
        return data;
    }

    private static bool TryReadBox(FileStream file, long position, out Box box)
    {
        box = default;
        Span<byte> header = stackalloc byte[16];
        if (position + 8 > file.Length) return false;
        file.Position = position;
        file.ReadExactly(header[..8]);
        long size = BinaryPrimitives.ReadUInt32BigEndian(header);
        var type = Encoding.ASCII.GetString(header.Slice(4, 4));
        long headerSize = 8;
        if (size == 1)
        {
            if (position + 16 > file.Length) return false;
            file.ReadExactly(header.Slice(8, 8));
            size = (long)BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
            headerSize = 16;
        }
        else if (size == 0)
        {
            size = file.Length - position;
        }
        if (size < headerSize) return false;
        box = new Box(type, position, position + headerSize, position + size);
        return true;
    }

    private static byte[] ReadBytes(FileStream file, long start, long end)
    {
        var bytes = new byte[end - start];
        file.Position = start;
        file.ReadExactly(bytes);
        return bytes;
    }

    private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);

    private static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64BigEndian(data[offset..]);

    private static TimeSpan Seconds(long units, uint timescale) =>
        TimeSpan.FromTicks((long)Math.Round(units * (double)TimeSpan.TicksPerSecond / timescale));
}
