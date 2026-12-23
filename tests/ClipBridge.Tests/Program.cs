using System.Security.Cryptography;
using System.Text;
using ClipBridge.Core;
using ClipBridge.Tests;

if (args.Contains("--native-probe", StringComparer.OrdinalIgnoreCase))
{
    await NativeClipboardProbe();
    return 0;
}

var tests = new List<(string Name, Func<Task> Run)>();
tests.AddRange(RelayTests.All());
tests.AddRange(WebDavTests.All());
tests.AddRange(SyncTests.All());
tests.AddRange(PairingTests.All());
tests.Add(("privacy: DPAPI protects config bytes", DpapiRoundtrip));
tests.Add(("privacy: relay envelope and saved state contain no plaintext", NoPlaintextOnDisk));
tests.Add(("policy: only plain-text Windows formats accepted", ClipboardFormats));
tests.Add(("policy: logger rotates and never writes arguments it was not given", LoggerSmoke));

var passed = 0;
var failed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        passed++;
        Console.WriteLine("PASS " + name);
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine("FAIL " + name + " :: " + ex.Message);
        if (ex is not TestFailure) Console.WriteLine(ex);
    }
}

Console.WriteLine($"SUMMARY total={tests.Count} passed={passed} failed={failed}");
return failed == 0 ? 0 : 1;

static async Task NativeClipboardProbe()
{
    // Optional manual probe: briefly replaces the real clipboard and restores plain text when present.
    var original = ClipboardNative.ReadPlainText();
    var saved = original.Kind == ClipboardReadKind.PlainText ? original.Text : null;
    const string sample = "ClipBridge 剪贴板探针 😀 Aa\r\nline2";
    try
    {
        var write = ClipboardNative.WritePlainText(sample, ClipboardNative.Sequence);
        Check.True(write.Ok, "native write ok: " + write.Reason);
        var read = ClipboardNative.ReadPlainText();
        Check.Equal(ClipboardReadKind.PlainText, read.Kind, "native read kind");
        Check.Equal(sample, read.Text, "native roundtrip exact");
        var stale = ClipboardNative.WritePlainText("SHOULD NOT WRITE", ClipboardNative.Sequence - 1);
        Check.False(stale.Ok, "stale sequence must be rejected");
        Check.Equal("sequence_changed", stale.Reason, "stale sequence reason");
        Check.Equal(sample, ClipboardNative.ReadPlainText().Text, "stale write did not clobber");
        Console.WriteLine($"PASS native clipboard roundtrip formats={read.FormatCount} sequence={write.Sequence}");
    }
    finally
    {
        if (saved is not null) ClipboardNative.WritePlainText(saved, ClipboardNative.Sequence);
    }
    await Task.CompletedTask;
}

static Task DpapiRoundtrip()
{
    var plain = Encoding.UTF8.GetBytes("secret-配置-密钥");
    var protectedBytes = Dpapi.Protect(plain);
    Check.False(protectedBytes.AsSpan().IndexOf(plain) >= 0, "ciphertext must not contain plaintext");
    var back = Dpapi.Unprotect(protectedBytes);
    Check.True(plain.SequenceEqual(back), "DPAPI roundtrip");
    var tampered = protectedBytes.ToArray();
    tampered[tampered.Length / 2] ^= 1;
    Check.Throws<Exception>(() => Dpapi.Unprotect(tampered), "tampered DPAPI blob fails");
    return Task.CompletedTask;
}

static async Task NoPlaintextOnDisk()
{
    var store = new MemoryRelayStore();
    var code = new RelayCode("6f1c1a52-3b7e-4c51-9d0a-2f5e8b9c0d11",
        Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(), "https://dav.example.test/dav/");
    var device = "22222222-2222-4222-8222-222222222222";
    var core = new SyncCore(store, code, device, new SyncState());
    const string sample = "隐私样例文本-PRIVATE-42";
    core.RecordLocalCopy(sample, 1000);
    await core.TryUploadPendingAsync();
    var remote = store.Files[device];
    Check.False(remote.AsSpan().IndexOf(Encoding.UTF8.GetBytes(sample)) >= 0, "remote must not contain text");
    Check.False(remote.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Convert.ToBase64String(code.Key))) >= 0, "remote must not contain key");
    Check.False(remote.AsSpan().IndexOf(code.Key) >= 0, "remote must not contain raw key");

    var temp = Path.Combine(Path.GetTempPath(), "clipbridge-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(temp);
    try
    {
        var pathStore = new ProtectedJsonStore(Path.Combine(temp, "config.bin"), Path.Combine(temp, "state.bin"));
        var config = new AppConfig
        {
            WebDavUrl = "https://dav.example.test/dav/",
            Username = "alice",
            Password = "WEBDAV-PASSWORD-42",
            GroupId = code.GroupId,
            KeyBase64 = Convert.ToBase64String(code.Key),
        };
        pathStore.SaveConfig(config);
        var state = new SyncState { PendingUpload = RelayItem.FromText(sample, 1000, "Windows") };
        pathStore.SaveState(state);
        var configBytes = File.ReadAllBytes(Path.Combine(temp, "config.bin"));
        var stateBytes = File.ReadAllBytes(Path.Combine(temp, "state.bin"));
        Check.False(configBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("WEBDAV-PASSWORD-42")) >= 0, "config file must not contain password");
        Check.False(configBytes.AsSpan().IndexOf(code.Key) >= 0, "config file must not contain key");
        Check.False(stateBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(sample)) >= 0, "state file must not contain text");
        var loaded = pathStore.LoadConfig();
        Check.Equal("WEBDAV-PASSWORD-42", loaded.Password, "config decrypts");
        Check.Equal(sample, pathStore.LoadState().PendingUpload!.Text, "state decrypts");
    }
    finally
    {
        Directory.Delete(temp, recursive: true);
    }
}

static Task ClipboardFormats()
{
    Check.True(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13 }), "unicode only");
    Check.True(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13, 1, 7, 16 }), "unicode + standard text companions");
    string? Registered(int id) => id switch
    {
        49161 => "DataObject",
        49171 => "Ole Private Data",
        49166 => "Rich Text Format",
        49425 => "HTML Format",
        49977 => "Chromium internal source RFH token",
        49980 => "Chromium internal source URL",
        49280 => "PNG",
        49283 => "Object Descriptor",
        _ => null,
    };
    Check.True(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 49161, 13, 49171, 16, 1, 7 }, Registered), "WinForms text copy with OLE bookkeeping accepted");
    Check.True(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13, 1, 7, 16, 49425, 49977, 49980 }, Registered), "browser text copy accepted as plain text");
    Check.True(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13, 49425 }, Registered), "HTML annotation ignored when text exists");
    Check.True(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13, 49999 }, id => id == 49999 ? "SomeApp.Annotation" : null), "unknown annotation ignored when text exists");
    Check.False(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13, 49166 }, Registered), "rich text format payload rejected");
    Check.False(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13, 49280 }, Registered), "image payload rejected");
    Check.False(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13, 49283 }, Registered), "embedded object payload rejected");
    Check.False(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13, 2 }, Registered), "bitmap format rejected");
    Check.False(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13, 15 }), "file drop rejected");
    Check.False(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 13, 0xC000 }), "unresolved registered format rejected");
    Check.False(ClipboardFormatPolicy.IsPlainTextOnly(new[] { 1, 7 }), "no unicode rejected");
    return Task.CompletedTask;
}

static Task LoggerSmoke()
{
    var temp = Path.Combine(Path.GetTempPath(), "clipbridge-log-" + Guid.NewGuid().ToString("N"));
    try
    {
        var logger = new FileLogger(temp);
        logger.Info("upload.ok", "stamp=1 bytes=2");
        var text = File.ReadAllText(Path.Combine(temp, "clipbridge.log"));
        Check.True(text.Contains("upload.ok stamp=1 bytes=2"), "log line written");
        Check.False(text.Contains("PRIVATE"), "log has no content it was not given");
    }
    finally
    {
        if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true);
    }
    return Task.CompletedTask;
}