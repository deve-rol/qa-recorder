using QARecorder.Core.Video;

namespace QARecorder.Check;

/// <summary>
/// A made-up "screen" for encoder checks: a white page of text lines, an input field where
/// characters appear, a blinking caret, page switches and scrolling. Roughly what a QA engineer's
/// screen does, so file sizes measured on it mean something.
/// </summary>
internal sealed class SyntheticScreen(int width, int height)
{
    private readonly Dictionary<int, byte[]> pages = [];
    private readonly byte[] picture = new byte[width * height * 4];
    private readonly BgraToNv12Converter converter = new();

    /// <summary>Brightness of a page three screens tall: pseudo-random "words" on text lines.</summary>
    private byte[] Page(int number)
    {
        if (pages.TryGetValue(number, out var cached)) return cached;
        var tall = height * 3;
        var page = new byte[width * tall];
        Array.Fill(page, (byte)255);
        var random = new Random(number * 7919 + 17);
        for (var line = 60; line + 11 < tall; line += 22)
        {
            for (var x = 40; x < width - 80;)
            {
                var word = random.Next(10, 80);
                for (var y = line; y < line + 11; y++)
                {
                    page.AsSpan(y * width + x, Math.Min(word, width - x)).Fill(40);
                }
                x += word + 8;
            }
        }
        pages[number] = page;
        return page;
    }

    public Nv12Frame Frame(int page, int scroll = 0, int typed = 0, bool caretVisible = true)
    {
        var source = Page(page);
        var tall = height * 3;
        for (var y = 0; y < height; y++)
        {
            var row = source.AsSpan((y + scroll) % tall * width, width);
            var target = picture.AsSpan(y * width * 4, width * 4);
            for (var x = 0; x < width; x++)
            {
                target[x * 4] = target[x * 4 + 1] = target[x * 4 + 2] = row[x];
                target[x * 4 + 3] = 255;
            }
        }
        // Typed characters in an input field, then the caret.
        var field = height - 80;
        for (var character = 0; character < typed; character++)
        {
            Fill(60 + character * 11, field, 8, 14, 30);
        }
        if (caretVisible) Fill(60 + typed * 11, field - 2, 2, 18, 0);

        var frame = Nv12Frame.Rent(width, height);
        converter.Convert(picture, width * 4, width, height, frame);
        return frame;
    }

    private void Fill(int left, int top, int fillWidth, int fillHeight, byte value)
    {
        for (var y = Math.Max(top, 0); y < Math.Min(top + fillHeight, height); y++)
        {
            for (var x = Math.Max(left, 0); x < Math.Min(left + fillWidth, width); x++)
            {
                var pixel = picture.AsSpan((y * width + x) * 4, 3);
                pixel.Fill(value);
            }
        }
    }
}
