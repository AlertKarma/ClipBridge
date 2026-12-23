using System.Drawing;
using System.Runtime.InteropServices;

namespace ClipBridge;

internal static class Program
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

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

    internal static Icon CreateTrayIcon()
    {
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            using var brush = new SolidBrush(Color.FromArgb(32, 103, 191));
            g.FillEllipse(brush, 1, 1, 30, 30);
            using var font = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
            using var textBrush = new SolidBrush(Color.White);
            var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("CB", font, textBrush, new RectangleF(0, 0, 32, 32), format);
        }
        var handle = bitmap.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }
}