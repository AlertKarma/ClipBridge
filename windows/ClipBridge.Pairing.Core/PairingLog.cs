using System.Text.RegularExpressions;

namespace ClipBridge.Pairing;

public sealed class PairingLog : IDisposable
{
    private readonly object _gate = new();
    private readonly string? _path;
    private static readonly Regex SensitivePattern = new(
        @"(?i)(secret|token|access_token|password|bearer|authorization|clipboard)\s*[=:]\s*\S+",
        RegexOptions.Compiled);

    public List<string> Lines { get; } = new();

    public PairingLog(string? path)
    {
        _path = path;
        if (!string.IsNullOrEmpty(_path))
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            try
            {
                var info = new FileInfo(_path);
                if (!info.Exists) File.WriteAllText(_path, string.Empty);
            }
            catch { }
        }
    }

    public void Info(string code, string details = "") => Write("INFO", code, details);
    public void Warn(string code, string details = "") => Write("WARN", code, details);
    public void Error(string code, string details = "") => Write("ERROR", code, details);

    private void Write(string level, string code, string details)
    {
        var safeCode = SanitizeToken(code);
        var safeDetails = SanitizeDetails(details);
        var line = $"{DateTimeOffset.UtcNow:O} {level} {safeCode}{(safeDetails.Length > 0 ? " " + safeDetails : string.Empty)}";
        lock (_gate)
        {
            Lines.Add(line);
            if (string.IsNullOrEmpty(_path)) return;
            try { File.AppendAllText(_path, line + Environment.NewLine); } catch { }
        }
    }

    private static string SanitizeToken(string value)
    {
        var cleaned = value.Replace("\r", "").Replace("\n", "").Replace(" ", "_");
        return cleaned.Length > 64 ? cleaned[..64] : cleaned;
    }

    private static string SanitizeDetails(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var oneLine = value.Replace("\r", " ").Replace("\n", " ");
        oneLine = SensitivePattern.Replace(oneLine, m => m.Groups[1].Value + "=[redacted]");
        return oneLine.Length > 240 ? oneLine[..240] : oneLine;
    }

    public void Dispose() { }
}