using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using ClipBridge.Core;

namespace ClipBridge.Tests;

public sealed class TestFailure : Exception
{
    public TestFailure(string message) : base(message) { }
}

public static class Check
{
    public static void True(bool value, string message)
    {
        if (!value) throw new TestFailure(message);
    }

    public static void False(bool value, string message) => True(!value, message);

    public static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new TestFailure($"{message}: expected={expected} actual={actual}");
    }

    public static void Null(object? value, string message)
    {
        if (value is not null) throw new TestFailure($"{message}: expected null, got {value}");
    }

    public static async Task ThrowsAsync<T>(Func<Task> action, string message) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        catch (Exception ex) { throw new TestFailure($"{message}: expected {typeof(T).Name}, got {ex.GetType().Name}"); }
        throw new TestFailure($"{message}: expected {typeof(T).Name}, no exception");
    }

    public static void Throws<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        catch (Exception ex) { throw new TestFailure($"{message}: expected {typeof(T).Name}, got {ex.GetType().Name}"); }
        throw new TestFailure($"{message}: expected {typeof(T).Name}, no exception");
    }
}

public sealed class MemoryRelayStore : IRelayStore
{
    private readonly object _gate = new();
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int FolderCount { get; private set; }
    public int GetCount { get; private set; }
    public int PutCount { get; private set; }
    public bool FailPut { get; set; }
    public bool FailList { get; set; }
    public bool FailGet { get; set; }
    public bool ReturnCorruptOnGet { get; set; }

    public Task EnsureFolderAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate) FolderCount++;
        return Task.CompletedTask;
    }

    public Task PutAsync(string deviceId, byte[] file, CancellationToken cancellationToken = default)
    {
        if (FailPut) throw new RelayFailure("simulated put failure", 500);
        lock (_gate)
        {
            Files[deviceId] = file.ToArray();
            PutCount++;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RelayEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (FailList) throw new RelayFailure("simulated list failure", 503);
        lock (_gate)
        {
            var list = Files.Select(kv => new RelayEntry(kv.Key, VersionOf(kv.Value), kv.Value.LongLength)).ToArray();
            return Task.FromResult<IReadOnlyList<RelayEntry>>(list);
        }
    }

    public Task<byte[]?> GetAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        if (FailGet) throw new RelayFailure("simulated get failure", 503);
        lock (_gate)
        {
            GetCount++;
            if (!Files.TryGetValue(deviceId, out var bytes)) return Task.FromResult<byte[]?>(null);
            if (ReturnCorruptOnGet)
            {
                var copy = bytes.ToArray();
                copy[copy.Length - 1] ^= 0x40;
                return Task.FromResult<byte[]?>(copy);
            }
            return Task.FromResult<byte[]?>(bytes.ToArray());
        }
    }

    public void PutSealed(string deviceId, RelayItem item, RelayCode code)
    {
        lock (_gate) Files[deviceId] = RelayEnvelope.Seal(code.Key, code.GroupId, deviceId, item);
    }

    private static string VersionOf(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant().Substring(0, 12);
}

public sealed class RecordingLog : ILog
{
    public List<string> Lines { get; } = new();
    public void Info(string code, string details = "") => Lines.Add("INFO " + code + " " + details);
    public void Warn(string code, string details = "") => Lines.Add("WARN " + code + " " + details);
    public void Error(string code, string details = "") => Lines.Add("ERROR " + code + " " + details);
}

/// <summary>In-memory WebDAV endpoint behind HttpMessageHandler, with optional injected statuses.</summary>
public sealed class FakeWebDavHandler : HttpMessageHandler
{
    private readonly string _user;
    private readonly string _password;
    private readonly string _rootPath;
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collections = new(StringComparer.Ordinal);
    private readonly Queue<HttpStatusCode> _injected = new();
    public List<string> Requests { get; } = new();
    public int PropfindCount { get; private set; }

    public FakeWebDavHandler(string user = "me", string password = "pw", string rootPath = "/dav/")
    {
        _user = user;
        _password = password;
        _rootPath = rootPath.TrimEnd('/') + "/";
    }

    public void InjectStatus(HttpStatusCode status) => _injected.Enqueue(status);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        Requests.Add(request.Method.Method + " " + path + (request.Headers.TryGetValues("Depth", out var depth) ? " depth=" + string.Join(",", depth) : string.Empty));

        if (_injected.Count > 0) return Task.FromResult(new HttpResponseMessage(_injected.Dequeue()));
        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(_user + ":" + _password));
        var auth = request.Headers.Authorization;
        if (auth is null || auth.Scheme != "Basic" || auth.Parameter != expected.Split(' ')[1])
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

        switch (request.Method.Method)
        {
            case "MKCOL":
                if (_collections.Contains(path)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
                if (!path.StartsWith(_rootPath, StringComparison.Ordinal)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict));
                _collections.Add(path);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created));
            case "PUT":
            {
                var bytes = request.Content is null ? Array.Empty<byte>() : request.Content.ReadAsByteArrayAsync(cancellationToken).Result;
                _files[path] = bytes;
                var created = new HttpResponseMessage(HttpStatusCode.Created);
                created.Headers.ETag = new EntityTagHeaderValue("\"" + Convert.ToHexString(SHA256.HashData(bytes))[..12] + "\"");
                return Task.FromResult(created);
            }
            case "GET":
                if (_files.TryGetValue(path, out var file))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file.ToArray()) });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            case "PROPFIND":
                PropfindCount++;
                if (!_collections.Contains(path)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)207) { Content = new StringContent(BuildPropfind(path), Encoding.UTF8, "application/xml") });
            default:
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
        }
    }

    private string BuildPropfind(string folderPath)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?><D:multistatus xmlns:D=\"DAV:\">");
        sb.Append("<D:response><D:href>").Append(Escape(folderPath)).Append("</D:href></D:response>");
        foreach (var pair in _files.Where(p => p.Key.StartsWith(folderPath, StringComparison.Ordinal) &&
                                               !p.Key.Substring(folderPath.Length).Contains('/')))
        {
            var name = pair.Key.Substring(folderPath.LastIndexOf('/') + 1);
            var tag = Convert.ToHexString(SHA256.HashData(pair.Value))[..12];
            sb.Append("<D:response><D:href>").Append(Escape(folderPath + name)).Append("</D:href>")
                .Append("<D:propstat><D:prop><D:getetag>\"").Append(tag).Append("\"</D:getetag>")
                .Append("<D:getcontentlength>").Append(pair.Value.Length).Append("</D:getcontentlength>")
                .Append("</D:prop><D:status>HTTP/1.1 200 OK</D:status></D:propstat></D:response>");
        }
        sb.Append("</D:multistatus>");
        return sb.ToString();
    }

    private static string Escape(string path) => path.Replace("&", "&amp;").Replace("<", "&lt;");
}