using System.Net;
using System.Runtime.InteropServices;
using ClipBridge.Pairing;

namespace ClipBridge.Pairing.App;

internal static class Program
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    private static int Main(string[] args)
    {
        var options = HelperOptions.Parse(args);
        if (options.ShowHelp)
        {
            AttachConsole(-1);
            Console.WriteLine("ClipBridge.Pairing --runtime-dir <dir> [--port 54321] [--bind loopback|any] [--host <ip>] [--wait-arm] [--no-window]");
            return 0;
        }
        if (string.IsNullOrWhiteSpace(options.RuntimeDir))
        {
            options.RuntimeDir = PairingRuntime.NewRuntimeDirectory();
            options.OwnsRuntimeDir = true;
        }
        Directory.CreateDirectory(options.RuntimeDir);

        using var mutex = new Mutex(initiallyOwned: false, @"Local\ClipBridge.Pairing.SingleInstance", out _);
        bool acquired;
        try { acquired = mutex.WaitOne(0, false); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) return 3;

        var log = new PairingLog(Path.Combine(options.RuntimeDir, PairingRuntime.LogFileName));
        PairingHttpServer? server = null;
        PairingCertificate? certificate = null;
        var status = new PairingStatus
        {
            State = "starting",
            Pid = Environment.ProcessId,
            Bind = options.BindAny ? "any" : "loopback",
        };
        try
        {
            PairingRuntime.WriteStatus(options.RuntimeDir, status);
            certificate = new PairingCertificate();
            var session = new PairingSession();
            var bindAddress = options.BindAny ? IPAddress.Any : IPAddress.Loopback;
            var endpointHost = options.BindAny
                ? (string.IsNullOrWhiteSpace(options.Host) ? throw new ArgumentException("LAN 模式需要 --host 参数") : options.Host!)
                : "127.0.0.1";
            server = new PairingHttpServer(session, certificate.Certificate, bindAddress, options.Port, log);
            server.Start();
            status.Port = server.Port;
            var qrText = session.BuildQrText(endpointHost, server.Port, certificate.Sha256Fingerprint);
            var qr = QrCodeEncoder.EncodeText(qrText);
            QrPngWriter.WritePng(qr, Path.Combine(options.RuntimeDir, PairingRuntime.QrFileName), scale: 5, quietZone: 4);
            status.State = "prepared";
            PairingRuntime.WriteStatus(options.RuntimeDir, status);
            log.Info("pair.prepared", $"port={server.Port} version={qr.Version} fallback={server.UsedFallbackPort}");

            var stop = new CancellationTokenSource();
            if (options.WaitForArm)
            {
                while (!File.Exists(Path.Combine(options.RuntimeDir, PairingRuntime.ArmFileName)))
                {
                    if (File.Exists(Path.Combine(options.RuntimeDir, PairingRuntime.StopFileName))) return 0;
                    Thread.Sleep(40);
                }
            }
            status.State = "waiting";
            PairingRuntime.WriteStatus(options.RuntimeDir, status);
            log.Info("pair.waiting", $"port={server.Port}");

            void Monitor(object? _)
            {
                var pairedWritten = false;
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        if (File.Exists(Path.Combine(options.RuntimeDir, PairingRuntime.StopFileName)))
                        {
                            stop.Cancel();
                            break;
                        }
                        if (session.Paired && !pairedWritten)
                        {
                            pairedWritten = true;
                            status.State = "paired";
                            PairingRuntime.WriteStatus(options.RuntimeDir, status);
                            log.Info("pairing.paired", "paired=true");
                        }
                    }
                    catch { }
                    Thread.Sleep(60);
                }
            }
            var monitor = new Thread(Monitor) { IsBackground = true, Name = "PairingMonitor" };
            monitor.Start();

            if (options.NoWindow)
            {
                while (!stop.IsCancellationRequested) Thread.Sleep(50);
            }
            else
            {
                Application.SetHighDpiMode(HighDpiMode.SystemAware);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using var form = new QrForm(Path.Combine(options.RuntimeDir, PairingRuntime.QrFileName), session, stop);
                Application.Run(form);
                stop.Cancel();
            }
            stop.Cancel();
            return 0;
        }
        catch (Exception ex)
        {
            log.Error("helper.fatal", $"type={ex.GetType().Name}");
            status.State = "error";
            status.ErrorCode = ex.GetType().Name;
            try { PairingRuntime.WriteStatus(options.RuntimeDir, status); } catch { }
            return 2;
        }
        finally
        {
            try { if (server is not null) server.StopAsync().GetAwaiter().GetResult(); } catch { }
            try { certificate?.Dispose(); } catch { }
            try { log.Info("helper.exit", "cleanup=true"); } catch { }
            try { PairingRuntime.Cleanup(options.RuntimeDir); } catch { }
            try { mutex.ReleaseMutex(); } catch { }
        }
    }

    private sealed class HelperOptions
    {
        public string? RuntimeDir { get; set; }
        public bool OwnsRuntimeDir { get; set; }
        public int Port { get; set; } = 54321;
        public bool BindAny { get; set; }
        public string? Host { get; set; }
        public bool WaitForArm { get; set; }
        public bool NoWindow { get; set; }
        public bool ShowHelp { get; set; }

        public static HelperOptions Parse(string[] args)
        {
            var o = new HelperOptions();
            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                string? Next() => i + 1 < args.Length ? args[++i] : null;
                switch (a.ToLowerInvariant())
                {
                    case "--runtime-dir": o.RuntimeDir = Next(); break;
                    case "--port": if (int.TryParse(Next(), out var p) && p >= 0 && p <= 65535) o.Port = p; break;
                    case "--bind": o.BindAny = string.Equals(Next(), "any", StringComparison.OrdinalIgnoreCase); break;
                    case "--host": o.Host = Next(); break;
                    case "--wait-arm": o.WaitForArm = true; break;
                    case "--no-window": o.NoWindow = true; break;
                    case "--help":
                    case "-h": o.ShowHelp = true; break;
                }
            }
            return o;
        }
    }
}