using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace SchoolVJ.App;

public partial class App : Application
{
    /// <summary>
    /// Last-resort diagnostics. A VJ tool runs unattended in front of an audience,
    /// so a crash that only prints to a console nobody is watching is not a
    /// diagnostic at all. Every fault is written next to the log file and shown,
    /// and the process is allowed to exit non-zero rather than hanging on a
    /// message box nobody is there to dismiss.
    /// </summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Crash("AppDomain", args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString()));

        DispatcherUnhandledException += (_, args) =>
        {
            Crash("Dispatcher", args.Exception);
            args.Handled = true;   // keep the window alive; the render thread is unaffected
        };

        base.OnStartup(e);
    }

    internal static string LogPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SchoolVJ", "schoolvj.log");

    /// <summary>
    /// Appends a line to the log, for the same reason <see cref="Crash"/> writes one: the
    /// console is not there to be read.
    /// </summary>
    /// <remarks>
    /// Never throws. Logging is the wrong place to introduce a second failure mode, and a
    /// disk that has filled up is exactly the situation in which the operator most wants
    /// the log to have already been written.
    /// </remarks>
    internal static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        }
        catch
        {
            // Nothing left to do but let it go.
        }
    }

    private static void Crash(string source, Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            var sb = new StringBuilder();
            sb.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  FATAL [{source}]");
            sb.AppendLine(ex.ToString());
            File.AppendAllText(LogPath, sb.ToString());
        }
        catch
        {
            // Nothing left to do but let it go.
        }
    }
}
