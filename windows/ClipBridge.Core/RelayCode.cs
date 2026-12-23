using System.Text;

namespace ClipBridge.Core;

/// <summary>cyime://relay?v=1&amp;g=&lt;uuid&gt;&amp;k=&lt;base64url 32 bytes&gt;&amp;u=&lt;WebDAV URL&gt;</summary>
public sealed class RelayCode
{
    public string GroupId { get; }
    public byte[] Key { get; }
    public string Url { get; }

    public RelayCode(string groupId, byte[] key, string url)
    {
        if (!Guid.TryParseExact(groupId, "D", out var parsed))
            throw new ArgumentException("groupId must be a UUID", nameof(groupId));
        if (key is null || key.Length != RelayEnvelope.KeySize)
            throw new ArgumentException("relay key must be 32 bytes", nameof(key));
        GroupId = parsed.ToString("D").ToLowerInvariant();
        Key = key.ToArray();
        Url = url ?? string.Empty;
    }

    public override string ToString() =>
        "cyime://relay?v=1&g=" + GroupId +
        "&k=" + Convert.ToBase64String(Key).TrimEnd('=').Replace('+', '-').Replace('/', '_') +
        "&u=" + Uri.EscapeDataString(Url);

    public static RelayCode Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("同步码为空。");
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("cyime://relay?", StringComparison.Ordinal))
            throw new ArgumentException("这不是 CyIME 的同步码。");

        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in trimmed.Substring("cyime://relay?".Length).Split('&'))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var name = part.Substring(0, eq);
            var value = Unescape(part.Substring(eq + 1));
            query.TryAdd(name, value);
        }

        if (!query.TryGetValue("v", out var version) || version != "1")
            throw new ArgumentException("同步码版本不支持，请把两边都更新到最新版。");
        if (!query.TryGetValue("g", out var groupText) ||
            !Guid.TryParseExact(groupText, "D", out var group))
            throw new ArgumentException("同步码不完整。");

        query.TryGetValue("k", out var keyText);
        byte[] key;
        try { key = DecodeBase64Url(keyText ?? string.Empty); }
        catch (FormatException) { throw new ArgumentException("同步码不完整。"); }
        if (key.Length != RelayEnvelope.KeySize) throw new ArgumentException("同步码不完整。");

        query.TryGetValue("u", out var url);
        return new RelayCode(group.ToString("D").ToLowerInvariant(), key, url ?? string.Empty);
    }

    private static byte[] DecodeBase64Url(string value)
    {
        var s = value.Trim().Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
            case 1: throw new FormatException("invalid base64url");
        }
        return Convert.FromBase64String(s);
    }

    // Mirrors CyIME's percent-decoder: %XX becomes a raw byte, then UTF-8 decode.
    private static string Unescape(string text)
    {
        using var output = new MemoryStream();
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '%' && i + 2 < text.Length &&
                Uri.IsHexDigit(text[i + 1]) && Uri.IsHexDigit(text[i + 2]))
            {
                output.WriteByte(Convert.ToByte(text.Substring(i + 1, 2), 16));
                i += 3;
            }
            else
            {
                var bytes = Encoding.UTF8.GetBytes(c.ToString());
                output.Write(bytes, 0, bytes.Length);
                i++;
            }
        }
        return Encoding.UTF8.GetString(output.ToArray());
    }
}