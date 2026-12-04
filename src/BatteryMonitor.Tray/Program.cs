namespace BatteryMonitor.Tray;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // Verification hook: no tray icon, and it may run next to a normal tray instance.
        if (args.Contains("--dashboard-shot")) return DashboardShot.Run(args);

        using var mutex = new Mutex(true, @"Local\BatteryMonitor.Tray", out bool first);
        if (!first) return 0; // already running

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Console.Error.WriteLine("UI exception: " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Console.Error.WriteLine("Fatal: " + e.ExceptionObject);

        ApplicationConfiguration.Initialize();
        using var context = new TrayContext();
        Application.Run(context);
        return 0;
    }
}
