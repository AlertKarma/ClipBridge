namespace ClipBridge;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ClipBridge.ShowSettings");
        using var mutex = new Mutex(initiallyOwned: true, name: @"Local\ClipBridge.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            try { showEvent.Set(); } catch (Exception) { }
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        var log = new ClipBridge.Core.FileLogger(ClipBridge.Core.AppPaths.LogDirectory);
        Application.ThreadException += (_, e) =>
        {
            log.Error("ui.unhandled", e.Exception.GetType().Name);
            MessageBox.Show("ClipBridge 遇到异常，剪贴板原功能不受影响。详情可查看日志。", "ClipBridge", MessageBoxButtons.OK, MessageBoxIcon.Error);
        };

        var openSettings = args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase));
        using var context = new TrayApplicationContext(openSettings);
        var listener = new Thread(() =>
        {
            try
            {
                while (!context.IsShuttingDown)
                {
                    if (showEvent.WaitOne(400)) context.PostShowSettings();
                }
            }
            catch (ObjectDisposedException) { }
        }) { IsBackground = true, Name = "ClipBridge.ShowSettingsListener" };
        listener.Start();
        Application.Run(context);
    }
}