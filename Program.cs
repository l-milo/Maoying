using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PlayerShell
{
    internal static class Program
    {
        private const string MutexName = @"Local\Maoying.SingleInstance.4B7D9E21";
        private static Mutex _singleMutex = null;

        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);

        private static readonly Stopwatch _bootSw = Stopwatch.StartNew();
        private static readonly System.Collections.Generic.List<string> _preInitLogs = new System.Collections.Generic.List<string>();
        public static long ElapsedMs() { return _bootSw.ElapsedMilliseconds; }
        public static void PreInitLog(string msg)
        {
            try { _preInitLogs.Add("[" + ElapsedMs() + "ms] " + msg); } catch { }
        }
        public static void FlushPreInitLogs()
        {
            try { foreach (var s in _preInitLogs) Storage.Log("Boot " + s); _preInitLogs.Clear(); } catch { }
        }

        [STAThread]
        static void Main(string[] args)
        {
            PreInitLog("Program.Main entry");
            // Headless pure-logic selftest (runs BEFORE Storage.Init or any GUI initialization -> never touches user data).
            if (args != null && args.Length > 0 && string.Equals(args[0], "--selftest", StringComparison.OrdinalIgnoreCase))
            {
                string outPath = args.Length > 1 && !string.IsNullOrWhiteSpace(args[1])
                    ? args[1]
                    : Path.Combine(Path.GetTempPath(), "maoying_selftest.json");
                int failed = 0;
                try
                {
                    var results = new System.Collections.Generic.List<object>();
                    foreach (var r in AppRules.SelfTest())
                    {
                        results.Add(new { name = r.name, pass = r.pass, detail = r.detail });
                        if (!r.pass) failed++;
                    }
                    // Extra pure assertions: LineKey includes sourceId (no cross-source probe cache collision)
                    var eps = new System.Collections.Generic.List<RawEp> { new RawEp { Name = "1", Number = "1", PlayId = "abc" } };
                    string k1 = QualityProbe.LineKey("srcA", "4K", eps);
                    string k2 = QualityProbe.LineKey("srcB", "4K", eps);
                    bool lkOk = k1 != k2 && k1.StartsWith("srcA|");
                    results.Add(new { name = "LineKey按源隔离", pass = lkOk, detail = k1 + " vs " + k2 });
                    if (!lkOk) failed++;

                    var payload = new { ok = failed == 0, passed = results.Count - failed, failed, results };
                    File.WriteAllText(outPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                }
                catch (Exception ex)
                {
                    failed = 1;
                    try { File.WriteAllText(outPath, "{\"ok\":false,\"error\":" + JsonSerializer.Serialize(ex.ToString()) + "}"); } catch { }
                }
                Environment.Exit(failed == 0 ? 0 : 1);
                return;
            }

            // Single instance: second launch focuses existing window instead of spawning duplicate node players.
            bool createdNew = false;
            _singleMutex = new Mutex(true, MutexName, out createdNew);
            if (!createdNew)
            {
                try
                {
                    // r52: the first instance may still be booting (no window yet). Wait up to ~5s for it to show up and
                    // focus it, instead of vanishing silently and leaving the user thinking nothing opened.
                    var cur = Process.GetCurrentProcess();
                    Process existing = null;
                    for (int i = 0; i < 10 && existing == null; i++)
                    {
                        existing = Process.GetProcessesByName("猫影").Concat(Process.GetProcessesByName("PlayerShell"))
                            .FirstOrDefault(p => p.Id != cur.Id && p.MainWindowHandle != IntPtr.Zero);
                        if (existing == null) Thread.Sleep(500);
                    }
                    if (existing != null)
                    {
                        ShowWindow(existing.MainWindowHandle, 9); // SW_RESTORE
                        SetForegroundWindow(existing.MainWindowHandle);
                    }
                }
                catch { }
                return;
            }

            PreInitLog("SingleInstance mutex acquired");
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // r52: last-gasp logging for exceptions the WinForms loop never sees (raw threads, faults on dropped Tasks).
            // They cannot stop the crash, but the log line makes it diagnosable instead of a silent vanish.
            AppDomain.CurrentDomain.UnhandledException += (s, e) => { try { Storage.Log("FATAL UnhandledException: " + e.ExceptionObject); Storage.FlushAll(); } catch { } };
            TaskScheduler.UnobservedTaskException += (s, e) => { e.SetObserved(); try { Storage.Log("UnobservedTaskException: " + e.Exception); } catch { } };

            PreInitLog("Before AppServices.InitBase");
            AppServices.InitBase();
            PreInitLog("After AppServices.InitBase");
            FlushPreInitLogs();
            AppDomain.CurrentDomain.ProcessExit += (s, e) => { try { AppServices.Shutdown(); } catch { } };

            Application.ThreadException += (s, e) => { Storage.Log("ThreadException: " + e.Exception); };
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ApplicationExit += (s, e) => { try { AppServices.Shutdown(); } catch { } };
            Storage.Log("Boot Before new MainForm processMs=" + ElapsedMs());
            var mainForm = new MainForm();
            Storage.Log("Boot MainForm constructed processMs=" + ElapsedMs());
            Application.Run(mainForm);
            GC.KeepAlive(_singleMutex);
            // Runs after main window (and its WebView2) is closed and handles are released; default OFF.
            if (Storage.Settings != null && Storage.Settings.ExitClearWebCache)
            {
                try { AppServices.ClearWebTempCacheSafe(); } catch { }
            }
        }
    }
}
