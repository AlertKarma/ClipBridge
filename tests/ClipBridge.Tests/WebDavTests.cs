using System.Net;
using ClipBridge.Core;

namespace ClipBridge.Tests;

public static class WebDavTests
{
    private static readonly string Group = "6f1c1a52-3b7e-4c51-9d0a-2f5e8b9c0d11";

    public static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        yield return ("webdav: MKCOL/PUT/PROPFIND/GET roundtrip", Roundtrip);
        yield return ("webdav: HTTPS and credential URL rules", UrlRules);
        yield return ("webdav: auth failure and transient faults", Faults);
        yield return ("webdav: missing folder is empty", MissingFolder);
    }

    private static async Task Roundtrip()
    {
        var handler = new FakeWebDavHandler();
        var store = new WebDavRelayStore("https://dav.example.test/dav/", Group, "me", "pw", handler);
        var device = "0b6d9a1e-55c4-4e0f-8a2b-7c3d1e9f4a20";
        await store.EnsureFolderAsync();
        var payload = new byte[] { 1, 2, 3, 4 };
        await store.PutAsync(device, payload);
        var list = await store.ListAsync();
        Check.Equal(1, list.Count, "one file listed");
        Check.Equal(device, list[0].DeviceId, "device id");
        Check.Equal(4L, list[0].Length, "length");
        var fetched = await store.GetAsync(device);
        Check.True(fetched is not null && fetched.SequenceEqual(payload), "GET returns bytes");

        Check.Equal(3, handler.Requests.Count(r => r.StartsWith("MKCOL ")), "three MKCOL levels");
        Check.True(handler.Requests.Any(r => r.StartsWith("PUT /dav/CyIME-Sync/" + Group + "/clip/" + device + ".cyr")), "PUT path");
        Check.True(handler.Requests.Contains("PROPFIND /dav/CyIME-Sync/" + Group + "/clip/ depth=1"), "PROPFIND path and depth");
        Check.True(handler.Requests.Any(r => r.StartsWith("GET /dav/CyIME-Sync/" + Group + "/clip/" + device + ".cyr")), "GET path");
        Check.Equal(1, handler.PropfindCount, "one PROPFIND");
    }

    private static Task UrlRules()
    {
        Check.Throws<ArgumentException>(() =>
            new WebDavRelayStore("http://dav.example.test/dav/", Group, "me", "pw"), "plain http refused");
        var local = new WebDavRelayStore("http://127.0.0.1:8080/dav/", Group, "me", "pw", new FakeWebDavHandler());
        Check.True(local.FolderUrl.StartsWith("http://127.0.0.1:8080/dav/CyIME-Sync/" + Group + "/clip/", StringComparison.Ordinal), "localhost allowed");
        Check.Throws<ArgumentException>(() =>
            new WebDavRelayStore("https://user:pass@dav.example.test/dav/", Group, "me", "pw"), "userinfo refused");
        Check.Throws<ArgumentException>(() =>
            new WebDavRelayStore("https://dav.example.test/dav/", "bad-group", "me", "pw"), "bad group refused");
        return Task.CompletedTask;
    }

    private static async Task Faults()
    {
        var handler = new FakeWebDavHandler();
        var bad = new WebDavRelayStore("https://dav.example.test/dav/", Group, "me", "wrong", handler);
        await Check.ThrowsAsync<RelayFailure>(() => bad.ListAsync(), "auth failure");
        try { await bad.ListAsync(); }
        catch (RelayFailure ex) { Check.Equal(401, ex.Status, "401 status"); }

        var good = new WebDavRelayStore("https://dav.example.test/dav/", Group, "me", "pw", handler);
        await good.EnsureFolderAsync();
        handler.InjectStatus(HttpStatusCode.ServiceUnavailable);
        try { await good.ListAsync(); }
        catch (RelayFailure ex) { Check.Equal(503, ex.Status, "503 status"); }
        var list = await good.ListAsync();
        Check.Equal(0, list.Count, "recovers after transient 503");

        handler.InjectStatus(HttpStatusCode.Found);
        await Check.ThrowsAsync<RelayFailure>(() => good.ListAsync(), "redirect is not followed");
    }

    private static async Task MissingFolder()
    {
        var handler = new FakeWebDavHandler();
        var store = new WebDavRelayStore("https://dav.example.test/dav/", Group, "me", "pw", handler);
        var list = await store.ListAsync();
        Check.Equal(0, list.Count, "404 becomes empty list");
        var file = await store.GetAsync("0b6d9a1e-55c4-4e0f-8a2b-7c3d1e9f4a20");
        Check.Null(file, "404 GET becomes null");
    }
}