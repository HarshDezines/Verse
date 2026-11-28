using System.Runtime.InteropServices;

namespace Verse;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        string selfTestDir = null;
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "--selftest")
                selfTestDir = i + 1 < args.Length ? args[i + 1] : Path.Combine(AppContext.BaseDirectory, "selftest");

        // One window at a time: a second launch just brings the first one forward.
        using var mutex = new Mutex(true, selfTestDir == null ? "Verse.SingleInstance" : "Verse.SelfTest." + Environment.ProcessId, out bool first);
        if (!first)
        {
            var hwnd = FindWindow(null, "Verse");
            if (hwnd != IntPtr.Zero) { ShowWindow(hwnd, 9); SetForegroundWindow(hwnd); }
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.ThreadException += (_, e) => Log.Write("UI exception: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("Unhandled: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("Task: " + e.Exception); e.SetObserved(); };

        var form = new MainForm(selfTestDir);
        Application.Run(form);
        return form.ExitCode;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string title);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
}

/// Tiny log in %LOCALAPPDATA%\Verse\verse.log (kept small) for when something goes wrong on a friend's PC.
static class Log
{
    public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Verse");
    static readonly object Gate = new();
    public static Action<string> Tap;

    public static void Write(string msg)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Dir);
                var path = Path.Combine(Dir, "verse.log");
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Delete(path);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}{Environment.NewLine}");
            }
            Tap?.Invoke(msg);
        }
        catch { /* logging must never crash the app */ }
    }
}
