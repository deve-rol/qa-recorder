using System.Buffers.Binary;

namespace QARecorder.Core.Video;

/// <summary>One coded picture as an MP4 sample: NAL units, each behind a 4-byte length.</summary>
public sealed record H264Sample(byte[] Data, bool IsKeyframe, byte[]? Sps, byte[]? Pps);

/// <summary>
/// Turns the encoder's output (Annex B: NAL units separated by start codes) into what an MP4 file
/// stores (length-prefixed NAL units, parameter sets kept apart in the file header).
/// </summary>
public static class H264Bitstream
{
    private const int NalIdr = 5;
    private const int NalSps = 7;
    private const int NalPps = 8;
    private const int NalAccessUnitDelimiter = 9;
    private const int NalEndOfSequence = 10;
    private const int NalEndOfStream = 11;
    private const int NalFiller = 12;

    /// <summary>
    /// Converts one access unit. Parameter sets, delimiters and filler are taken out of the sample;
    /// the first SPS and PPS found are returned alongside.
    /// </summary>
    public static H264Sample ToSample(ReadOnlySpan<byte> accessUnit)
    {
        var nals = SplitNals(accessUnit);
        if (nals.Count == 0) throw new InvalidDataException("Кодировщик вернул кадр без данных H.264.");

        byte[]? sps = null;
        byte[]? pps = null;
        var keyframe = false;
        var size = 0;
        foreach (var (offset, length) in nals)
        {
            switch (accessUnit[offset] & 0x1F)
            {
                case NalSps:
                    sps ??= accessUnit.Slice(offset, length).ToArray();
                    break;
                case NalPps:
                    pps ??= accessUnit.Slice(offset, length).ToArray();
                    break;
                case NalAccessUnitDelimiter or NalFiller or NalEndOfSequence or NalEndOfStream:
                    break;
                case var type:
                    keyframe |= type == NalIdr;
                    size += 4 + length;
                    break;
            }
        }

        var data = new byte[size];
        var position = 0;
        foreach (var (offset, length) in nals)
        {
            if ((accessUnit[offset] & 0x1F) is NalSps or NalPps or NalAccessUnitDelimiter or NalFiller
                or NalEndOfSequence or NalEndOfStream) continue;
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(position), (uint)length);
            accessUnit.Slice(offset, length).CopyTo(data.AsSpan(position + 4));
            position += 4 + length;
        }
        return new H264Sample(data, keyframe, sps, pps);
    }

    /// <summary>Positions of the NAL units (without start codes or length prefixes) inside <paramref name="data"/>.</summary>
    public static List<(int Offset, int Length)> SplitNals(ReadOnlySpan<byte> data)
    {
        var nals = new List<(int, int)>();
        if (!StartsWithStartCode(data))
        {
            // Not Annex B: some encoders hand over length-prefixed units. Accept them if the lengths add up.
            if (TrySplitLengthPrefixed(data, nals)) return nals;
            nals.Clear();
        }

        var start = -1;
        var i = 0;
        while (i + 3 <= data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if (start >= 0) AddTrimmed(data, nals, start, i);
                start = i + 3;
                i += 3;
            }
            else
            {
                i++;
            }
        }
        if (start >= 0) AddTrimmed(data, nals, start, data.Length);
        return nals;
    }

    private static bool StartsWithStartCode(ReadOnlySpan<byte> data) =>
        data.Length >= 4 && data[0] == 0 && data[1] == 0 && (data[2] == 1 || (data[2] == 0 && data[3] == 1));

    private static bool TrySplitLengthPrefixed(ReadOnlySpan<byte> data, List<(int, int)> nals)
    {
        var position = 0;
        while (position + 4 <= data.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[position..]);
            if (length == 0 || length > (uint)(data.Length - position - 4)) return false;
            nals.Add((position + 4, (int)length));
            position += 4 + (int)length;
        }
        return position == data.Length && nals.Count > 0;
    }

    /// <summary>A NAL unit never ends with a zero byte: zeros before the next start code are padding.</summary>
    private static void AddTrimmed(ReadOnlySpan<byte> data, List<(int, int)> nals, int start, int end)
    {
        while (end > start && data[end - 1] == 0) end--;
        if (end > start) nals.Add((start, end - start));
    }
}
