using System.Buffers.Binary;
using System.Reflection;
using QARecorder.Core;
using QARecorder.Core.Video;

namespace QARecorder.SelfTest;

/// <summary>
/// Stands in for the real H.264 encoder: ignores the picture and returns the next frame of a
/// stream recorded beforehand by a real encoder (see tools/make-h264-fixture.swift). The MP4
/// files made from it are genuine video, so players and decoders can check them.
/// </summary>
public sealed class ReplayEncoders : IH264EncoderFactory
{
    public int Width { get; }
    public int Height { get; }
    public IReadOnlyList<(bool IsKeyframe, byte[] Data)> Frames { get; }

    /// <summary>Pictures the encoder holds back before it starts returning them, like an encoder with look-ahead.</summary>
    public int Delay { get; set; }

    public ReplayEncoders()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("screen-320x200.h264frames")
                           ?? throw new InvalidOperationException("Тестовый поток H.264 не встроен в программу.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        Width = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6));
        Height = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(10));
        var frames = new List<(bool, byte[])>();
        var position = 12;
        for (var i = 0; i < count; i++)
        {
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position));
            frames.Add((bytes[position + 4] != 0, bytes.AsSpan(position + 5, length).ToArray()));
            position += 5 + length;
        }
        Frames = frames;
    }

    public IH264Encoder Create(EncoderSettings settings) => new Encoder(this);

    private sealed class Encoder(ReplayEncoders owner) : IH264Encoder
    {
        private readonly Queue<EncodedPicture> held = new();
        private int index;

        public void Encode(Nv12Frame frame, long sequence, List<EncodedPicture> output)
        {
            _ = frame.Data; // a real encoder reads the picture here: it must still be alive
            // The stream loops; its first frame is a keyframe, so the loop stays decodable.
            held.Enqueue(new EncodedPicture(sequence, owner.Frames[index++ % owner.Frames.Count].Data));
            while (held.Count > owner.Delay) output.Add(held.Dequeue());
        }

        public void Drain(List<EncodedPicture> output)
        {
            while (held.Count > 0) output.Add(held.Dequeue());
        }

        public void Dispose()
        {
        }
    }
}
