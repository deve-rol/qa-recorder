using QARecorder.Core;

namespace QARecorder.App;

internal static class Program
{
    private const string InstanceName = "QA Recorder — single instance";
    private const string ShowSignalName = "QA Recorder — show the window";

    /// <summary>
    ///   QARecorder                    the application
    ///   QARecorder --classic          without the Windows 11 look, if it misbehaves
    ///   QARecorder --check folder     shows every part of the interface for a moment and writes
    ///                                 what it saw (a report and pictures) into the folder
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        AppLog.Start(AppLog.DefaultPath);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLog.Error("Fatal error", e.ExceptionObject as Exception);

        var classicLook = args.Contains("--classic");
        var check = Array.IndexOf(args, "--check");
        if (check >= 0)
        {
            var folder = check + 1 < args.Length ? args[check + 1] : Path.Combine(Path.GetTempPath(), "QA Recorder — проверка интерфейса");
            return new UiCheck(folder, classicLook).Run();
        }

        // Two recorders at once would fight over the hot keys and the tray: the second copy
        // only asks the first one to show its window.
        using var instance = new Mutex(initiallyOwned: true, InstanceName, out var first);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        if (!first)
        {
            showSignal.Set();
            return 0;
        }
        return new RecorderApp(classicLook, showSignal).Run();
    }
}
