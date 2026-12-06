using System.Buffers;

namespace QARecorder.Core.Video;

/// <summary>
/// Turns a captured screen area (BGRA, as Windows hands it over) into an <see cref="Nv12Frame"/>
/// of the encoder's size: scales it if the sizes differ and converts the colours to BT.709 video
/// range, the same as the macOS app records.
///
/// Scaling averages the area each output pixel covers, so text shrunk from a 150–200 % display
/// stays even and readable instead of losing thin strokes.
///
/// One instance per capture: it remembers the scaling tables for the last pair of sizes.
/// A call uses a few threads for large pictures, but calls themselves must not overlap.
/// </summary>
public sealed unsafe class BgraToNv12Converter
{
    private const int WeightBits = 11;
    private const int WeightOne = 1 << WeightBits;
    private const int ParallelThreshold = 400_000;

    /// <summary>For every output pixel along one axis: which source pixels it covers and how much of each.</summary>
    private sealed class AxisPlan
    {
        public readonly int[] Start;
        public readonly int[] Weights;
        public readonly int Taps;

        public AxisPlan(int source, int target)
        {
            var ratio = (double)source / target;
            Taps = Math.Max(1, (int)Math.Ceiling(ratio) + 1);
            Start = new int[target];
            Weights = new int[target * Taps];
            var raw = new double[Taps];
            for (var i = 0; i < target; i++)
            {
                var from = i * ratio;
                var to = (i + 1) * ratio;
                var first = Math.Min((int)Math.Floor(from), source - 1);
                var count = Math.Clamp((int)Math.Ceiling(to - 1e-9) - first, 1, Math.Min(Taps, source - first));
                double total = 0;
                for (var k = 0; k < count; k++)
                {
                    raw[k] = Math.Max(Math.Min(to, first + k + 1) - Math.Max(from, first + k), 0);
                    total += raw[k];
                }
                // Whole numbers that add up to exactly one, so a flat colour stays flat.
                var sum = 0;
                var largest = 0;
                for (var k = 0; k < count; k++)
                {
                    var weight = total > 0 ? (int)Math.Round(raw[k] / total * WeightOne) : (k == 0 ? WeightOne : 0);
                    Weights[i * Taps + k] = weight;
                    sum += weight;
                    if (weight > Weights[i * Taps + largest]) largest = k;
                }
                Weights[i * Taps + largest] += WeightOne - sum;
                Start[i] = first;
            }
        }
    }

    private AxisPlan? horizontal;
    private AxisPlan? vertical;
    private (int, int, int, int) plannedFor;

    /// <param name="source">Top-left pixel of the area; 4 bytes per pixel in B, G, R, A order.</param>
    /// <param name="sourceStride">Bytes from one source row to the next.</param>
    public void Convert(byte* source, int sourceStride, int sourceWidth, int sourceHeight, Nv12Frame target)
    {
        if (sourceWidth < 1 || sourceHeight < 1) throw new ArgumentException("Пустая область кадра.");
        var width = target.Width;
        var height = target.Height;
        var scaled = sourceWidth != width || sourceHeight != height;
        if (scaled && plannedFor != (sourceWidth, sourceHeight, width, height))
        {
            horizontal = new AxisPlan(sourceWidth, width);
            vertical = new AxisPlan(sourceHeight, height);
            plannedFor = (sourceWidth, sourceHeight, width, height);
        }

        fixed (byte* output = target.Buffer)
        {
            var job = new Job
            {
                Source = (nint)source, SourceStride = sourceStride, Output = (nint)output, Width = width, Height = height,
                Horizontal = scaled ? horizontal : null, Vertical = scaled ? vertical : null,
            };
            var pairs = height / 2;
            var bands = (long)width * height >= ParallelThreshold ? Math.Clamp(Environment.ProcessorCount, 1, 4) : 1;
            if (bands == 1)
            {
                job.Run(0, pairs);
            }
            else
            {
                Parallel.For(0, bands, band => job.Run(pairs * band / bands, pairs * (band + 1) / bands));
            }
        }
    }

    public void Convert(ReadOnlySpan<byte> source, int sourceStride, int sourceWidth, int sourceHeight, Nv12Frame target)
    {
        if (source.Length < (long)sourceStride * (sourceHeight - 1) + sourceWidth * 4L)
        {
            throw new ArgumentException("Буфер меньше заявленного размера области.");
        }
        fixed (byte* pointer = source)
        {
            Convert(pointer, sourceStride, sourceWidth, sourceHeight, target);
        }
    }

    private sealed class Job
    {
        public nint Source;
        public int SourceStride;
        public nint Output;
        public int Width;
        public int Height;
        public AxisPlan? Horizontal;
        public AxisPlan? Vertical;

        /// <summary>Converts output rows <c>2·from … 2·to</c>, two at a time: colour is stored once per 2×2 block.</summary>
        public void Run(int from, int to)
        {
            var source = (byte*)Source;
            var luma = (byte*)Output;
            var chroma = luma + (long)Width * Height;

            if (Horizontal is null || Vertical is null)
            {
                for (var pair = from; pair < to; pair++)
                {
                    var row = source + (long)(pair * 2) * SourceStride;
                    ConvertRowPair(row, row + SourceStride, 4, Width,
                                   luma + (long)(pair * 2) * Width, luma + (long)(pair * 2 + 1) * Width, chroma + (long)pair * Width);
                }
                return;
            }

            var rowBytes = Width * 3;
            var rows = ArrayPool<byte>.Shared.Rent(rowBytes * 2);
            var sums = ArrayPool<int>.Shared.Rent(rowBytes);
            try
            {
                fixed (byte* scratch = rows)
                fixed (int* accumulator = sums)
                fixed (int* horizontalStart = Horizontal.Start, horizontalWeights = Horizontal.Weights)
                fixed (int* verticalWeights = Vertical.Weights)
                {
                    for (var pair = from; pair < to; pair++)
                    {
                        for (var half = 0; half < 2; half++)
                        {
                            var y = pair * 2 + half;
                            ScaleRow(source + (long)Vertical.Start[y] * SourceStride, SourceStride,
                                     verticalWeights + y * Vertical.Taps, Vertical.Taps,
                                     horizontalStart, horizontalWeights, Horizontal.Taps,
                                     accumulator, scratch + half * rowBytes, Width);
                        }
                        ConvertRowPair(scratch, scratch + rowBytes, 3, Width,
                                       luma + (long)(pair * 2) * Width, luma + (long)(pair * 2 + 1) * Width, chroma + (long)pair * Width);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rows);
                ArrayPool<int>.Shared.Return(sums);
            }
        }
    }

    /// <summary>One output row of B, G, R bytes: the weighted average of the source pixels it covers.</summary>
    private static void ScaleRow(byte* firstRow, int stride, int* rowWeights, int rowTaps,
                                 int* columnStart, int* columnWeights, int columnTaps,
                                 int* accumulator, byte* output, int width)
    {
        new Span<int>(accumulator, width * 3).Clear();
        for (var k = 0; k < rowTaps; k++)
        {
            var rowWeight = rowWeights[k];
            if (rowWeight == 0) continue;
            var row = firstRow + (long)k * stride;
            var weights = columnWeights;
            var sum = accumulator;
            for (var x = 0; x < width; x++)
            {
                var pixel = row + columnStart[x] * 4L;
                int blue = 0, green = 0, red = 0;
                for (var j = 0; j < columnTaps; j++)
                {
                    var weight = weights[j];
                    if (weight == 0) continue;
                    blue += weight * pixel[j * 4];
                    green += weight * pixel[j * 4 + 1];
                    red += weight * pixel[j * 4 + 2];
                }
                sum[0] += rowWeight * blue;
                sum[1] += rowWeight * green;
                sum[2] += rowWeight * red;
                weights += columnTaps;
                sum += 3;
            }
        }
        const int Half = 1 << (WeightBits * 2 - 1);
        for (var i = 0; i < width * 3; i++)
        {
            output[i] = (byte)((accumulator[i] + Half) >> (WeightBits * 2));
        }
    }

    /// <summary>
    /// Two rows of pixels (<paramref name="step"/> bytes each, B, G, R first) into two rows of
    /// brightness and one row of colour, BT.709 video range (16–235 / 16–240).
    /// </summary>
    private static void ConvertRowPair(byte* upper, byte* lower, int step, int width, byte* lumaUpper, byte* lumaLower, byte* chroma)
    {
        for (var x = 0; x < width; x += 2)
        {
            var a = upper + (long)x * step;
            var b = a + step;
            var c = lower + (long)x * step;
            var d = c + step;
            lumaUpper[x] = Luma(a[2], a[1], a[0]);
            lumaUpper[x + 1] = Luma(b[2], b[1], b[0]);
            lumaLower[x] = Luma(c[2], c[1], c[0]);
            lumaLower[x + 1] = Luma(d[2], d[1], d[0]);

            var blue = (a[0] + b[0] + c[0] + d[0] + 2) >> 2;
            var green = (a[1] + b[1] + c[1] + d[1] + 2) >> 2;
            var red = (a[2] + b[2] + c[2] + d[2] + 2) >> 2;
            chroma[x] = (byte)(((-3298 * red - 11094 * green + 14392 * blue + 16384) >> 15) + 128);
            chroma[x + 1] = (byte)(((14392 * red - 13071 * green - 1321 * blue + 16384) >> 15) + 128);
        }
    }

    private static byte Luma(int red, int green, int blue) =>
        (byte)(((5983 * red + 20127 * green + 2032 * blue + 16384) >> 15) + 16);
}
