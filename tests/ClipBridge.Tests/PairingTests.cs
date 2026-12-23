using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClipBridge.Pairing;

namespace ClipBridge.Tests;

public static class PairingTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        yield return ("pairing: wrong secret rejected, correct secret 201 once, reuse 410", PairAndSingleUse);
        yield return ("pairing: status and clipboard require bearer authentication", StatusAndClipboardAuth);
        yield return ("pairing: logs and status contain no secrets, tokens, clipboard text or credentials", LogsAndStatusRedacted);
        yield return ("pairing: port fallback when preferred port is occupied and release on stop", PortFallbackAndRelease);
        yield return ("pairing: runtime cleanup removes QR/status/secret files but preserves unrelated files", RuntimeCleanup);
        yield return ("qr: offline matrix and PNG decode to exact pairing payload", QrMatchesPayload);
        yield return ("pairing: helper exe end-to-end handshake, redaction, cleanup and port release", HelperEndToEnd);
    }

    private static (PairingSession Session, PairingHttpServer Server) StartServer(PairingCertificate cert, PairingLog log, int preferredPort)
    {
        var session = new PairingSession();
        var server = new PairingHttpServer(session, cert.Certificate, IPAddress.Loopback, preferredPort, log);
        server.Start();
        return (session, server);
    }

    private static HttpClient CreateClient(int port, string fingerprint, Action<string>? capture = null)
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    if (certificate is null) return false;
                    var fp = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();
                    capture?.Invoke(fp);
                    return fp == fingerprint;
                },
            },
        };
        return new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(10),
        };
    }

    private static async Task<(HttpStatusCode Code, string Body)> Send(HttpClient client, HttpMethod method, string path, string? json = null, string? bearer = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (bearer is not null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body);
    }

    private static string PairJson(string pairingId, string secret, int v = 2) =>
        JsonSerializer.Serialize(new Dictionary<string, object> { ["v"] = v, ["pairing_id"] = pairingId, ["secret"] = secret });

    private static async Task PairAndSingleUse()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ClipBridge-Pair-Test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var cert = new PairingCertificate();
            using var log = new PairingLog(Path.Combine(dir, "pairing.log"));
            var (session, server) = StartServer(cert, log, 0);
            await using (server)
            {
                using var client = CreateClient(server.Port, cert.Sha256Fingerprint);
                var wrong = await Send(client, HttpMethod.Post, "/api/pair", PairJson(session.PairingId, "wrong-secret"));
                Check.Equal(HttpStatusCode.Unauthorized, wrong.Code, "wrong secret status");
                var wrongPid = await Send(client, HttpMethod.Post, "/api/pair", PairJson(Guid.NewGuid().ToString("D"), session.Secret));
                Check.Equal(HttpStatusCode.Unauthorized, wrongPid.Code, "wrong pairing id status");
                var wrongVersion = await Send(client, HttpMethod.Post, "/api/pair", PairJson(session.PairingId, session.Secret, 1));
                Check.Equal(HttpStatusCode.Unauthorized, wrongVersion.Code, "wrong protocol version status");

                var ok = await Send(client, HttpMethod.Post, "/api/pair", PairJson(session.PairingId, session.Secret));
                Check.Equal(HttpStatusCode.Created, ok.Code, "correct secret status");
                using var doc = JsonDocument.Parse(ok.Body);
                Check.Equal(2, doc.RootElement.GetProperty("v").GetInt32(), "pair v");
                Check.Equal(session.ServerId, doc.RootElement.GetProperty("server_id").GetString(), "server id");
                Check.Equal(PairingSession.ServerName, doc.RootElement.GetProperty("server_name").GetString(), "server name");
                Check.Equal(session.DeviceId, doc.RootElement.GetProperty("device_id").GetString(), "device id");
                var token = doc.RootElement.GetProperty("access_token").GetString();
                Check.Equal(session.AccessToken, token, "access token returned");
                Check.True(!string.IsNullOrEmpty(token), "token non-empty");

                var replay = await Send(client, HttpMethod.Post, "/api/pair", PairJson(session.PairingId, session.Secret));
                Check.Equal(HttpStatusCode.Gone, replay.Code, "second use of same secret rejected");
                var afterReplay = await Send(client, HttpMethod.Post, "/api/pair", PairJson(session.PairingId, "wrong-secret"));
                Check.Equal(HttpStatusCode.Gone, afterReplay.Code, "used pairing stays closed");
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static async Task StatusAndClipboardAuth()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ClipBridge-Pair-Test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var cert = new PairingCertificate();
            using var log = new PairingLog(Path.Combine(dir, "pairing.log"));
            var (session, server) = StartServer(cert, log, 0);
            await using (server)
            {
                using var client = CreateClient(server.Port, cert.Sha256Fingerprint);
                Check.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Get, "/api/status")).Code, "status no auth");
                Check.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Get, "/api/status", bearer: session.AccessToken)).Code, "status before pair not authorized");
                Check.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Get, "/api/clipboard")).Code, "clipboard no auth");
                Check.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Put, "/api/clipboard", "x")).Code, "clipboard put no auth");

                var paired = await Send(client, HttpMethod.Post, "/api/pair", PairJson(session.PairingId, session.Secret));
                Check.Equal(HttpStatusCode.Created, paired.Code, "pair ok");
                Check.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Get, "/api/status", bearer: "wrong-token")).Code, "status wrong bearer");
                var status = await Send(client, HttpMethod.Get, "/api/status", bearer: session.AccessToken);
                Check.Equal(HttpStatusCode.OK, status.Code, "status authorized");
                using var doc = JsonDocument.Parse(status.Body);
                Check.Equal(2, doc.RootElement.GetProperty("v").GetInt32(), "status v");
                Check.True(doc.RootElement.GetProperty("connected").GetBoolean(), "connected");
                Check.True(doc.RootElement.GetProperty("send_enabled").GetBoolean(), "send_enabled");
                Check.True(doc.RootElement.GetProperty("receive_enabled").GetBoolean(), "receive_enabled");
                Check.Equal(session.DeviceId, doc.RootElement.GetProperty("device_id").GetString(), "status device id");
                Check.False(doc.RootElement.GetProperty("push").GetBoolean(), "push false");

                Check.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Get, "/api/clipboard", bearer: "wrong-token")).Code, "clipboard wrong bearer");
                Check.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Put, "/api/clipboard", "PRIVATE-BODY", bearer: "wrong-token")).Code, "clipboard put wrong bearer");
                var get = await Send(client, HttpMethod.Get, "/api/clipboard", bearer: session.AccessToken);
                Check.Equal(HttpStatusCode.NoContent, get.Code, "clipboard get authorized 204");
                Check.Equal(string.Empty, get.Body, "clipboard get empty");
                const string clipboardBody = "PRIVATE-CLIPBOARD-BODY-42";
                var put = await Send(client, HttpMethod.Put, "/api/clipboard", clipboardBody, bearer: session.AccessToken);
                Check.Equal(HttpStatusCode.NoContent, put.Code, "clipboard put authorized 204");
                Check.Equal(string.Empty, put.Body, "clipboard put does not echo");
                Check.Equal(HttpStatusCode.NotFound, (await Send(client, HttpMethod.Get, "/api/unknown", bearer: session.AccessToken)).Code, "unknown route 404");
                await server.StopAsync();
                var logText = string.Join("\n", log.Lines);
                Check.False(logText.Contains(clipboardBody), "log must not contain clipboard body");
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private static async Task LogsAndStatusRedacted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ClipBridge-Pair-Test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var cert = new PairingCertificate();
            using var log = new PairingLog(Path.Combine(dir, "pairing.log"));
            var (session, server) = StartServer(cert, log, 0);
            await using (server)
            {
                var status = new PairingStatus { State = "waiting", Port = server.Port, Pid = Environment.ProcessId, Bind = "loopback" };
                PairingRuntime.WriteStatus(dir, status);
                using var client = CreateClient(server.Port, cert.Sha256Fingerprint);
                var wrong = await Send(client, HttpMethod.Post, "/api/pair", PairJson(session.PairingId, "WRONG-SECRET-VALUE-99"));
                Check.Equal(HttpStatusCode.Unauthorized, wrong.Code, "wrong secret");
                var ok = await Send(client, HttpMethod.Post, "/api/pair", PairJson(session.PairingId, session.Secret));
                Check.Equal(HttpStatusCode.Created, ok.Code, "pair ok");
                var body = "CLIPBOARD-PRIVATE-CONTENT-77";
                Check.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Put, "/api/clipboard", body, bearer: session.AccessToken)).Code, "clipboard put");
                Check.Equal(HttpStatusCode.OK, (await Send(client, HttpMethod.Get, "/api/status", bearer: session.AccessToken)).Code, "status");
                await server.StopAsync();
            }
            var logText = File.Exists(Path.Combine(dir, "pairing.log")) ? File.ReadAllText(Path.Combine(dir, "pairing.log")) : string.Join("\n", log.Lines);
            var statusText = File.ReadAllText(Path.Combine(dir, "status.json"));
            foreach (var secret in new[] { session.Secret, session.AccessToken, "WRONG-SECRET-VALUE-99", "CLIPBOARD-PRIVATE-CONTENT-77", "WEBDAV-PASSWORD-42" })
            {
                Check.False(logText.Contains(secret), "log must not contain sensitive value");
                Check.False(statusText.Contains(secret), "status must not contain sensitive value");
            }
            Check.True(logText.Contains("pair.success"), "log records pair.success");
            Check.True(logText.Contains("pair.reject"), "log records rejection");
            Check.True(logText.Contains("http.request"), "log records requests");
            var logLines = log.Lines;
            foreach (var line in logLines)
            {
                Check.False(line.Contains("WRONG-SECRET-VALUE-99"), "in-memory log redacted");
                Check.False(line.Contains(session.Secret), "in-memory log no secret");
                Check.False(line.Contains(session.AccessToken), "in-memory log no token");
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
        await Task.CompletedTask;
    }

    private static async Task PortFallbackAndRelease()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ClipBridge-Pair-Test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var occupied = ((IPEndPoint)blocker.LocalEndpoint).Port;
        try
        {
            using var cert = new PairingCertificate();
            using var log = new PairingLog(Path.Combine(dir, "pairing.log"));
            var session = new PairingSession();
            var server = new PairingHttpServer(session, cert.Certificate, IPAddress.Loopback, occupied, log);
            server.Start();
            var chosen = server.Port;
            Check.True(server.UsedFallbackPort, "fallback flag set");
            Check.True(chosen != occupied && chosen > 0, "chosen different free port");
            Check.True(log.Lines.Any(l => l.Contains("port.busy")), "busy port logged");
            await server.DisposeAsync();
            var probe = new TcpListener(IPAddress.Loopback, chosen);
            probe.Start();
            probe.Stop();
        }
        finally
        {
            blocker.Stop();
            try { Directory.Delete(dir, true); } catch { }
        }
        await Task.CompletedTask;
    }

    private static async Task RuntimeCleanup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ClipBridge-Pair-Test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var name in new[] { PairingRuntime.QrFileName, PairingRuntime.StatusFileName, PairingRuntime.LogFileName, PairingRuntime.ArmFileName, PairingRuntime.StopFileName })
                File.WriteAllText(Path.Combine(dir, name), "temp");
            var sentinel = Path.Combine(dir, "sentinel.txt");
            File.WriteAllText(sentinel, "keep");
            PairingRuntime.Cleanup(dir);
            foreach (var name in new[] { PairingRuntime.QrFileName, PairingRuntime.StatusFileName, PairingRuntime.LogFileName, PairingRuntime.ArmFileName, PairingRuntime.StopFileName })
                Check.False(File.Exists(Path.Combine(dir, name)), "owned temp file removed: " + name);
            Check.True(File.Exists(sentinel), "unrelated sentinel preserved");
            File.Delete(sentinel);
            PairingRuntime.Cleanup(dir);
            Check.False(Directory.Exists(dir), "empty runtime directory removed");
        }
        finally
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
        await Task.CompletedTask;
    }

    private static Task QrMatchesPayload()
    {
        using var cert = new PairingCertificate();
        var session = new PairingSession();
        const string host = "192.168.137.1";
        const int port = 54321;
        var qrText = session.BuildQrText(host, port, cert.Sha256Fingerprint);
        var qr = QrCodeEncoder.EncodeText(qrText);
        Check.True(qr.Version >= 1 && qr.Version <= 20, "version supported");
        Check.Equal(qrText, QrTestDecoder.Decode(qr.Modules), "matrix decodes to exact qr text");
        Check.Equal(qr.Text, qrText, "qr object keeps original text");

        var decodedPayload = DecodePayload(qrText);
        Check.Equal(2, decodedPayload.RootElement.GetProperty("v").GetInt32(), "payload v");
        Check.Equal(session.ServerId, decodedPayload.RootElement.GetProperty("server_id").GetString(), "payload server_id");
        Check.Equal(PairingSession.ServerName, decodedPayload.RootElement.GetProperty("name").GetString(), "payload name");
        Check.Equal($"https://{host}:{port}", decodedPayload.RootElement.GetProperty("endpoints")[0].GetString(), "payload endpoint");
        Check.Equal(cert.Sha256Fingerprint, decodedPayload.RootElement.GetProperty("certificate_sha256").GetString(), "payload fingerprint");
        Check.Equal(session.PairingId, decodedPayload.RootElement.GetProperty("pairing_id").GetString(), "payload pairing_id");
        Check.Equal(session.Secret, decodedPayload.RootElement.GetProperty("secret").GetString(), "payload secret");
        Check.Equal(session.ExpiresAtUnix, decodedPayload.RootElement.GetProperty("expires_at").GetInt64(), "payload expires_at");

        var temp = Path.Combine(Path.GetTempPath(), "ClipBridge-Pair-Test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var png = Path.Combine(temp, PairingRuntime.QrFileName);
            QrPngWriter.WritePng(qr, png, scale: 5, quietZone: 4);
            Check.True(new FileInfo(png).Length > 100, "png written");
            var fromPng = QrTestDecoder.ReadPngMatrix(png);
            Check.Equal(qrText, QrTestDecoder.Decode(fromPng), "png pixels decode to exact payload");
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { }
        }
        return Task.CompletedTask;
    }

    private static JsonDocument DecodePayload(string qrText)
    {
        const string prefix = "cyime://pair?v=2&data=";
        Check.True(qrText.StartsWith(prefix, StringComparison.Ordinal), "qr prefix");
        var bytes = PairingSession.FromBase64Url(qrText.Substring(prefix.Length));
        return JsonDocument.Parse(bytes);
    }

    private static string LocateHelperExe()
    {
        var env = Environment.GetEnvironmentVariable("CLIPBRIDGE_PAIRING_EXE");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        for (var i = 0; i < 7; i++)
        {
            baseDir = Path.GetDirectoryName(baseDir) ?? baseDir;
            var candidate = Path.Combine(baseDir, "windows", "ClipBridge.Pairing", "bin", "Release", "net8.0-windows", "ClipBridge.Pairing.exe");
            if (File.Exists(candidate)) return candidate;
        }
        throw new TestFailure("ClipBridge.Pairing.exe not found; run via tests\\run-tests.ps1");
    }

    private static async Task HelperEndToEnd()
    {
        var exe = LocateHelperExe();
        var dir = PairingRuntime.NewRuntimeDirectory();
        Process? process = null;
        try
        {
            process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = $"--runtime-dir \"{dir}\" --port 0 --wait-arm --no-window",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(exe)!,
                },
            };
            process.Start();
            var prepared = await WaitStatus(dir, s => s.State == "prepared", 8000);
            Check.True(prepared.Port > 0, "helper selected port");
            Check.True(File.Exists(Path.Combine(dir, PairingRuntime.QrFileName)), "helper wrote qr png");
            Check.True(Directory.GetFiles(dir).All(f => !f.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".crt", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)),
                "no certificate files written");
            File.WriteAllText(Path.Combine(dir, PairingRuntime.ArmFileName), "arm");
            var waiting = await WaitStatus(dir, s => s.State == "waiting", 5000);
            Check.Equal(prepared.Port, waiting.Port, "port stays same");

            var matrix = QrTestDecoder.ReadPngMatrix(Path.Combine(dir, PairingRuntime.QrFileName));
            var qrText = QrTestDecoder.Decode(matrix);
            using var payload = DecodePayload(qrText);
            var secret = payload.RootElement.GetProperty("secret").GetString()!;
            var pairingId = payload.RootElement.GetProperty("pairing_id").GetString()!;
            var fingerprint = payload.RootElement.GetProperty("certificate_sha256").GetString()!;
            var endpoint = payload.RootElement.GetProperty("endpoints")[0].GetString()!;
            Check.Equal($"https://127.0.0.1:{prepared.Port}", endpoint, "loopback endpoint");
            string? observedFingerprint = null;
            using var client = CreateClient(prepared.Port, fingerprint, fp => observedFingerprint = fp);
            var pair = await Send(client, HttpMethod.Post, "/api/pair", PairJson(pairingId, secret));
            Check.Equal(HttpStatusCode.Created, pair.Code, "helper pair 201");
            using var pairDoc = JsonDocument.Parse(pair.Body);
            var token = pairDoc.RootElement.GetProperty("access_token").GetString()!;
            Check.Equal(fingerprint, observedFingerprint, "TLS certificate matches QR fingerprint");
            Check.Equal(HttpStatusCode.Gone, (await Send(client, HttpMethod.Post, "/api/pair", PairJson(pairingId, secret))).Code, "helper replay 410");

            var status = await Send(client, HttpMethod.Get, "/api/status", bearer: token);
            Check.Equal(HttpStatusCode.OK, status.Code, "helper status 200");
            Check.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Get, "/api/status")).Code, "helper status unauth 401");
            Check.Equal(HttpStatusCode.Unauthorized, (await Send(client, HttpMethod.Get, "/api/clipboard")).Code, "helper clipboard unauth 401");
            Check.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Get, "/api/clipboard", bearer: token)).Code, "helper clipboard get 204");
            const string clipBody = "HELPER-CLIPBOARD-BODY-100";
            Check.Equal(HttpStatusCode.NoContent, (await Send(client, HttpMethod.Put, "/api/clipboard", clipBody, bearer: token)).Code, "helper clipboard put 204");

            var pairedStatus = await WaitStatus(dir, s => s.State == "paired", 3000);
            Check.Equal("paired", pairedStatus.State, "status file reflects paired");
            var logText = ReadAllTextShared(Path.Combine(dir, PairingRuntime.LogFileName));
            foreach (var sensitive in new[] { secret, token, clipBody, "WEBDAV-PASSWORD-42" })
            {
                Check.False(logText.Contains(sensitive), "helper log redacted");
                Check.False(File.ReadAllText(Path.Combine(dir, PairingRuntime.StatusFileName)).Contains(sensitive), "helper status redacted");
            }
            var logLines = logText.Split('\n');
            foreach (var line in logLines)
            {
                Check.False(line.Contains(secret), "helper log line no secret");
                Check.False(line.Contains(token), "helper log line no token");
                Check.False(line.Contains(clipBody), "helper log line no body");
            }

            File.WriteAllText(Path.Combine(dir, PairingRuntime.StopFileName), "stop");
            var exited = await Task.Run(() => process.WaitForExit(8000));
            Check.True(exited, "helper exited after stop signal");
            Check.Equal(0, process.ExitCode, "helper exit code 0");
            Check.False(Directory.Exists(dir), "helper removed runtime directory and temp files");
            var probe = new TcpListener(IPAddress.Loopback, prepared.Port);
            probe.Start();
            probe.Stop();
        }
        finally
        {
            try
            {
                if (process is { HasExited: false }) { process.Kill(true); process.WaitForExit(3000); }
            }
            catch { }
            try { PairingRuntime.Cleanup(dir); } catch { }
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }
    }

    private static string ReadAllTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<PairingStatus> WaitStatus(string dir, Func<PairingStatus, bool> predicate, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var status = PairingRuntime.ReadStatus(dir);
            if (status is not null && predicate(status)) return status;
            await Task.Delay(50);
        }
        var last = PairingRuntime.ReadStatus(dir);
        throw new TestFailure($"timeout waiting for helper status (last={last?.State ?? "null"})");
    }
}