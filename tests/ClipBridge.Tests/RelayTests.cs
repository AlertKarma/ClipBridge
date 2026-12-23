using System.Security.Cryptography;
using System.Text;
using ClipBridge.Core;

namespace ClipBridge.Tests;

public static class RelayTests
{
    private const string WindowsGroup = "6f1c1a52-3b7e-4c51-9d0a-2f5e8b9c0d11";
    private const string WindowsDevice = "0b6d9a1e-55c4-4e0f-8a2b-7c3d1e9f4a20";
    private const string WindowsFileHex =
        "43595231D20219B70DBAC086E10A077BC6329528492D7F6B57C568323773CA56718EF7F6D3D6F27733C5B000905F83A63D07709EDF56C48294ED34A9AEED942945CAA9CAD8E05B7F0E693A3B7F6F5CD0836EEA98F7B62E64635EF13238D0F86582107EBCBABF4AB9B65A1FC7657F8E9DDABDF8710B20CC52494F22AA238F5564A2E5FB95CF95CA8D40136002B0132F43815DB86C99B705872F1DD15CB5C97AEEC5C73FA719E3C7AC73F20CEFC22AE665CB387A2C331A2CDDE14B96F36F7EC1B43BEB36EF881CA94E98738425666B762548997A8CAD7E2CEAFB52DCB379760B9EDDA0FFAF9D00DF74DC29FBE6409D82E5E2DD35E6";

    public static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        yield return ("relay: decrypt CyIME Windows compatibility vector", () => { DecryptWindowsVector(); return Task.CompletedTask; });
        yield return ("relay: envelope roundtrip and tamper rejection", () => { EnvelopeRoundtrip(); return Task.CompletedTask; });
        yield return ("relay: 64 KiB boundaries and unicode", () => { Boundaries(); return Task.CompletedTask; });
        yield return ("relay: sync code roundtrip and validation", () => { SyncCode(); return Task.CompletedTask; });
        yield return ("relay: PROPFIND parser matches CyIME cases", () => { PropfindParser(); return Task.CompletedTask; });
    }

    private static byte[] Hex(string value) =>
        Enumerable.Range(0, value.Length / 2).Select(i => Convert.ToByte(value.Substring(i * 2, 2), 16)).ToArray();

    private static byte[] Key() => Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    private static void DecryptWindowsVector()
    {
        var item = RelayEnvelope.Open(Key(), WindowsGroup, WindowsDevice, Hex(WindowsFileHex));
        Check.True(item is not null, "Windows vector must decrypt");
        Check.Equal("电脑复制的 😀", item!.Text, "vector text");
        Check.Equal(1700000000000L, item.Stamp, "vector stamp");
        Check.Equal("DESKTOP", item.Source, "vector source");
        Check.Equal(WindowsDevice, item.OriginDeviceId, "vector origin");
    }

    private static void EnvelopeRoundtrip()
    {
        var key = Key();
        var group = Guid.NewGuid().ToString("D").ToLowerInvariant();
        var device = Guid.NewGuid().ToString("D").ToLowerInvariant();
        var item = RelayItem.FromText("跨网络同步 😀\n第二行", 1000, "电脑");
        var file = RelayEnvelope.Seal(key, group, device, item);
        Check.Equal((byte)'C', file[0], "magic");
        Check.Equal("CYR1", Encoding.ASCII.GetString(file, 0, 4), "magic text");
        Check.False(Encoding.UTF8.GetString(file).Contains("跨网络"), "ciphertext must not contain plaintext");

        var opened = RelayEnvelope.Open(key, group, device, file);
        Check.True(opened is not null && opened.Text == item.Text && opened.Stamp == item.Stamp, "roundtrip");
        Check.Null(RelayEnvelope.Open(RandomNumberGenerator.GetBytes(32), group, device, file), "wrong key");
        Check.Null(RelayEnvelope.Open(key, Guid.NewGuid().ToString("D"), device, file), "wrong group");
        Check.Null(RelayEnvelope.Open(key, group, Guid.NewGuid().ToString("D"), file), "wrong device");
        var changed = file.ToArray();
        changed[changed.Length - 20] ^= 1;
        Check.Null(RelayEnvelope.Open(key, group, device, changed), "tampered ciphertext");
        Check.Null(RelayEnvelope.Open(key, group, device, file.Take(20).ToArray()), "truncated");
        Check.Null(RelayEnvelope.Open(key, group, device, null), "null");
        var second = RelayEnvelope.Seal(key, group, device, item);
        Check.False(file.Skip(4).Take(12).SequenceEqual(second.Skip(4).Take(12)), "each nonce must differ");
    }

    private static void Boundaries()
    {
        var ascii64 = new string('a', 65536);
        Check.True(RelayItem.FromText(ascii64, 1, "x").IsValid, "65536 ASCII bytes valid");
        Check.False(RelayItem.FromText(new string('a', 65537), 1, "x").IsValid, "65537 ASCII bytes invalid");

        var chineseValid = new string('字', 21845); // 65535 bytes
        Check.True(RelayItem.FromText(chineseValid, 1, "x").IsValid, "65535-byte Chinese valid");
        var chineseTooBig = new string('字', 21846); // 65538 bytes
        Check.False(RelayItem.FromText(chineseTooBig, 1, "x").IsValid, "65538-byte Chinese invalid");
        Check.True(RelayItem.FromText(string.Concat(Enumerable.Repeat("😀", 16384)), 1, "x").IsValid, "65536-byte emoji valid");

        Check.False(TextRules.Check("   \t\r\n\u3000").Ok, "whitespace rejected");
        Check.False(TextRules.Check("a\0b").Ok, "NUL rejected");
        Check.False(TextRules.Check(new string('a', 65537)).Ok, "TextRules oversize");
        Check.True(TextRules.Check("  a b  ").Ok, "leading/trailing spaces in nonblank text kept");
        Check.Equal(7, TextRules.Check("  a b  ").ByteCount, "length includes surrounding spaces");

        var nulItem = RelayItem.FromText(new string('\0', 65536), 1, "x");
        Check.True(nulItem.IsValid, "protocol vector permits NUL in envelope");
        Check.False(nulItem.IsSafeForClipboard, "NUL item must never reach clipboard");
    }

    private static void SyncCode()
    {
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var group = "6f1c1a52-3b7e-4c51-9d0a-2f5e8b9c0d11";
        var url = "https://dav.example.test/dav/我的 文件夹/";
        var code = new RelayCode(group, key, url);
        var text = code.ToString();
        Check.True(text.StartsWith("cyime://relay?v=1&g=" + group + "&k=", StringComparison.Ordinal), "code prefix");
        var keyPart = text.Split("&k=")[1].Split("&u=")[0];
        Check.False(keyPart.Contains('='), "base64url must not contain padding");
        var parsed = RelayCode.Parse(text);
        Check.Equal(group, parsed.GroupId, "group");
        Check.Equal(url, parsed.Url, "url");
        Check.True(key.SequenceEqual(parsed.Key), "key");

        var windowsFormat = "cyime://relay?v=1&g=" + group + "&k=AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8&u=https%3A%2F%2Fdav.example.test%2Fdav%2F";
        var parsed2 = RelayCode.Parse(windowsFormat);
        Check.True(Key().SequenceEqual(parsed2.Key), "fixed windows vector key");
        Check.Equal("https://dav.example.test/dav/", parsed2.Url, "fixed windows vector url");

        foreach (var bad in new[]
                 {
                     "https://example.com", "cyime://pair?v=2", text.Replace("v=1", "v=2"),
                     text.Replace("&k=", "&k=AA"), text.Replace("g=" + group, "g=nope"), "",
                 })
        {
            Check.Throws<ArgumentException>(() => RelayCode.Parse(bad), "bad code rejected: " + bad);
        }
    }

    private static void PropfindParser()
    {
        var group = "6f1c1a52-3b7e-4c51-9d0a-2f5e8b9c0d11";
        var pc = "0b6d9a1e-55c4-4e0f-8a2b-7c3d1e9f4a20";
        var phone = "1b6d9a1e-55c4-4e0f-8a2b-7c3d1e9f4a20";
        var xml = $@"<?xml version=""1.0"" encoding=""utf-8""?><D:multistatus xmlns:D=""DAV:"">
            <D:response><D:href>/dav/%E6%88%91/CyIME-Sync/{group}/clip/</D:href></D:response>
            <D:response><D:href>/dav/%E6%88%91/CyIME-Sync/{group}/clip/{pc}.cyr</D:href><D:propstat><D:prop>
              <D:getetag>""abc""</D:getetag><D:getcontentlength>120</D:getcontentlength></D:prop></D:propstat></D:response>
            <D:response><D:href>/dav/%E6%88%91/CyIME-Sync/{group}/clip/{phone}.cyr</D:href><D:propstat><D:prop>
              <D:getlastmodified>Wed, 26 Nov 2026 10:00:00 GMT</D:getlastmodified><D:getcontentlength>99</D:getcontentlength></D:prop></D:propstat></D:response>
            <D:response><D:href>/dav/%E6%88%91/CyIME-Sync/{group}/clip/notes.txt</D:href></D:response>
            </D:multistatus>";
        var list = WebDavRelayStore.ParseList(Encoding.UTF8.GetBytes(xml));
        Check.Equal(2, list.Count, "two .cyr files");
        Check.Equal(pc, list[0].DeviceId, "pc id");
        Check.Equal("\"abc\"", list[0].Version, "etag version");
        Check.Equal(phone, list[1].DeviceId, "phone id");
        Check.Equal("Wed, 26 Nov 2026 10:00:00 GMT/99", list[1].Version, "fallback version");
        Check.Equal(0, WebDavRelayStore.ParseList(Encoding.UTF8.GetBytes("<oops")).Count, "malformed XML");
        var xxe = "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><x>&e;</x>";
        Check.Equal(0, WebDavRelayStore.ParseList(Encoding.UTF8.GetBytes(xxe)).Count, "DTD rejected");
    }
}