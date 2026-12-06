using QARecorder.Core;
using QARecorder.Core.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace QARecorder.Win;

/// <summary>Creates the H.264 encoder that ships with Windows (Media Foundation), one per video file.</summary>
public sealed class MediaFoundationEncoders : IH264EncoderFactory
{
    private MediaFoundationH264Encoder? last;

    /// <summary>What the last created encoder accepted of our settings; for diagnostics.</summary>
    public string? LastEncoderDescription => last?.Description;

    public IH264Encoder Create(EncoderSettings settings) => last = new MediaFoundationH264Encoder(settings);
}

/// <summary>
/// The Microsoft software H.264 encoder driven directly as a Media Foundation transform:
/// NV12 pictures in, H.264 access units out. Software on purpose: it behaves the same on every
/// computer, needs no particular graphics card, and screen content at 10 frames a second is light work.
///
/// Settings mirror the macOS app: High profile, CABAC, no B-frames, a keyframe every 30 seconds,
/// bitrate as an average. Low-latency mode makes the encoder return every picture at once, so
/// nothing waits inside it when the screen stops changing or the process dies.
///
/// The encoder is fed evenly spaced timestamps (frame number ÷ frame rate). Real times, with long
/// pauses on a still screen, are kept by the file writer; rate control does not need to see them.
/// </summary>
public sealed unsafe class MediaFoundationH264Encoder : IH264Encoder
{
    private static readonly Lock StartupGate = new();
    private static bool started;

    private readonly EncoderSettings settings;
    private readonly long frameDuration;
    private readonly Queue<long> pending = new();
    private readonly List<string> notes = [];
    private IMFTransform* transform;
    private bool providesSamples;
    private uint outputSize;
    private long inputIndex;
    private bool drained;
    private bool firstPictureSeen;

    public string Description
    {
        get
        {
            lock (notes) return string.Join("; ", notes);
        }
    }

    public MediaFoundationH264Encoder(EncoderSettings settings)
    {
        this.settings = settings;
        frameDuration = TimeSpan.TicksPerSecond / Math.Max(settings.Fps, 1);
        Native.EnsureCom();
        EnsureStarted();
        try
        {
            Create();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static void EnsureStarted()
    {
        lock (StartupGate)
        {
            if (started) return;
            Native.Check(MFStartup(MF.MF_VERSION, MFSTARTUP_FULL), "Не удалось запустить Media Foundation");
            started = true;
        }
    }

    private void Create()
    {
        var clsid = CLSID.CLSID_MSH264EncoderMFT;
        IMFTransform* created = null;
        var result = CoCreateInstance(&clsid, null, (uint)CLSCTX.CLSCTX_INPROC_SERVER, __uuidof<IMFTransform>(), (void**)&created);
        if (result.FAILED)
        {
            throw new NativeException(
                "В системе нет кодировщика H.264. В редакциях Windows N установите «Media Feature Pack» "
                + "(Параметры → Приложения → Дополнительные компоненты)", result.Value);
        }
        transform = created;
        notes.Add("Microsoft H.264 Encoder (программный)");

        // Codec properties are applied twice, before and after the media types: encoder builds
        // differ in when they take them, and a second identical request does no harm.
        ApplyCodecSettings();

        // The encoder wants its output described first, then the input.
        IMFMediaType* output = null;
        Native.Check(MFCreateMediaType(&output), "Не удалось описать формат видео");
        try
        {
            SetGuid(output, MF.MF_MT_MAJOR_TYPE, MFMediaType_Video);
            SetGuid(output, MF.MF_MT_SUBTYPE, MFVideoFormat.MFVideoFormat_H264);
            SetUInt(output, MF.MF_MT_AVG_BITRATE, (uint)settings.Bitrate);
            SetUInt(output, MF.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
            SetUInt(output, MF.MF_MT_MPEG2_PROFILE, (uint)eAVEncH264VProfile.eAVEncH264VProfile_High);
            SetFrame(output);
            Native.Check(transform->SetOutputType(0, output, 0),
                         $"Кодировщик H.264 не принял формат {settings.Width}×{settings.Height}, {settings.Fps} к/с");
        }
        finally
        {
            output->Release();
        }

        // Colour description (BT.709, video range) is a hint; if this encoder build rejects it, go without.
        if (!TrySetInputType(withColour: true))
        {
            if (!TrySetInputType(withColour: false))
            {
                throw new NativeException("Кодировщик H.264 не принял формат кадров NV12", lastInputResult);
            }
            notes.Add("без описания цвета");
        }

        ApplyCodecSettings();
        foreach (var (meaning, accepted) in codecSettings)
        {
            notes.Add(accepted ? meaning : $"НЕ ПРИНЯТО: {meaning}");
        }

        MFT_OUTPUT_STREAM_INFO info;
        Native.Check(transform->GetOutputStreamInfo(0, &info), "Не удалось узнать параметры вывода кодировщика");
        providesSamples = (info.dwFlags & (uint)_MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;
        // A compressed picture is never larger than the raw one plus headers.
        outputSize = Math.Max(info.cbSize, (uint)(settings.Width * settings.Height * 3 / 2 + 4096));

        // Optional notifications: encoders that do not need them answer "not implemented".
        _ = transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        _ = transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    }

    private int lastInputResult;
    private readonly List<(string Meaning, bool Accepted)> codecSettings = [];

    private void ApplyCodecSettings()
    {
        ICodecAPI* codec = null;
        if (transform->QueryInterface(__uuidof<ICodecAPI>(), (void**)&codec).FAILED)
        {
            if (codecSettings.Count == 0) codecSettings.Add(("настройки кодека", false));
            return;
        }
        var index = 0;
        var gop = (uint)Math.Max(1, Math.Round(settings.Fps * settings.KeyframeIntervalSeconds));
        SetBool(codec, IID.IID_CODECAPI_AVLowLatencyMode, true, "без задержки", index++);
        SetUInt(codec, IID.IID_CODECAPI_AVEncCommonRateControlMode,
                (uint)eAVEncCommonRateControlMode.eAVEncCommonRateControlMode_UnconstrainedVBR, "средний битрейт (VBR)", index++);
        SetUInt(codec, IID.IID_CODECAPI_AVEncCommonMeanBitRate, (uint)settings.Bitrate, $"битрейт {settings.Bitrate / 1000} кбит/с", index++);
        SetUInt(codec, IID.IID_CODECAPI_AVEncMPVGOPSize, gop, $"ключевой кадр раз в {gop} кадров", index++);
        SetUInt(codec, IID.IID_CODECAPI_AVEncMPVDefaultBPictureCount, 0, "без B-кадров", index++);
        SetBool(codec, IID.IID_CODECAPI_AVEncH264CABACEnable, true, "CABAC", index);
        codec->Release();
    }

    private bool TrySetInputType(bool withColour)
    {
        IMFMediaType* input = null;
        Native.Check(MFCreateMediaType(&input), "Не удалось описать формат кадров");
        try
        {
            SetGuid(input, MF.MF_MT_MAJOR_TYPE, MFMediaType_Video);
            SetGuid(input, MF.MF_MT_SUBTYPE, MFVideoFormat.MFVideoFormat_NV12);
            SetUInt(input, MF.MF_MT_INTERLACE_MODE, (uint)MFVideoInterlaceMode.MFVideoInterlace_Progressive);
            SetFrame(input);
            if (withColour)
            {
                SetUInt(input, MF.MF_MT_VIDEO_PRIMARIES, (uint)MFVideoPrimaries.MFVideoPrimaries_BT709);
                SetUInt(input, MF.MF_MT_TRANSFER_FUNCTION, (uint)MFVideoTransferFunction.MFVideoTransFunc_709);
                SetUInt(input, MF.MF_MT_YUV_MATRIX, (uint)MFVideoTransferMatrix.MFVideoTransferMatrix_BT709);
                SetUInt(input, MF.MF_MT_VIDEO_NOMINAL_RANGE, (uint)MFNominalRange.MFNominalRange_16_235);
            }
            var result = transform->SetInputType(0, input, 0);
            lastInputResult = result.Value;
            return result.SUCCEEDED;
        }
        finally
        {
            input->Release();
        }
    }

    public void Encode(Nv12Frame frame, long sequence, List<EncodedPicture> output)
    {
        ObjectDisposedException.ThrowIf(transform is null || drained, this);
        var length = (uint)frame.Length;

        IMFMediaBuffer* buffer = null;
        IMFSample* sample = null;
        try
        {
            Native.Check(MFCreateMemoryBuffer(length, &buffer), "Не хватило памяти для кадра");
            byte* destination;
            Native.Check(buffer->Lock(&destination, null, null), "Не удалось открыть буфер кадра");
            frame.Data.CopyTo(new Span<byte>(destination, (int)length));
            buffer->Unlock();
            Native.Check(buffer->SetCurrentLength(length), "Не удалось заполнить буфер кадра");

            Native.Check(MFCreateSample(&sample), "Не удалось создать кадр для кодировщика");
            Native.Check(sample->AddBuffer(buffer), "Не удалось передать кадр кодировщику");
            sample->SetSampleTime(inputIndex * frameDuration);
            sample->SetSampleDuration(frameDuration);
            inputIndex++;
            pending.Enqueue(sequence);

            var result = transform->ProcessInput(0, sample, 0);
            if (result.Value == MF.MF_E_NOTACCEPTING)
            {
                // The encoder is full: take what it has ready and offer the picture again.
                Collect(output);
                result = transform->ProcessInput(0, sample, 0);
            }
            Native.Check(result, "Кодировщик H.264 не принял кадр");
        }
        finally
        {
            Native.Release(ref sample);
            Native.Release(ref buffer);
        }
        Collect(output);
    }

    public void Drain(List<EncodedPicture> output)
    {
        if (transform is null || drained) return;
        drained = true;
        _ = transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        Native.Check(transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_DRAIN, 0), "Кодировщик H.264 не завершил работу");
        Collect(output);
    }

    public void Dispose()
    {
        if (transform is null) return;
        _ = transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        Native.Release(ref transform);
    }

    /// <summary>Takes every finished picture out of the encoder.</summary>
    private void Collect(List<EncodedPicture> output)
    {
        while (true)
        {
            MFT_OUTPUT_DATA_BUFFER data = default;
            IMFSample* ours = null;
            if (!providesSamples)
            {
                ours = CreateOutputSample(outputSize);
                data.pSample = ours;
            }

            uint status;
            var result = transform->ProcessOutput(0, 1, &data, &status);
            if (data.pEvents is not null) data.pEvents->Release();
            // Whoever allocated it, the sample in the structure is ours to release.
            var sample = data.pSample;
            try
            {
                if (result.Value == MF.MF_E_TRANSFORM_NEED_MORE_INPUT) return;
                if (result.Value == MF.MF_E_TRANSFORM_STREAM_CHANGE)
                {
                    RenegotiateOutput();
                    continue;
                }
                if (result.Value == MF.MF_E_BUFFERTOOSMALL && !providesSamples && outputSize < (1u << 28))
                {
                    outputSize *= 2;
                    continue;
                }
                Native.Check(result, "Кодировщик H.264 не смог сжать кадр");
                if (sample is null) continue;

                var bytes = ReadSample(sample, out var time);
                if (bytes.Length > 0)
                {
                    if (!firstPictureSeen)
                    {
                        firstPictureSeen = true;
                        bytes = WithParameterSets(bytes);
                    }
                    output.Add(new EncodedPicture(SequenceFor(time), bytes));
                }
            }
            finally
            {
                Native.Release(ref sample);
            }
        }
    }

    /// <summary>
    /// The file header is built from the stream parameters (SPS, PPS). This encoder puts them in
    /// front of the first picture; should a build keep them only in its format description,
    /// they are taken from there.
    /// </summary>
    private byte[] WithParameterSets(byte[] picture)
    {
        var nals = H264Bitstream.SplitNals(picture);
        if (nals.Any(nal => (picture[nal.Offset] & 0x1F) == 7) && nals.Any(nal => (picture[nal.Offset] & 0x1F) == 8)) return picture;
        if (ReadSequenceHeader() is not { } header) return picture;

        lock (notes) notes.Add("параметры потока взяты из описания формата");
        var combined = new MemoryStream(header.Length + picture.Length + 16);
        foreach (var source in (byte[][])[header, picture])
        {
            foreach (var (offset, length) in H264Bitstream.SplitNals(source))
            {
                combined.Write([0, 0, 0, 1]);
                combined.Write(source, offset, length);
            }
        }
        return combined.ToArray();
    }

    /// <summary>SPS and PPS as the encoder publishes them in its output format; <c>null</c> if it does not.</summary>
    private byte[]? ReadSequenceHeader()
    {
        IMFMediaType* type = null;
        if (transform->GetOutputCurrentType(0, &type).FAILED || type is null) return null;
        try
        {
            var key = MF.MF_MT_MPEG_SEQUENCE_HEADER;
            uint size = 0;
            if (type->GetBlobSize(&key, &size).FAILED || size == 0 || size > 65536) return null;
            var header = new byte[size];
            fixed (byte* target = header)
            {
                if (type->GetBlob(&key, target, size, null).FAILED) return null;
            }
            return header;
        }
        finally
        {
            type->Release();
        }
    }

    /// <summary>
    /// Which input picture this output belongs to. Pictures come out in input order; the
    /// timestamp tells if the encoder skipped some.
    /// </summary>
    private long SequenceFor(long time)
    {
        var index = (long)Math.Round(time / (double)frameDuration);
        var firstIndex = inputIndex - pending.Count;
        if (index > firstIndex && index < inputIndex)
        {
            for (var skipped = index - firstIndex; skipped > 0; skipped--) pending.Dequeue();
        }
        return pending.Count > 0 ? pending.Dequeue() : -1;
    }

    private static byte[] ReadSample(IMFSample* sample, out long time)
    {
        long sampleTime = 0;
        _ = sample->GetSampleTime(&sampleTime);
        time = sampleTime;

        IMFMediaBuffer* buffer = null;
        Native.Check(sample->ConvertToContiguousBuffer(&buffer), "Не удалось прочитать сжатый кадр");
        try
        {
            byte* data;
            uint length;
            Native.Check(buffer->Lock(&data, null, &length), "Не удалось прочитать сжатый кадр");
            try
            {
                return new ReadOnlySpan<byte>(data, (int)length).ToArray();
            }
            finally
            {
                buffer->Unlock();
            }
        }
        finally
        {
            Native.Release(ref buffer);
        }
    }

    private static IMFSample* CreateOutputSample(uint size)
    {
        IMFSample* sample = null;
        IMFMediaBuffer* buffer = null;
        try
        {
            Native.Check(MFCreateSample(&sample), "Не хватило памяти для сжатого кадра");
            Native.Check(MFCreateMemoryBuffer(size, &buffer), "Не хватило памяти для сжатого кадра");
            Native.Check(sample->AddBuffer(buffer), "Не хватило памяти для сжатого кадра");
            var created = sample;
            sample = null;
            return created;
        }
        finally
        {
            Native.Release(ref buffer);
            Native.Release(ref sample);
        }
    }

    /// <summary>The encoder announced a new output format: accept the one it offers.</summary>
    private void RenegotiateOutput()
    {
        IMFMediaType* type = null;
        Native.Check(transform->GetOutputAvailableType(0, 0, &type), "Кодировщик H.264 сменил формат вывода");
        try
        {
            Native.Check(transform->SetOutputType(0, type, 0), "Кодировщик H.264 сменил формат вывода");
        }
        finally
        {
            Native.Release(ref type);
        }
    }

    private void SetFrame(IMFMediaType* type)
    {
        var size = MF.MF_MT_FRAME_SIZE;
        var rate = MF.MF_MT_FRAME_RATE;
        var aspect = MF.MF_MT_PIXEL_ASPECT_RATIO;
        Native.Check(MFSetAttributeSize((IMFAttributes*)type, &size, (uint)settings.Width, (uint)settings.Height), "Не удалось описать формат видео");
        Native.Check(MFSetAttributeRatio((IMFAttributes*)type, &rate, (uint)Math.Max(settings.Fps, 1), 1), "Не удалось описать формат видео");
        Native.Check(MFSetAttributeRatio((IMFAttributes*)type, &aspect, 1, 1), "Не удалось описать формат видео");
    }

    private static void SetGuid(IMFMediaType* type, Guid key, Guid value) =>
        Native.Check(type->SetGUID(&key, &value), "Не удалось описать формат видео");

    private static void SetUInt(IMFMediaType* type, Guid key, uint value) =>
        Native.Check(type->SetUINT32(&key, value), "Не удалось описать формат видео");

    /// <summary>A refused codec property is not fatal: the encoder keeps its default, and the description says so.</summary>
    private void SetUInt(ICodecAPI* codec, Guid property, uint value, string meaning, int index)
    {
        VARIANT variant = default;
        variant.vt = (ushort)VARENUM.VT_UI4;
        variant.ulVal = value;
        Note(codec->SetValue(&property, &variant), meaning, index);
    }

    private void SetBool(ICodecAPI* codec, Guid property, bool value, string meaning, int index)
    {
        VARIANT variant = default;
        variant.vt = (ushort)VARENUM.VT_BOOL;
        variant.boolVal = value ? VARIANT_TRUE : (short)0;
        Note(codec->SetValue(&property, &variant), meaning, index);
    }

    /// <summary>A setting counts as accepted if either of the two attempts went through.</summary>
    private void Note(HRESULT result, string meaning, int index)
    {
        if (index >= codecSettings.Count) codecSettings.Add((meaning, result.SUCCEEDED));
        else if (result.SUCCEEDED) codecSettings[index] = (meaning, true);
    }
}
