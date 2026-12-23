using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ClipBridge.Pairing;

public enum PairFailure
{
    None = 0,
    Unauthorized = 1,
    Gone = 2,
}

public sealed record PairResult(bool Ok, int StatusCode, string? AccessToken, PairFailure Failure, string? DeviceId);

public sealed class PairingSession
{
    public const string ServerName = "ClipBridge 电脑";
    private readonly object _gate = new();

    public string ServerId { get; }
    public string DeviceId { get; }
    public string PairingId { get; }
    public string Secret { get; }
    public string AccessToken { get; }
    public long ExpiresAtUnix { get; }
    public bool Paired { get; private set; }

    public PairingSession(TimeSpan? lifetime = null)
    {
        ServerId = Guid.NewGuid().ToString("D");
        DeviceId = Guid.NewGuid().ToString("D");
        PairingId = Guid.NewGuid().ToString("D");
        Secret = RandomToken(32);
        AccessToken = RandomToken(32);
        ExpiresAtUnix = DateTimeOffset.UtcNow.Add(lifetime ?? TimeSpan.FromHours(1)).ToUnixTimeSeconds();
    }

    public static string RandomToken(int bytes)
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public string BuildPayloadJson(string host, int port, string certificateSha256)
    {
        if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("host required", nameof(host));
        if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        var payload = new Dictionary<string, object>
        {
            ["v"] = 2,
            ["server_id"] = ServerId,
            ["name"] = ServerName,
            ["endpoints"] = new[] { $"https://{host}:{port}" },
            ["certificate_sha256"] = certificateSha256,
            ["pairing_id"] = PairingId,
            ["secret"] = Secret,
            ["expires_at"] = ExpiresAtUnix,
        };
        return JsonSerializer.Serialize(payload);
    }

    public string BuildQrText(string host, int port, string certificateSha256)
    {
        var json = BuildPayloadJson(host, port, certificateSha256);
        return "cyime://pair?v=2&data=" + Base64Url(Encoding.UTF8.GetBytes(json));
    }

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
            case 1: throw new FormatException("invalid base64url");
        }
        return Convert.FromBase64String(s);
    }

    public PairResult TryPair(int protocolVersion, string? pairingId, string? secret)
    {
        lock (_gate)
        {
            if (Paired) return new PairResult(false, 410, null, PairFailure.Gone, null);
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > ExpiresAtUnix)
                return new PairResult(false, 401, null, PairFailure.Unauthorized, null);
            if (protocolVersion != 2 || !FixedEquals(pairingId, PairingId) || !FixedEquals(secret, Secret))
                return new PairResult(false, 401, null, PairFailure.Unauthorized, null);
            Paired = true;
            return new PairResult(true, 201, AccessToken, PairFailure.None, DeviceId);
        }
    }

    public bool IsAuthorized(string? authorizationHeader)
    {
        lock (_gate)
        {
            if (!Paired || string.IsNullOrEmpty(authorizationHeader)) return false;
            const string prefix = "Bearer ";
            if (!authorizationHeader.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var supplied = authorizationHeader.Substring(prefix.Length);
            return FixedEquals(supplied, AccessToken);
        }
    }

    public static bool FixedEquals(string? a, string? b)
    {
        if (a is null || b is null) return false;
        var ab = Encoding.UTF8.GetBytes(a);
        var bb = Encoding.UTF8.GetBytes(b);
        if (ab.Length != bb.Length) return false;
        return CryptographicOperations.FixedTimeEquals(ab, bb);
    }
}