using System.Runtime.InteropServices;
using QARecorder.Core;
using QARecorder.Core.Video;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace QARecorder.Win;

/// <summary>The recorder's link to Windows: real monitors, real screen capture, the system's H.264 encoder.</summary>
public sealed unsafe class WindowsRecordingPlatform : IRecordingPlatform
{
    private readonly MediaFoundationEncoders encoders = new();

    /// <summary>What the encoder of the last file accepted of our settings; for the log.</summary>
    public string? LastEncoderDescription => encoders.LastEncoderDescription;

    public IReadOnlyList<DisplayInfo> Displays() => Win.Displays.All();

    public IRecordingEngine CreateEngine(SegmentedVideoWriter.Configuration configuration,
                                         Action<SegmentedVideoWriter.Segment> onSegmentFinished, Action<Exception> onWriterFailure)
    {
        var writer = new SegmentedVideoWriter(configuration, new H264SegmentEncoderFactory(encoders), CaptureEngine.HostTimeNow())
        {
            OnSegmentFinished = onSegmentFinished,
            OnFailure = onWriterFailure,
        };
        return new CaptureEngine(writer, configuration.Encoder);
    }

    /// <summary>Asks Windows about the folder itself, so network folders and disks mounted into folders are answered right.</summary>
    public long? FreeSpace(string folder)
    {
        ULARGE_INTEGER available;
        fixed (char* path = folder)
        {
            if (!GetDiskFreeSpaceExW(path, &available, null, null)) return null;
        }
        return (long)Math.Min(available.QuadPart, long.MaxValue);
    }

    public bool? IsSessionLocked()
    {
        // WTSSessionInfoEx of the current session on this computer.
        if (!WTSQuerySessionInformationW(0, uint.MaxValue, 25, out var buffer, out var bytes) || buffer == 0) return null;
        try
        {
            // WTSINFOEXW: Level (4 bytes), padding (4), then level 1 data: SessionId, SessionState, SessionFlags…
            if (bytes < 20 || Marshal.ReadInt32(buffer, 0) != 1) return null;
            return Marshal.ReadInt32(buffer, 16) switch
            {
                0 => true,   // WTS_SESSIONSTATE_LOCK
                1 => false,  // WTS_SESSIONSTATE_UNLOCK
                _ => null,
            };
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    [DllImport("wtsapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformationW(nint server, uint sessionId, int infoClass, out nint buffer, out uint bytesReturned);

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern void WTSFreeMemory(nint memory);
}
