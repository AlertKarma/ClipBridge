using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipBridge.Pairing;

public sealed class PairingStatus
{
    [JsonPropertyName("state")] public string State { get; set; } = "starting";
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("pid")] public int Pid { get; set; }
    [JsonPropertyName("bind")] public string Bind { get; set; } = "loopback";
    [JsonPropertyName("error_code")] public string? ErrorCode { get; set; }
}

public static class PairingRuntime
{
    public const string StatusFileName = "status.json";
    public const string LogFileName = "pairing.log";
    public const string QrFileName = "pair-qr.png";
    public const string ArmFileName = "arm";
    public const string StopFileName = "stop";

    private static readonly string[] OwnedFiles =
    {
        StatusFileName, StatusFileName + ".tmp", LogFileName, QrFileName, ArmFileName, StopFileName,
    };

    public static string NewRuntimeDirectory()
    {
        var baseDir = Path.GetTempPath();
        for (var i = 0; i < 20; i++)
        {
            var path = Path.Combine(baseDir, "ClipBridge-Pair-" + Guid.NewGuid().ToString("N"));
            if (Directory.Exists(path)) continue;
            Directory.CreateDirectory(path);
            TryRestrictDirectory(path);
            return path;
        }
        throw new IOException("无法创建临时运行目录");
    }

    public static void WriteStatus(string runtimeDir, PairingStatus status)
    {
        Directory.CreateDirectory(runtimeDir);
        var path = Path.Combine(runtimeDir, StatusFileName);
        var tmp = path + ".tmp";
        var json = JsonSerializer.Serialize(status, new JsonSerializerOptions { WriteIndented = false });
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    public static PairingStatus? ReadStatus(string runtimeDir)
    {
        try
        {
            var path = Path.Combine(runtimeDir, StatusFileName);
            if (!File.Exists(path)) return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<PairingStatus>(stream);
        }
        catch
        {
            return null;
        }
    }

    public static void Cleanup(string runtimeDir)
    {
        if (string.IsNullOrWhiteSpace(runtimeDir)) return;
        try
        {
            if (!Directory.Exists(runtimeDir)) return;
            foreach (var name in OwnedFiles)
            {
                var path = Path.Combine(runtimeDir, name);
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
            try
            {
                if (Directory.Exists(runtimeDir) && !Directory.EnumerateFileSystemEntries(runtimeDir).Any())
                    Directory.Delete(runtimeDir, recursive: false);
            }
            catch { }
        }
        catch { }
    }

    private static void TryRestrictDirectory(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var info = new DirectoryInfo(path);
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(true, false);
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            if (user is not null)
            {
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    user,
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
            }
            info.SetAccessControl(security);
        }
        catch { }
    }
}