using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipBridge.Core;

/// <summary>
/// One clipboard-relay-v1 item. Must remain byte-for-byte compatible with CyIME's RelayItem.kt.
/// </summary>
public sealed class RelayItem
{
    public const int MaxTextBytes = 64 * 1024;
    public const int MaxFileBytes = 512 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = null,
        WriteIndented = false,
    };

    [JsonPropertyName("v")] public int Version { get; set; } = 1;
    [JsonPropertyName("stamp")] public long Stamp { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "text";
    [JsonPropertyName("text")] public string Text { get; set; } = string.Empty;
    [JsonPropertyName("hash")] public string Hash { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }

    /// <summary>Origin file name (not part of the wire JSON); used only for deterministic tie-breaks.</summary>
    [JsonIgnore] public string? OriginDeviceId { get; set; }

    [JsonIgnore]
    public bool IsValid
    {
        get
        {
            if (Version != 1 || Stamp <= 0 || Type != "text" || Text is null) return false;
            if (Size < 0 || Size > MaxTextBytes) return false;
            byte[] bytes;
            try { bytes = StrictUtf8.GetBytes(Text); }
            catch (EncoderFallbackException) { return false; }
            return bytes.LongLength == Size &&
                   string.Equals(Hash, Sha256Hex(bytes), StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Additional guard before writing a remote item to the Windows clipboard.</summary>
    [JsonIgnore]
    public bool IsSafeForClipboard =>
        IsValid && !string.IsNullOrWhiteSpace(Text) && Text.IndexOf('\0') < 0;

    public static RelayItem FromText(string text, long stamp, string? source = "Windows")
    {
        var bytes = StrictUtf8.GetBytes(text);
        return new RelayItem
        {
            Version = 1,
            Stamp = stamp,
            Type = "text",
            Text = text,
            Hash = Sha256Hex(bytes),
            Size = bytes.LongLength,
            Source = source,
        };
    }

    public byte[] ToJsonBytes() => JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);

    public static RelayItem? FromJsonBytes(byte[] bytes)
    {
        try
        {
            return JsonSerializer.Deserialize<RelayItem>(bytes, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    public static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static bool TryGetStrictUtf8Bytes(string text, out byte[] bytes)
    {
        try
        {
            bytes = StrictUtf8.GetBytes(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            bytes = Array.Empty<byte>();
            return false;
        }
    }
}

/// <summary>
/// The .cyr envelope: ASCII "CYR1" | 12-byte nonce | AES-256-GCM ciphertext | 16-byte tag.
/// AAD is "CYR1\n&lt;groupId&gt;\n&lt;deviceId&gt;".
/// </summary>
public static class RelayEnvelope
{
    public const int KeySize = 32;
    public const int NonceSize = 12;
    public const int TagSize = 16;
    public const int MagicSize = 4;
    public const int MaxFileBytes = RelayItem.MaxFileBytes;
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("CYR1");
    private static readonly byte[] Empty = Array.Empty<byte>();

    public static byte[] Seal(byte[] key, string groupId, string deviceId, RelayItem item)
    {
        if (key is null || key.Length != KeySize) throw new ArgumentException("key must be 32 bytes", nameof(key));
        if (!item.IsValid) throw new ArgumentException("relay item is invalid", nameof(item));
        var plain = item.ToJsonBytes();
        if (plain.Length > MaxFileBytes - MagicSize - NonceSize - TagSize)
            throw new ArgumentException("item too large for relay envelope", nameof(item));

        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plain, cipher, tag, AssociatedData(groupId, deviceId));
        }

        var output = new byte[MagicSize + NonceSize + cipher.Length + TagSize];
        Buffer.BlockCopy(Magic, 0, output, 0, MagicSize);
        Buffer.BlockCopy(nonce, 0, output, MagicSize, NonceSize);
        Buffer.BlockCopy(cipher, 0, output, MagicSize + NonceSize, cipher.Length);
        Buffer.BlockCopy(tag, 0, output, MagicSize + NonceSize + cipher.Length, TagSize);
        CryptographicOperations.ZeroMemory(plain);
        return output;
    }

    public static RelayItem? Open(byte[] key, string groupId, string deviceId, byte[]? file)
    {
        if (key is null || key.Length != KeySize) return null;
        if (file is null || file.Length < MagicSize + NonceSize + TagSize || file.Length > MaxFileBytes) return null;
        if (!file.AsSpan(0, MagicSize).SequenceEqual(Magic)) return null;

        var nonce = file.AsSpan(MagicSize, NonceSize);
        var cipherLength = file.Length - MagicSize - NonceSize - TagSize;
        var cipher = file.AsSpan(MagicSize + NonceSize, cipherLength);
        var tag = file.AsSpan(MagicSize + NonceSize + cipherLength, TagSize);
        var plain = new byte[cipherLength];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain, AssociatedData(groupId, deviceId));
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            return null;
        }

        try
        {
            var item = RelayItem.FromJsonBytes(plain);
            if (item is null || !item.IsValid) return null;
            item.OriginDeviceId = deviceId;
            return item;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static byte[] AssociatedData(string groupId, string deviceId) =>
        Encoding.UTF8.GetBytes($"CYR1\n{groupId}\n{deviceId}");
}

public sealed record RelayEntry(string DeviceId, string Version, long Length);

public interface IRelayStore
{
    Task EnsureFolderAsync(CancellationToken cancellationToken = default);
    Task PutAsync(string deviceId, byte[] file, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RelayEntry>> ListAsync(CancellationToken cancellationToken = default);
    Task<byte[]?> GetAsync(string deviceId, CancellationToken cancellationToken = default);
}

public sealed class RelayFailure : Exception
{
    public int Status { get; }

    public RelayFailure(string message, int status = 0, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}

/// <summary>
/// Matches CyIME RelaySync: only fetch changed remote files, ignore own file and older stamps.
/// The caller decides when to advance the persisted seen stamp (important for retry after clipboard failure).
/// </summary>
public sealed class RelaySyncClient
{
    private readonly IRelayStore _store;
    private readonly byte[] _key;
    private readonly string _groupId;
    private readonly string _deviceId;
    private readonly ILog _log;
    private readonly Dictionary<string, string> _versions = new(StringComparer.OrdinalIgnoreCase);
    private bool _folderReady;
    private long _uploaded;

    public RelaySyncClient(IRelayStore store, byte[] key, string groupId, string deviceId, ILog? log = null)
    {
        _store = store;
        _key = key ?? throw new ArgumentNullException(nameof(key));
        _groupId = groupId;
        _deviceId = deviceId;
        _log = log ?? NullLog.Instance;
    }

    public long Uploaded => _uploaded;

    public async Task<bool> UploadAsync(RelayItem item, long seenStamp, CancellationToken cancellationToken = default)
    {
        if (!item.IsValid || item.Stamp <= _uploaded || item.Stamp <= seenStamp) return false;
        if (!_folderReady)
        {
            await _store.EnsureFolderAsync(cancellationToken).ConfigureAwait(false);
            _folderReady = true;
        }
        var sealedBytes = RelayEnvelope.Seal(_key, _groupId, _deviceId, item);
        await _store.PutAsync(_deviceId, sealedBytes, cancellationToken).ConfigureAwait(false);
        _uploaded = item.Stamp;
        return true;
    }

    public async Task<RelayItem?> PollAsync(long seenStamp, CancellationToken cancellationToken = default)
    {
        RelayItem? newest = null;
        var entries = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var entry in entries)
        {
            if (string.Equals(entry.DeviceId, _deviceId, StringComparison.OrdinalIgnoreCase)) continue;
            if (entry.Length > RelayEnvelope.MaxFileBytes)
            {
                _log.Info("pull.remote_ignored", $"reason=oversize bytes={entry.Length}");
                continue;
            }
            if (_versions.TryGetValue(entry.DeviceId, out var known) && known == entry.Version) continue;

            var file = await _store.GetAsync(entry.DeviceId, cancellationToken).ConfigureAwait(false);
            _versions[entry.DeviceId] = entry.Version;
            if (file is null) continue;
            var item = RelayEnvelope.Open(_key, _groupId, entry.DeviceId, file);
            if (item is null || !item.IsValid)
            {
                _log.Warn("pull.remote_ignored", $"reason=invalid_or_tampered bytes={file.Length}");
                continue;
            }
            // Equal stamps are returned once so SyncCore can apply a deterministic tie-break.
            if (item.Stamp < seenStamp) continue;
            if (newest is null || item.Stamp > newest.Stamp ||
                (item.Stamp == newest.Stamp &&
                 string.Compare(item.OriginDeviceId, newest.OriginDeviceId, StringComparison.OrdinalIgnoreCase) > 0))
                newest = item;
        }
        return newest;
    }

    public void ResetVersionCache() => _versions.Clear();
}