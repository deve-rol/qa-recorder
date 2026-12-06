using QARecorder.Core.Video;

namespace QARecorder.Core.Mp4;

/// <summary>
/// Writes H.264 pictures into an MP4 file that survives a crash and still ends up as an ordinary MP4.
///
/// While recording the file is a fragmented MP4: a short header, then a self-contained piece
/// (<c>moof</c> + <c>mdat</c>) every few seconds, each flushed to disk. If the process or the
/// computer dies, everything up to the last piece plays.
///
/// <see cref="Finish"/> appends a complete index (<c>moov</c> with sample tables) and turns the
/// placeholder at the start into the header of one big <c>mdat</c> that swallows the pieces. The
/// result is a plain MP4 with exact duration and seeking, readable by every player.
///
/// Not thread-safe. Times are counted from the start of the file and must grow.
/// </summary>
public sealed class Mp4FileWriter : IDisposable
{
    /// <summary>Ticks per second in the file. 90 kHz is the customary video clock.</summary>
    public const uint Timescale = 90_000;

    private const int PlaceholderSize = 16;
    private const uint SyncSampleFlags = 0x0200_0000;
    private const uint DependentSampleFlags = 0x0101_0000;

    private readonly record struct Pending(long Time, H264Sample Sample);
    private readonly record struct Entry(uint Duration, H264Sample Sample);

    private readonly FileStream stream;
    private readonly int width;
    private readonly int height;
    private readonly long fragmentInterval;
    private readonly BoxBuilder box = new();
    private long placeholderOffset;
    private byte[] sps = [];
    private byte[] pps = [];

    private TimeSpan baseTime;
    /// <summary>The latest picture: it is written once the next one tells how long it stays on screen.</summary>
    private Pending? newest;
    private readonly List<Entry> fragment = [];
    private long fragmentStart;
    private long decodeTime;
    private uint sequenceNumber;
    private bool finished;

    // Index of everything already on disk, for the final header.
    private readonly List<uint> durations = [];
    private readonly List<uint> sizes = [];
    private readonly List<uint> syncSamples = [];
    private readonly List<(long Offset, int Samples)> chunks = [];

    public int SamplesWritten => durations.Count;

    public Mp4FileWriter(string path, int width, int height, TimeSpan fragmentInterval)
    {
        this.width = width;
        this.height = height;
        this.fragmentInterval = ToTimescale(fragmentInterval);
        // Readers are welcome while the file grows; deleting or renaming waits until it is closed.
        stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, bufferSize: 1 << 16);
    }

    /// <summary>Adds a picture shown from <paramref name="time"/>. The first one must be a keyframe with SPS and PPS.</summary>
    public void AddSample(TimeSpan time, H264Sample sample)
    {
        ObjectDisposedException.ThrowIf(finished, this);
        if (newest is not { } previous)
        {
            if (!sample.IsKeyframe || sample.Sps is null || sample.Pps is null)
            {
                throw new InvalidDataException("Первый кадр видеофайла должен быть ключевым и содержать параметры H.264.");
            }
            sps = sample.Sps;
            pps = sample.Pps;
            baseTime = time;
            WriteHeader();
            newest = new Pending(0, sample);
            return;
        }
        var at = Math.Max(ToTimescale(time - baseTime), previous.Time + 1);
        Commit(previous, at);
        newest = new Pending(at, sample);
        if (decodeTime - fragmentStart >= fragmentInterval)
        {
            FlushFragment();
        }
    }

    /// <summary>
    /// Ends the file at <paramref name="end"/> (the last picture stays on screen until then) and
    /// completes it as an ordinary MP4.
    /// </summary>
    public void Finish(TimeSpan end)
    {
        ObjectDisposedException.ThrowIf(finished, this);
        if (newest is not { } last)
        {
            throw new InvalidOperationException("В видеофайл не записано ни одного кадра.");
        }
        Commit(last, Math.Max(ToTimescale(end - baseTime), last.Time + 1));
        newest = null;
        FlushFragment();

        var indexOffset = stream.Position;
        box.Clear();
        WriteMovieBox(fragmented: false);
        stream.Write(box.Span);

        // The placeholder becomes the header of one media box that covers the fragmented header
        // and every piece written so far; the index above points straight at the pictures in it.
        box.Clear();
        box.U32(1);
        box.FourCc("mdat");
        box.U64((ulong)(indexOffset - placeholderOffset));
        stream.Position = placeholderOffset;
        stream.Write(box.Span);
        stream.Flush(flushToDisk: true);
        finished = true;
        stream.Dispose();
    }

    /// <summary>Closes the file as it is: what reached the disk stays playable.</summary>
    public void Dispose()
    {
        if (finished) return;
        finished = true;
        try
        {
            stream.Dispose();
        }
        catch (IOException)
        {
            // The disk is gone or full: there is nothing left to save.
        }
    }

    private static long ToTimescale(TimeSpan time) =>
        (long)Math.Round(time.Ticks * (Timescale / (double)TimeSpan.TicksPerSecond), MidpointRounding.AwayFromZero);

    private void Commit(Pending sample, long nextTime)
    {
        if (fragment.Count == 0) fragmentStart = decodeTime;
        var duration = (uint)Math.Min(nextTime - sample.Time, uint.MaxValue);
        fragment.Add(new Entry(duration, sample.Sample));
        decodeTime += duration;
    }

    private void WriteHeader()
    {
        box.Clear();
        var ftyp = box.Begin("ftyp");
        box.FourCc("isom");
        box.U32(0x200);
        box.FourCc("isom");
        box.FourCc("iso6");
        box.FourCc("avc1");
        box.FourCc("mp41");
        box.End(ftyp);

        placeholderOffset = box.Length;
        var free = box.Begin("free");
        box.Zeros(PlaceholderSize - 8);
        box.End(free);

        WriteMovieBox(fragmented: true);
        stream.Write(box.Span);
        stream.Flush(flushToDisk: true);
    }

    private void FlushFragment()
    {
        if (fragment.Count == 0) return;

        box.Clear();
        var moof = box.Begin("moof");
        var mfhd = box.BeginFull("mfhd", 0, 0);
        box.U32(++sequenceNumber);
        box.End(mfhd);
        var traf = box.Begin("traf");
        var tfhd = box.BeginFull("tfhd", 0, 0x00_0001); // offsets are counted from the position given here: this moof
        box.U32(1);
        box.U64((ulong)stream.Position);
        box.End(tfhd);
        var tfdt = box.BeginFull("tfdt", 1, 0);
        box.U64((ulong)fragmentStart);
        box.End(tfdt);
        var trun = box.BeginFull("trun", 0, 0x0001 | 0x0100 | 0x0200 | 0x0400); // data offset; duration, size, flags per sample
        box.U32((uint)fragment.Count);
        var dataOffsetAt = box.Length;
        box.U32(0);
        long payload = 0;
        foreach (var entry in fragment)
        {
            box.U32(entry.Duration);
            box.U32((uint)entry.Sample.Data.Length);
            box.U32(entry.Sample.IsKeyframe ? SyncSampleFlags : DependentSampleFlags);
            payload += entry.Sample.Data.Length;
        }
        box.End(trun);
        box.End(traf);
        box.End(moof);
        box.PatchU32(dataOffsetAt, (uint)(box.Length + 8));
        box.U32(checked((uint)(payload + 8)));
        box.FourCc("mdat");

        var dataOffset = stream.Position + box.Length;
        stream.Write(box.Span);
        foreach (var entry in fragment)
        {
            stream.Write(entry.Sample.Data);
        }
        // Through the system cache to the disk itself: a power cut must not cost more than this piece.
        stream.Flush(flushToDisk: true);

        chunks.Add((dataOffset, fragment.Count));
        foreach (var entry in fragment)
        {
            durations.Add(entry.Duration);
            sizes.Add((uint)entry.Sample.Data.Length);
            if (entry.Sample.IsKeyframe) syncSamples.Add((uint)durations.Count);
        }
        fragment.Clear();
    }

    /// <summary>
    /// <c>moov</c>: for the fragmented start of the file it only describes the track; the final one
    /// also lists every picture (duration, size, position, keyframes).
    /// </summary>
    private void WriteMovieBox(bool fragmented)
    {
        var duration = fragmented ? 0u : (uint)Math.Min(decodeTime, uint.MaxValue);
        var created = (uint)(DateTimeOffset.UtcNow - new DateTimeOffset(1904, 1, 1, 0, 0, 0, TimeSpan.Zero)).TotalSeconds;

        var moov = box.Begin("moov");

        var mvhd = box.BeginFull("mvhd", 0, 0);
        box.U32(created);
        box.U32(created);
        box.U32(Timescale);
        box.U32(duration);
        box.U32(0x0001_0000); // playback rate 1.0
        box.U16(0x0100); // volume 1.0
        box.Zeros(10);
        WriteIdentityMatrix();
        box.Zeros(24);
        box.U32(2); // next track id
        box.End(mvhd);

        var trak = box.Begin("trak");
        var tkhd = box.BeginFull("tkhd", 0, 0x3); // enabled, used in the movie
        box.U32(created);
        box.U32(created);
        box.U32(1); // track id
        box.U32(0);
        box.U32(duration);
        box.Zeros(8);
        box.U16(0); // layer
        box.U16(0); // alternate group
        box.U16(0); // volume: not an audio track
        box.U16(0);
        WriteIdentityMatrix();
        box.U32((uint)width << 16);
        box.U32((uint)height << 16);
        box.End(tkhd);

        var mdia = box.Begin("mdia");
        var mdhd = box.BeginFull("mdhd", 0, 0);
        box.U32(created);
        box.U32(created);
        box.U32(Timescale);
        box.U32(duration);
        box.U16(0x55C4); // language: undetermined
        box.U16(0);
        box.End(mdhd);

        var hdlr = box.BeginFull("hdlr", 0, 0);
        box.U32(0);
        box.FourCc("vide");
        box.Zeros(12);
        box.Bytes("VideoHandler\0"u8);
        box.End(hdlr);

        var minf = box.Begin("minf");
        var vmhd = box.BeginFull("vmhd", 0, 1);
        box.Zeros(8);
        box.End(vmhd);
        var dinf = box.Begin("dinf");
        var dref = box.BeginFull("dref", 0, 0);
        box.U32(1);
        var url = box.BeginFull("url ", 0, 1); // the media is in this very file
        box.End(url);
        box.End(dref);
        box.End(dinf);

        var stbl = box.Begin("stbl");
        WriteSampleDescription();
        WriteSampleTables(fragmented);
        box.End(stbl);
        box.End(minf);
        box.End(mdia);
        box.End(trak);

        if (fragmented)
        {
            var mvex = box.Begin("mvex");
            var trex = box.BeginFull("trex", 0, 0);
            box.U32(1); // track id
            box.U32(1); // sample description index
            box.U32(0); // default duration, size, flags: every piece spells them out
            box.U32(0);
            box.U32(0);
            box.End(trex);
            box.End(mvex);
        }
        box.End(moov);
    }

    private void WriteIdentityMatrix()
    {
        box.U32(0x0001_0000);
        box.Zeros(12);
        box.U32(0x0001_0000);
        box.Zeros(12);
        box.U32(0x4000_0000);
    }

    private void WriteSampleDescription()
    {
        var stsd = box.BeginFull("stsd", 0, 0);
        box.U32(1);
        var avc1 = box.Begin("avc1");
        box.Zeros(6);
        box.U16(1); // data reference index
        box.Zeros(16);
        box.U16(width);
        box.U16(height);
        box.U32(0x0048_0000); // 72 dpi
        box.U32(0x0048_0000);
        box.U32(0);
        box.U16(1); // one frame per sample
        box.Zeros(32); // compressor name
        box.U16(0x0018); // colour, no alpha
        box.U16(0xFFFF);

        var avcc = box.Begin("avcC");
        box.U8(1);
        box.U8(sps[1]); // profile
        box.U8(sps[2]); // profile compatibility
        box.U8(sps[3]); // level
        box.U8(0xFF); // NAL lengths take 4 bytes
        box.U8(0xE1); // one SPS
        box.U16(sps.Length);
        box.Bytes(sps);
        box.U8(1); // one PPS
        box.U16(pps.Length);
        box.Bytes(pps);
        if (sps[1] is 100 or 110 or 122 or 144)
        {
            // High profiles spell out the pixel format: 4:2:0, 8 bits.
            box.U8(0xFC | 1);
            box.U8(0xF8);
            box.U8(0xF8);
            box.U8(0);
        }
        box.End(avcc);

        // BT.709, video range: the colours the pictures were converted to.
        var colr = box.Begin("colr");
        box.FourCc("nclx");
        box.U16(1);
        box.U16(1);
        box.U16(1);
        box.U8(0);
        box.End(colr);

        var pasp = box.Begin("pasp");
        box.U32(1);
        box.U32(1);
        box.End(pasp);

        box.End(avc1);
        box.End(stsd);
    }

    private void WriteSampleTables(bool fragmented)
    {
        var count = fragmented ? 0 : durations.Count;

        // Durations, run-length encoded.
        var stts = box.BeginFull("stts", 0, 0);
        var sttsCountAt = box.Length;
        box.U32(0);
        uint runs = 0;
        for (var i = 0; i < count;)
        {
            var j = i;
            while (j < count && durations[j] == durations[i]) j++;
            box.U32((uint)(j - i));
            box.U32(durations[i]);
            runs++;
            i = j;
        }
        box.PatchU32(sttsCountAt, runs);
        box.End(stts);

        if (!fragmented)
        {
            var stss = box.BeginFull("stss", 0, 0);
            box.U32((uint)syncSamples.Count);
            foreach (var number in syncSamples) box.U32(number);
            box.End(stss);
        }

        // Each piece written to disk is one chunk.
        var chunkCount = fragmented ? 0 : chunks.Count;
        var stsc = box.BeginFull("stsc", 0, 0);
        var stscCountAt = box.Length;
        box.U32(0);
        runs = 0;
        for (var i = 0; i < chunkCount; i++)
        {
            if (i > 0 && chunks[i].Samples == chunks[i - 1].Samples) continue;
            box.U32((uint)(i + 1));
            box.U32((uint)chunks[i].Samples);
            box.U32(1);
            runs++;
        }
        box.PatchU32(stscCountAt, runs);
        box.End(stsc);

        var stsz = box.BeginFull("stsz", 0, 0);
        box.U32(0);
        box.U32((uint)count);
        for (var i = 0; i < count; i++) box.U32(sizes[i]);
        box.End(stsz);

        // 32-bit offsets wherever they fit: some readers (Apple's among them) reject the 64-bit
        // table in the fragmented header, and older players know only the short one.
        if (chunkCount == 0 || chunks[^1].Offset <= uint.MaxValue)
        {
            var stco = box.BeginFull("stco", 0, 0);
            box.U32((uint)chunkCount);
            for (var i = 0; i < chunkCount; i++) box.U32((uint)chunks[i].Offset);
            box.End(stco);
        }
        else
        {
            var co64 = box.BeginFull("co64", 0, 0);
            box.U32((uint)chunkCount);
            for (var i = 0; i < chunkCount; i++) box.U64((ulong)chunks[i].Offset);
            box.End(co64);
        }
    }
}
