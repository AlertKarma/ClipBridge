using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace ClipBridge.Core;

/// <summary>
/// WebDAV layout used by CyIME clipboard-relay-v1:
/// &lt;root&gt;/CyIME-Sync/&lt;groupId&gt;/clip/&lt;deviceId&gt;.cyr
/// </summary>
public sealed class WebDavRelayStore : IRelayStore, IDisposable
{
    private const string PropfindBody =
        "<?xml version=\"1.0\"?><d:propfind xmlns:d=\"DAV:\"><d:prop><d:getetag/><d:getlastmodified/><d:getcontentlength/></d:prop></d:propfind>";

    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly string _authorization;
    private readonly Uri _base;
    private readonly Uri _folder;
    private readonly string _groupId;

    public WebDavRelayStore(string root, string groupId, string user, string password, HttpMessageHandler? handler = null)
    {
        if (!Guid.TryParseExact(groupId, "D", out var parsedGroup))
            throw new ArgumentException("同步组标识无效。", nameof(groupId));
        _groupId = parsedGroup.ToString("D").ToLowerInvariant();

        var trimmed = (root ?? string.Empty).Trim().TrimEnd('/') + "/";
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
            throw new ArgumentException("请填写网盘的 WebDAV 地址，以 https:// 开头。", nameof(root));
        var local = baseUri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                    baseUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        if (baseUri.Scheme != Uri.UriSchemeHttps && !local)
            throw new ArgumentException("请填写网盘的 WebDAV 地址，以 https:// 开头。", nameof(root));
        if (!string.IsNullOrEmpty(baseUri.UserInfo))
            throw new ArgumentException("WebDAV 地址不能包含用户名或密码，请分别填写。", nameof(root));

        _base = baseUri;
        var groupSegment = Uri.EscapeDataString(_groupId);
        _folder = new Uri(_base, "CyIME-Sync/" + groupSegment + "/clip/");
        _authorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes((user ?? string.Empty) + ":" + (password ?? string.Empty)));

        if (handler is null)
        {
            var sockets = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                AutomaticDecompression = DecompressionMethods.None,
            };
            _client = new HttpClient(sockets) { Timeout = TimeSpan.FromSeconds(20) };
            _ownsClient = true;
        }
        else
        {
            _client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(20) };
            _ownsClient = true;
        }
    }

    public string FolderUrl => _folder.ToString();

    /// <summary>True when the last PROPFIND found no relay folder yet (404).</summary>
    public bool FolderMissing { get; private set; }

    public async Task EnsureFolderAsync(CancellationToken cancellationToken = default)
    {
        var groupSegment = Uri.EscapeDataString(_groupId);
        var levels = new[]
        {
            new Uri(_base, "CyIME-Sync/"),
            new Uri(_base, "CyIME-Sync/" + groupSegment + "/"),
            _folder,
        };
        foreach (var level in levels)
        {
            using var request = CreateRequest(new HttpMethod("MKCOL"), level, HttpContentFree());
            using var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            // 405 = already exists, which CyIME also treats as success.
            if (response.IsSuccessStatusCode || (int)response.StatusCode == 405) continue;
            ThrowFor(response, "建文件夹");
        }
    }

    public async Task PutAsync(string deviceId, byte[] file, CancellationToken cancellationToken = default)
    {
        var uri = FileUri(deviceId);
        var content = new ByteArrayContent(file ?? Array.Empty<byte>());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var request = CreateRequest(HttpMethod.Put, uri, content);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) ThrowFor(response, "上传");
    }

    public async Task<IReadOnlyList<RelayEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        var body = new StringContent(PropfindBody, Encoding.UTF8, "application/xml");
        using var request = CreateRequest(new HttpMethod("PROPFIND"), _folder, body);
        request.Headers.TryAddWithoutValidation("Depth", "1");
        using var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode == 404)
        {
            FolderMissing = true;
            return Array.Empty<RelayEntry>();
        }
        if (!response.IsSuccessStatusCode) ThrowFor(response, "读取");
        FolderMissing = false;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var bytes = await ReadLimitedAsync(stream, 4 * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        if (bytes is null) return Array.Empty<RelayEntry>();
        return ParseList(bytes);
    }

    public async Task<byte[]?> GetAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        var uri = FileUri(deviceId);
        using var request = CreateRequest(HttpMethod.Get, uri, null);
        using var response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode == 404) return null;
        if (!response.IsSuccessStatusCode) ThrowFor(response, "下载");
        if (response.Content.Headers.ContentLength is > RelayEnvelope.MaxFileBytes) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await ReadLimitedAsync(stream, RelayEnvelope.MaxFileBytes, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_ownsClient) _client.Dispose();
    }

    private Uri FileUri(string deviceId)
    {
        if (!Guid.TryParseExact(deviceId, "D", out var parsed))
            throw new ArgumentException("设备标识无效。", nameof(deviceId));
        return new Uri(_folder, parsed.ToString("D").ToLowerInvariant() + ".cyr");
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri uri, HttpContent? content)
    {
        var request = new HttpRequestMessage(method, uri) { Content = content };
        request.Headers.TryAddWithoutValidation("Authorization", _authorization);
        request.Headers.TryAddWithoutValidation("User-Agent", "ClipBridge/1.0");
        return request;
    }

    private static HttpContent? HttpContentFree() => null;

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption option, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.SendAsync(request, option, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            throw new RelayFailure("连不上网盘，请检查网络。", 0, ex);
        }
    }

    private static async Task<byte[]?> ReadLimitedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (output.Length + read > maxBytes) return null;
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private static void ThrowFor(HttpResponseMessage response, string what)
    {
        var status = (int)response.StatusCode;
        var message = status switch
        {
            401 => "网盘账号或密码不对。",
            403 => "网盘拒绝访问（403），请检查目录权限。",
            _ => "网盘" + what + "失败（" + status + "）。",
        };
        throw new RelayFailure(message, status);
    }

    public static IReadOnlyList<RelayEntry> ParseList(byte[] xmlBytes)
    {
        XDocument document;
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
            };
            using var reader = XmlReader.Create(new MemoryStream(xmlBytes), settings);
            document = XDocument.Load(reader);
        }
        catch (Exception)
        {
            return Array.Empty<RelayEntry>();
        }

        var result = new List<RelayEntry>();
        foreach (var response in document.Descendants().Where(e => e.Name.LocalName == "response"))
        {
            var href = ChildText(response, "href");
            if (string.IsNullOrEmpty(href)) continue;
            string decoded;
            try { decoded = Uri.UnescapeDataString(href.Replace("+", "%2B")).TrimEnd('/'); }
            catch (UriFormatException) { continue; }
            var name = decoded.Substring(decoded.LastIndexOf('/') + 1);
            if (!name.EndsWith(".cyr", StringComparison.OrdinalIgnoreCase)) continue;
            var stem = name.Substring(0, name.Length - 4);
            if (!Guid.TryParseExact(stem, "D", out var device)) continue;
            var canonical = device.ToString("D").ToLowerInvariant();
            var etag = ChildText(response, "getetag") ?? string.Empty;
            var modified = ChildText(response, "getlastmodified") ?? string.Empty;
            var length = long.TryParse(ChildText(response, "getcontentlength"), out var parsedLength) ? parsedLength : 0;
            var version = etag.Length > 0 ? etag : modified + "/" + length;
            result.Add(new RelayEntry(canonical, version, length));
        }
        return result;
    }

    private static string? ChildText(XElement element, string localName)
    {
        var child = element.Descendants().FirstOrDefault(e => e.Name.LocalName == localName);
        return child?.Value.Trim();
    }
}