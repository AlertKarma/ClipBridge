using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClipBridge.Core;

public sealed class AppConfig
{
    public string WebDavUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string GroupId { get; set; } = string.Empty;
    public string KeyBase64 { get; set; } = string.Empty;
    public string DeviceId { get; set; } = Guid.NewGuid().ToString("D").ToLowerInvariant();
    public int PollIntervalSeconds { get; set; } = 5;
    public bool Paused { get; set; }
    public bool StartWithWindows { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasRelayKey
    {
        get
        {
            try { return Convert.FromBase64String(KeyBase64).Length == RelayEnvelope.KeySize && Guid.TryParseExact(GroupId, "D", out _); }
            catch (FormatException) { return false; }
        }
    }

    public byte[] GetRelayKey() => Convert.FromBase64String(KeyBase64);

    public void ApplyRelayCode(string codeText)
    {
        var code = RelayCode.Parse(codeText);
        GroupId = code.GroupId;
        KeyBase64 = Convert.ToBase64String(code.Key);
        if (!string.IsNullOrWhiteSpace(code.Url)) WebDavUrl = code.Url;
    }

    public void EnsureDeviceId()
    {
        if (!Guid.TryParseExact(DeviceId, "D", out var parsed))
            parsed = Guid.NewGuid();
        DeviceId = parsed.ToString("D").ToLowerInvariant();
        PollIntervalSeconds = Math.Clamp(PollIntervalSeconds, 2, 60);
    }
}

public sealed class SyncState
{
    public string GroupId { get; set; } = string.Empty;
    public long SeenStamp { get; set; }
    public string? HeldHash { get; set; }
    public long HeldStamp { get; set; }
    public bool HeldReceived { get; set; }
    public RelayItem? PendingUpload { get; set; }
    public RelayItem? PendingRemote { get; set; }
}

public sealed class ProtectedJsonStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private readonly string _configPath;
    private readonly string _statePath;

    public ProtectedJsonStore(string configPath, string statePath)
    {
        _configPath = configPath;
        _statePath = statePath;
    }

    public AppConfig LoadConfig()
    {
        if (!File.Exists(_configPath)) return new AppConfig();
        var config = Load<AppConfig>(_configPath) ?? new AppConfig();
        config.EnsureDeviceId();
        return config;
    }

    public void SaveConfig(AppConfig config)
    {
        config.EnsureDeviceId();
        Save(_configPath, config);
    }

    public SyncState LoadState()
    {
        if (!File.Exists(_statePath)) return new SyncState();
        return Load<SyncState>(_statePath) ?? new SyncState();
    }

    public void SaveState(SyncState state) => Save(_statePath, state);

    private static T? Load<T>(string path) where T : class
    {
        byte[] protectedBytes;
        try { protectedBytes = File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("无法读取配置或状态文件。", ex);
        }
        byte[]? plain = null;
        try
        {
            plain = Dpapi.Unprotect(protectedBytes);
            return JsonSerializer.Deserialize<T>(plain, JsonOptions);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or Win32Exception)
        {
            throw new InvalidDataException("配置文件无法解密或已损坏；请重新填写配置。", ex);
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static void Save<T>(string path, T value)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        var plain = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
        byte[] protectedBytes;
        try { protectedBytes = Dpapi.Protect(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }

        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, protectedBytes);
            if (File.Exists(path)) File.Replace(temp, path, null, ignoreMetadataErrors: true);
            else File.Move(temp, path);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

/// <summary>Windows DPAPI (CurrentUser) wrapper. Only ciphertext touches disk.</summary>
public static class Dpapi
{
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ClipBridge/1/dpapi");

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn, string? szDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn, IntPtr ppszDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[] Protect(byte[] plain)
    {
        if (plain is null) throw new ArgumentNullException(nameof(plain));
        return Transform(plain, protect: true);
    }

    public static byte[] Unprotect(byte[] protectedBytes)
    {
        if (protectedBytes is null) throw new ArgumentNullException(nameof(protectedBytes));
        if (protectedBytes.Length == 0 || protectedBytes.Length > 4 * 1024 * 1024)
            throw new CryptographicException("protected blob size is invalid");
        return Transform(protectedBytes, protect: false);
    }

    private static byte[] Transform(byte[] input, bool protect)
    {
        var inBlob = new DataBlob { cbData = input.Length, pbData = Marshal.AllocHGlobal(input.Length) };
        var entropyBlob = new DataBlob { cbData = Entropy.Length, pbData = Marshal.AllocHGlobal(Entropy.Length) };
        DataBlob outBlob = default;
        try
        {
            Marshal.Copy(input, 0, inBlob.pbData, input.Length);
            Marshal.Copy(Entropy, 0, entropyBlob.pbData, Entropy.Length);
            var ok = protect
                ? CryptProtectData(ref inBlob, "ClipBridge", ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            var output = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, output, 0, outBlob.cbData);
            return output;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (entropyBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }
}

public static class AppPaths
{
    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipBridge");
    public static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipBridge");
    public static string ConfigPath => Path.Combine(ConfigDirectory, "config.bin");
    public static string StatePath => Path.Combine(DataDirectory, "state.bin");
    public static string LogDirectory => Path.Combine(DataDirectory, "logs");
}

public interface ILog
{
    void Info(string code, string details = "");
    void Warn(string code, string details = "");
    void Error(string code, string details = "");
}

public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();
    public void Info(string code, string details = "") { }
    public void Warn(string code, string details = "") { }
    public void Error(string code, string details = "") { }
}

public sealed class FileLogger : ILog
{
    private const long MaxBytes = 1024 * 1024;
    private const int KeepFiles = 3;
    private readonly string _directory;
    private readonly object _gate = new();

    public FileLogger(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(_directory);
    }

    public void Info(string code, string details = "") => Write("INFO", code, details);
    public void Warn(string code, string details = "") => Write("WARN", code, details);
    public void Error(string code, string details = "") => Write("ERROR", code, details);

    private void Write(string level, string code, string details)
    {
        var line = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ") + " " + level + " " + code +
                   (string.IsNullOrEmpty(details) ? string.Empty : " " + details) + Environment.NewLine;
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(_directory);
                var current = Path.Combine(_directory, "clipbridge.log");
                var info = new FileInfo(current);
                if (info.Exists && info.Length + Encoding.UTF8.GetByteCount(line) > MaxBytes) Rotate(current);
                File.AppendAllText(current, line, new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void Rotate(string current)
    {
        for (var i = KeepFiles - 1; i >= 1; i--)
        {
            var from = i == 1 ? current : current + "." + (i - 1);
            var to = current + "." + i;
            if (File.Exists(to)) File.Delete(to);
            if (File.Exists(from)) File.Move(from, to);
        }
    }
}