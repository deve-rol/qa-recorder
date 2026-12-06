using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace QARecorder.Win;

/// <summary>A Windows API call failed. The message says what was being done; the code is for the log.</summary>
public sealed class NativeException : Exception
{
    public NativeException(string what, int code)
        : base($"{what} (код Windows 0x{code:X8})")
    {
        HResult = code;
    }
}

internal static unsafe class Native
{
    public static void Check(HRESULT result, string what)
    {
        if (result.FAILED) throw new NativeException(what, result.Value);
    }

    /// <summary>
    /// COM must be initialised on every thread that uses it. Our threads are never UI threads,
    /// so the multithreaded mode is right; if the thread already chose a mode, that one stays.
    /// </summary>
    public static void EnsureCom()
    {
        _ = CoInitializeEx(null, (uint)COINIT.COINIT_MULTITHREADED);
    }

    public static void Release<T>(ref T* pointer)
        where T : unmanaged
    {
        if (pointer is null) return;
        ((IUnknown*)pointer)->Release();
        pointer = null;
    }
}
