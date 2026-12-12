using System.Diagnostics;
using System.Text;

namespace OpenSalvage;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            LogCrash(e.Exception, "UI thread");
            ShowCrash(e.Exception, fatal: false);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString() ?? "Unknown error");
            LogCrash(ex, "background thread");
            ShowCrash(ex, fatal: e.IsTerminating);
        };
        TaskScheduler.UnobservedTaskException += (_, e) => { LogCrash(e.Exception, "unobserved task"); e.SetObserved(); };
        // "OpenSalvage.exe <path>": image file or \. device path to open at startup
        string? startup = null;
        if (args.Length > 0)
        {
            string first = args[0].Trim().Trim((char)34);
            startup = args.Length > 1 && !File.Exists(first) ? string.Join(" ", args).Trim().Trim((char)34) : first;
        }
        Application.Run(new MainForm(startup));
    }

    private static string CrashLogPath()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSalvage");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "crash.log");
    }

    private static void LogCrash(Exception ex, string where)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} ({where}) ====");
            sb.AppendLine(ex.ToString());
            sb.AppendLine();
            File.AppendAllText(CrashLogPath(), sb.ToString());
        }
        catch (Exception) { /* logging must never throw */ }
    }

    private static void ShowCrash(Exception ex, bool fatal)
    {
        try
        {
            string path = "";
            try { path = CrashLogPath(); } catch (Exception) { }
            MessageBox.Show(
                "An unexpected error occurred:\r\n\r\n" + ex.Message +
                (path.Length > 0 ? "\r\n\r\nDetails were written to:\r\n" + path : "") +
                (fatal ? "\r\n\r\nThe application must close." : "\r\n\r\nYou can continue working; your results are kept."),
                "OpenSalvage", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        catch (Exception) { }
    }
}
