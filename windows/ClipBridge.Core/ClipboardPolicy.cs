namespace ClipBridge.Core;

public enum TextRejectReason
{
    None,
    Blank,
    Nul,
    InvalidUnicode,
    Oversize,
}

public sealed record TextCheckResult(bool Ok, TextRejectReason Reason, int ByteCount, byte[]? Utf8Bytes, string? Hash)
{
    public static TextCheckResult Fail(TextRejectReason reason, int bytes = 0) =>
        new(false, reason, bytes, null, null);
}

public static class TextRules
{
    public const int MaxTextBytes = RelayItem.MaxTextBytes;

    public static TextCheckResult Check(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.All(char.IsWhiteSpace))
            return TextCheckResult.Fail(TextRejectReason.Blank, 0);
        if (text.IndexOf('\0') >= 0)
            return TextCheckResult.Fail(TextRejectReason.Nul, 0);
        if (!RelayItem.TryGetStrictUtf8Bytes(text, out var bytes))
            return TextCheckResult.Fail(TextRejectReason.InvalidUnicode, 0);
        if (bytes.Length > MaxTextBytes)
            return TextCheckResult.Fail(TextRejectReason.Oversize, bytes.Length);
        return new TextCheckResult(true, TextRejectReason.None, bytes.Length, bytes, RelayItem.Sha256Hex(bytes));
    }

    public static string ReasonCode(TextRejectReason reason) => reason switch
    {
        TextRejectReason.Blank => "blank",
        TextRejectReason.Nul => "nul",
        TextRejectReason.InvalidUnicode => "invalid_unicode",
        TextRejectReason.Oversize => "oversize",
        _ => "ok",
    };
}

/// <summary>
/// Windows clipboard format gate. The clipboard must provide CF_UNICODETEXT and must not contain
/// binary, media, file-list, embedded-object or RTF payloads. App annotation formats (HTML Format,
/// Chromium internal formats, OLE DataObject bookkeeping, etc.) are ignored and never read/uploaded;
/// only the CF_UNICODETEXT string is synced.
/// </summary>
public static class ClipboardFormatPolicy
{
    public const int CfText = 1;
    public const int CfOemText = 7;
    public const int CfUnicodeText = 13;
    public const int CfLocale = 16;

    private static readonly HashSet<int> AllowedIds = new() { CfText, CfOemText, CfUnicodeText, CfLocale };

    // Registered formats that carry non-text payloads or rich-text formatting.
    private static readonly string[] RejectedRegisteredNames =
    {
        "Rich Text Format",
        "RTF",
        "PNG",
        "JFIF",
        "JPEG",
        "JPG",
        "GIF",
        "TIFF",
        "WebP",
        "BMP",
        "image/png",
        "image/jpeg",
        "image/jpg",
        "image/gif",
        "image/webp",
        "image/bmp",
        "FileGroupDescriptorW",
        "FileGroupDescriptor",
        "FileContents",
        "FileContentsW",
        "FileNameW",
        "Object Descriptor",
        "Embed Source",
        "Embedded Object",
        "Link Source",
        "Link Source Descriptor",
        "OLE Object",
        "EnhancedMetafile",
        "MetafilePict",
        "Bitmap",
        "DeviceIndependentBitmap",
        "DIB",
    };

    public static bool HasUnicodeText(IEnumerable<int> formats) => formats.Contains(CfUnicodeText);

    public static bool IsPlainTextOnly(IEnumerable<int> formats, Func<int, string?>? nameResolver = null)
    {
        var list = formats.ToArray();
        if (!list.Contains(CfUnicodeText)) return false;
        foreach (var id in list)
        {
            if (AllowedIds.Contains(id)) continue;
            // Any other predefined (non-registered) clipboard format is a binary/GDI/private payload.
            if (id < 0xC000) return false;
            if (nameResolver is null) return false;
            var name = nameResolver(id);
            if (string.IsNullOrWhiteSpace(name)) return false;
            if (IsRejectedRegisteredName(name)) return false;
            // Unknown/annotation registered formats are tolerated, but their data is never read.
        }
        return true;
    }

    private static bool IsRejectedRegisteredName(string name)
    {
        foreach (var rejected in RejectedRegisteredNames)
        {
            if (string.Equals(name, rejected, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return name.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
    }

    public static string Describe(IReadOnlyList<int> formats, Func<int, string?>? nameResolver = null)
    {
        var parts = new List<string>(formats.Count);
        foreach (var id in formats)
        {
            var label = id.ToString();
            if (id >= 0xC000 && nameResolver is not null)
            {
                var name = nameResolver(id);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    var safe = name.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    if (safe.Length > 40) safe = safe.Substring(0, 40);
                    label += ":" + safe;
                }
            }
            parts.Add(label);
        }
        var result = string.Join(",", parts);
        return result.Length > 240 ? result.Substring(0, 240) + "..." : result;
    }
}