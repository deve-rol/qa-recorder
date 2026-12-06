using System.Buffers.Binary;
using System.Text;

namespace QARecorder.Core.Mp4;

/// <summary>Builds MP4 boxes in memory: big-endian fields, box sizes filled in when a box is closed.</summary>
internal sealed class BoxBuilder
{
    private byte[] buffer = new byte[1024];

    public int Length { get; private set; }
    public ReadOnlySpan<byte> Span => buffer.AsSpan(0, Length);

    public void Clear() => Length = 0;

    public int Begin(string type)
    {
        var start = Length;
        U32(0);
        FourCc(type);
        return start;
    }

    public int BeginFull(string type, int version, int flags)
    {
        var start = Begin(type);
        U8(version);
        U24(flags);
        return start;
    }

    public void End(int start) => PatchU32(start, (uint)(Length - start));

    public void PatchU32(int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset), value);

    public void U8(int value)
    {
        Reserve(1)[0] = (byte)value;
    }

    public void U16(int value) => BinaryPrimitives.WriteUInt16BigEndian(Reserve(2), (ushort)value);

    public void U24(int value)
    {
        var span = Reserve(3);
        span[0] = (byte)(value >> 16);
        span[1] = (byte)(value >> 8);
        span[2] = (byte)value;
    }

    public void U32(uint value) => BinaryPrimitives.WriteUInt32BigEndian(Reserve(4), value);

    public void U64(ulong value) => BinaryPrimitives.WriteUInt64BigEndian(Reserve(8), value);

    public void FourCc(string type)
    {
        if (type.Length != 4) throw new ArgumentException("A box type has four characters.", nameof(type));
        Encoding.ASCII.GetBytes(type, Reserve(4));
    }

    public void Bytes(ReadOnlySpan<byte> bytes) => bytes.CopyTo(Reserve(bytes.Length));

    public void Zeros(int count) => Reserve(count).Clear();

    private Span<byte> Reserve(int count)
    {
        if (Length + count > buffer.Length)
        {
            Array.Resize(ref buffer, Math.Max(buffer.Length * 2, Length + count));
        }
        var span = buffer.AsSpan(Length, count);
        Length += count;
        return span;
    }
}
