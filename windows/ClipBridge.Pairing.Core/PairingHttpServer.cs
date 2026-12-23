using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace ClipBridge.Pairing;

public sealed class PairingHttpServer : IAsyncDisposable
{
    private readonly PairingSession _session;
    private readonly X509Certificate2 _certificate;
    private readonly PairingLog _log;
    private readonly IPAddress _bindAddress;
    private readonly int _preferredPort;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, Task> _clients = new();
    private TcpListener? _listener;
    private Task? _acceptTask;
    private int _clientId;
    private bool _started;

    public int Port { get; private set; }
    public bool UsedFallbackPort { get; private set; }

    public PairingHttpServer(PairingSession session, X509Certificate2 certificate, IPAddress bindAddress, int preferredPort, PairingLog log)
    {
        _session = session;
        _certificate = certificate;
        _bindAddress = bindAddress;
        _preferredPort = preferredPort;
        _log = log;
    }

    public void Start()
    {
        if (_started) throw new InvalidOperationException("already started");
        _started = true;
        TcpListener listener;
        if (_preferredPort > 0)
        {
            listener = new TcpListener(_bindAddress, _preferredPort);
            try
            {
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            catch (SocketException ex)
            {
                _log.Warn("port.busy", $"preferred={_preferredPort} error={ex.SocketErrorCode}");
                listener = new TcpListener(_bindAddress, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                UsedFallbackPort = true;
            }
        }
        else
        {
            listener = new TcpListener(_bindAddress, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        _listener = listener;
        _log.Info("server.start", $"bind={_bindAddress} port={Port} fallback={UsedFallbackPort}");
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        var listener = _listener!;
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }
            var id = Interlocked.Increment(ref _clientId);
            var task = Task.Run(() => HandleClientAsync(client, id));
            _clients[id] = task;
            _ = task.ContinueWith(t => _clients.TryRemove(id, out _), TaskScheduler.Default);
        }
    }

    private async Task HandleClientAsync(TcpClient client, int id)
    {
        try
        {
            using (client)
            using (var ssl = new SslStream(client.GetStream(), false))
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _certificate,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                        ClientCertificateRequired = false,
                        CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    }, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException or ObjectDisposedException)
                {
                    if (!_cts.IsCancellationRequested) _log.Warn("tls.fail", $"type={ex.GetType().Name}");
                    return;
                }

                var head = await ReadHeadAsync(ssl, timeout.Token).ConfigureAwait(false);
                if (head is null) return;
                var lines = head.Split("\r\n", StringSplitOptions.None);
                if (lines.Length == 0) return;
                var parts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                {
                    await WriteResponseAsync(ssl, 400, null, timeout.Token).ConfigureAwait(false);
                    return;
                }
                var method = parts[0].ToUpperInvariant();
                var target = parts[1];
                var queryIndex = target.IndexOf('?');
                var path = queryIndex >= 0 ? target[..queryIndex] : target;

                int contentLength = 0;
                string? authorization = null;
                for (var i = 1; i < lines.Length; i++)
                {
                    var line = lines[i];
                    var idx = line.IndexOf(':');
                    if (idx <= 0) continue;
                    var name = line[..idx].Trim().ToLowerInvariant();
                    var value = line[(idx + 1)..].Trim();
                    if (name == "content-length")
                    {
                        if (!int.TryParse(value, out contentLength) || contentLength < 0) contentLength = -1;
                    }
                    else if (name == "authorization") authorization = value;
                    else if (name == "transfer-encoding" && value.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                        contentLength = -1;
                }

                var isPair = method == "POST" && path == "/api/pair";
                var maxBody = isPair ? 16 * 1024 : 256 * 1024;
                if (contentLength < 0 || contentLength > maxBody)
                {
                    await WriteResponseAsync(ssl, 413, null, timeout.Token).ConfigureAwait(false);
                    _log.Info("http.request", "method=" + SafeMethod(method) + " route=invalid code=413");
                    return;
                }
                var body = isPair ? new byte[contentLength] : null;
                var read = 0;
                var buffer = new byte[16 * 1024];
                while (read < contentLength)
                {
                    var want = Math.Min(buffer.Length, contentLength - read);
                    var n = await ssl.ReadAsync(buffer.AsMemory(0, want), timeout.Token).ConfigureAwait(false);
                    if (n <= 0) return;
                    if (body is not null) Buffer.BlockCopy(buffer, 0, body, read, n);
                    read += n;
                }

                var (code, responseBody, route, pairEvent) = Route(method, path, authorization, body);
                await WriteResponseAsync(ssl, code, responseBody, timeout.Token).ConfigureAwait(false);
                _log.Info("http.request", $"method={SafeMethod(method)} route={route} code={code}");
                if (pairEvent == "pair.success") _log.Info("pair.success", $"device_created=true");
                else if (pairEvent is not null) _log.Warn("pair.reject", $"reason={pairEvent} code={code}");
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Client disconnected or timed out; never log request data.
        }
        catch (Exception ex)
        {
            _log.Error("client.error", $"type={ex.GetType().Name}");
        }
        finally
        {
            try { client.Close(); } catch { }
        }
    }

    private (int Code, string? Body, string Route, string? PairEvent) Route(string method, string path, string? authorization, byte[]? body)
    {
        if (method == "POST" && path == "/api/pair")
        {
            try
            {
                using var doc = JsonDocument.Parse(body ?? Array.Empty<byte>());
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return (401, null, "pair", "malformed");
                var v = root.TryGetProperty("v", out var ve) && ve.TryGetInt32(out var vi) ? vi : 0;
                var pid = root.TryGetProperty("pairing_id", out var pe) && pe.ValueKind == JsonValueKind.String ? pe.GetString() : null;
                var sec = root.TryGetProperty("secret", out var se) && se.ValueKind == JsonValueKind.String ? se.GetString() : null;
                var result = _session.TryPair(v, pid, sec);
                if (!result.Ok)
                    return (result.StatusCode, null, "pair", result.Failure == PairFailure.Gone ? "secret_used" : "invalid_credentials");
                var response = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["v"] = 2,
                    ["server_id"] = _session.ServerId,
                    ["server_name"] = PairingSession.ServerName,
                    ["device_id"] = _session.DeviceId,
                    ["access_token"] = result.AccessToken!,
                });
                return (201, response, "pair", "pair.success");
            }
            catch (JsonException)
            {
                return (401, null, "pair", "malformed");
            }
        }

        if (method == "GET" && path == "/api/status")
        {
            if (!_session.IsAuthorized(authorization)) return (401, null, "status", null);
            var response = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["v"] = 2,
                ["connected"] = true,
                ["send_enabled"] = true,
                ["receive_enabled"] = true,
                ["device_id"] = _session.DeviceId,
                ["push"] = false,
                ["push_pin"] = null,
                ["push_port"] = null,
                ["push_failed"] = false,
            });
            return (200, response, "status", null);
        }

        if ((method == "GET" || method == "PUT") && path == "/api/clipboard")
        {
            // Handshake-only endpoint: authenticated requests always return 204.
            // Clipboard text is never stored, echoed, or logged by the pairing helper.
            return (_session.IsAuthorized(authorization) ? 204 : 401, null, "clipboard", null);
        }

        return (404, null, "other", null);
    }

    private static async Task<string?> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(512);
        var one = new byte[1];
        while (bytes.Count < 8192)
        {
            var n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
            if (n <= 0) return null;
            bytes.Add(one[0]);
            var c = bytes.Count;
            if (c >= 4 && bytes[c - 4] == 13 && bytes[c - 3] == 10 && bytes[c - 2] == 13 && bytes[c - 1] == 10)
                return Encoding.ASCII.GetString(bytes.ToArray(), 0, c - 4);
        }
        return null;
    }

    private static async Task WriteResponseAsync(Stream stream, int code, string? body, CancellationToken ct)
    {
        var bytes = body is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
        var reason = code switch
        {
            200 => "OK",
            201 => "Created",
            204 => "No Content",
            400 => "Bad Request",
            401 => "Unauthorized",
            404 => "Not Found",
            410 => "Gone",
            413 => "Payload Too Large",
            _ => "Error",
        };
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(code).Append(' ').Append(reason).Append("\r\n");
        head.Append("Cache-Control: no-store\r\n");
        head.Append("Connection: close\r\n");
        if (bytes.Length > 0) head.Append("Content-Type: application/json; charset=utf-8\r\n");
        head.Append("Content-Length: ").Append(bytes.Length).Append("\r\n\r\n");
        var outHead = Encoding.ASCII.GetBytes(head.ToString());
        await stream.WriteAsync(outHead, ct).ConfigureAwait(false);
        if (bytes.Length > 0) await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string SafeMethod(string method) => method switch
    {
        "GET" => "GET",
        "POST" => "POST",
        "PUT" => "PUT",
        _ => "OTHER",
    };

    public async Task StopAsync()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        if (_acceptTask is not null)
        {
            try { await Task.WhenAny(_acceptTask, Task.Delay(2000)).ConfigureAwait(false); } catch { }
        }
        try
        {
            var all = _clients.Values.ToArray();
            if (all.Length > 0) await Task.WhenAny(Task.WhenAll(all), Task.Delay(1000)).ConfigureAwait(false);
        }
        catch { }
        _log.Info("server.stop", $"port={Port}");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}