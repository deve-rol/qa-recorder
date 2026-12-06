using System.Buffers;

namespace QARecorder.Core.Video;

/// <summary>
/// A picture in the encoder's native layout: a full-size brightness plane followed by a
/// half-size plane of interleaved colour (NV12), rows packed without padding. The memory comes
/// from a shared pool and goes back on <see cref="Dispose"/>.
/// </summary>
public sealed class Nv12Frame : IVideoFrame
{
    private byte[]? buffer;

    public int Width { get; }
    public int Height { get; }

    /// <summary>Bytes in the picture: <c>Width × Height × 1.5</c>.</summary>
    public int Length => Width * Height * 3 / 2;

    /// <summary>The pooled array; it may be longer than <see cref="Length"/>.</summary>
    public byte[] Buffer => buffer ?? throw new ObjectDisposedException(nameof(Nv12Frame));

    public Span<byte> Data => Buffer.AsSpan(0, Length);

    private Nv12Frame(int width, int height)
    {
        Width = width;
        Height = height;
        buffer = ArrayPool<byte>.Shared.Rent(Length);
    }

    public static Nv12Frame Rent(int width, int height)
    {
        if (width < 2 || height < 2 || (width & 1) != 0 || (height & 1) != 0)
        {
            throw new ArgumentException($"Размер кадра должен быть чётным: {width}×{height}.");
        }
        return new Nv12Frame(width, height);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref buffer, null) is { } rented)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
