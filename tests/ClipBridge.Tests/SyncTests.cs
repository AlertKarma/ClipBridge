using ClipBridge.Core;

namespace ClipBridge.Tests;

public static class SyncTests
{
    private const string Group = "6f1c1a52-3b7e-4c51-9d0a-2f5e8b9c0d11";
    private const string Phone = "11111111-1111-4111-8111-111111111111";
    private const string PcLow = "22222222-2222-4222-8222-222222222222";
    private const string PcHigh = "99999999-9999-4999-8999-999999999999";

    public static IEnumerable<(string Name, Func<Task> Run)> All()
    {
        yield return ("sync: startup baseline never uploads", StartupBaseline);
        yield return ("sync: phone -> PC apply and no repeat", PhoneToPc);
        yield return ("sync: PC -> phone upload is decryptable", PcToPhone);
        yield return ("sync: reject blank, NUL, invalid and oversize", Rejections);
        yield return ("sync: same text duplicate is idempotent", DuplicateSameText);
        yield return ("sync: pending upload survives failure and restart", PendingUploadRestart);
        yield return ("sync: pending remote survives restart and is not lost", PendingRemoteRestart);
        yield return ("sync: resume baseline supersedes stale pending remote", ResumeBaselineSupersedes);
        yield return ("sync: local copy during pull supersedes older remote", LocalCopyDuringPull);
        yield return ("sync: stale/corrupt remote never overrides", StaleAndCorrupt);
        yield return ("sync: multi-device converges to newest", MultiDeviceNewest);
        yield return ("sync: same-millisecond Windows tie is deterministic", MultiDeviceTie);
        yield return ("sync: already-held remote only advances cursor", AlreadyHeld);
    }

    private static RelayCode Code() => new(Group, Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(), "https://dav.example.test/dav/");

    private static SyncCore NewCore(MemoryRelayStore store, string device, SyncState state, RecordingLog? log = null) =>
        new(store, Code(), device, state, log ?? new RecordingLog());

    private static async Task StartupBaseline()
    {
        var store = new MemoryRelayStore();
        var core = NewCore(store, PcLow, new SyncState());
        core.ApplyStartupBaseline("旧剪贴板内容");
        Check.Null(core.State.PendingUpload, "startup baseline must not queue upload");
        Check.Equal(0, store.PutCount, "no put on startup");
        Check.Equal(0, store.GetCount, "no get yet");
        Check.True(await core.TryUploadPendingAsync(), "nothing pending");
        Check.Equal(0, store.PutCount, "still no put");

        // Pending upload from before a crash wins over the startup baseline.
        var state = new SyncState { PendingUpload = RelayItem.FromText("未发出的内容", 1234, "Windows") };
        var restarted = NewCore(store, PcLow, state);
        restarted.ApplyStartupBaseline("旧剪贴板内容");
        Check.True(restarted.HasPendingUpload, "pending upload preserved");
        Check.True(await restarted.TryUploadPendingAsync(), "pending upload resumes");
        Check.Equal(1, store.PutCount, "uploaded after restart");
    }

    private static async Task PhoneToPc()
    {
        var store = new MemoryRelayStore();
        store.PutSealed(Phone, RelayItem.FromText("手机复制的 😀", 2000, "手机"), Code());
        var core = NewCore(store, PcLow, new SyncState());
        core.ApplyStartupBaseline("旧剪贴板");
        var candidate = await core.PollCandidateAsync();
        Check.True(candidate is not null && candidate.Text == "手机复制的 😀", "candidate text");
        Check.Equal(2000L, candidate!.Stamp, "candidate stamp");
        core.CommitRemoteApplied(candidate);
        Check.Equal(2000L, core.State.SeenStamp, "seen advanced");
        Check.True(core.State.HeldReceived, "held marked received");
        Check.Null(await core.PollCandidateAsync(), "no repeat candidate");
        Check.Equal(1, store.GetCount, "unchanged etag not fetched again");
    }

    private static async Task PcToPhone()
    {
        var store = new MemoryRelayStore();
        var core = NewCore(store, PcLow, new SyncState());
        var decision = core.RecordLocalCopy("电脑复制的 😀", 3000);
        Check.Equal(LocalCopyResult.Accepted, decision.Result, "accepted");
        Check.True(await core.TryUploadPendingAsync(), "uploaded");
        Check.True(store.Files.ContainsKey(PcLow), "own file exists");
        var opened = RelayEnvelope.Open(Code().Key, Group, PcLow, store.Files[PcLow]);
        Check.True(opened is not null, "phone can decrypt");
        Check.Equal("电脑复制的 😀", opened!.Text, "text preserved");
        Check.Equal(3000L, opened.Stamp, "stamp preserved");
    }

    private static Task Rejections()
    {
        var store = new MemoryRelayStore();
        var core = NewCore(store, PcLow, new SyncState());
        Check.Equal(LocalCopyResult.Rejected, core.RecordLocalCopy("   \t\n", 100).Result, "blank");
        Check.Equal(LocalCopyResult.Rejected, core.RecordLocalCopy("a\0b", 100).Result, "NUL");
        Check.Equal(LocalCopyResult.Rejected, core.RecordLocalCopy(new string('a', 65537), 100).Result, "oversize");
        Check.Null(core.State.PendingUpload, "nothing queued");
        Check.Equal(0, store.PutCount, "nothing uploaded");
        Check.Equal(LocalCopyResult.Accepted, core.RecordLocalCopy(new string('a', 65536), 100).Result, "exact limit accepted");
        return Task.CompletedTask;
    }

    private static async Task DuplicateSameText()
    {
        var store = new MemoryRelayStore();
        var core = NewCore(store, PcLow, new SyncState());
        Check.Equal(LocalCopyResult.Accepted, core.RecordLocalCopy("重复文本", 1000).Result, "first accepted");
        Check.True(await core.TryUploadPendingAsync(), "first uploaded");
        var puts = store.PutCount;
        Check.Equal(LocalCopyResult.Duplicate, core.RecordLocalCopy("重复文本", 1500).Result, "immediate duplicate is no-op");
        Check.Equal(puts, store.PutCount, "no new upload");
        Check.Equal(LocalCopyResult.Accepted, core.RecordLocalCopy("另一段", 2000).Result, "different text accepted");
        Check.True(await core.TryUploadPendingAsync(), "second uploaded");
        var third = core.RecordLocalCopy("重复文本", 2500);
        Check.Equal(LocalCopyResult.Accepted, third.Result, "copy back is new event");
        Check.True(third.Item!.Stamp > 2000, "stamp increases");
    }

    private static async Task PendingUploadRestart()
    {
        var store = new MemoryRelayStore { FailPut = true };
        var state = new SyncState();
        var core = NewCore(store, PcLow, state);
        var decision = core.RecordLocalCopy("等待上传", 1000);
        Check.Equal(LocalCopyResult.Accepted, decision.Result, "accepted");
        Check.False(await core.TryUploadPendingAsync(), "upload fails");
        Check.True(core.HasPendingUpload, "pending persists");

        // A newer remote must not overwrite an unsent local copy.
        store.PutSealed(Phone, RelayItem.FromText("远端较新内容", 5000, "手机"), Code());
        Check.Null(await core.PollCandidateAsync(), "no pull while local pending upload");

        store.FailPut = false;
        var restarted = NewCore(store, PcLow, state);
        Check.True(await restarted.TryUploadPendingAsync(), "retry succeeds");
        Check.False(restarted.HasPendingUpload, "pending cleared");
        Check.True(store.Files.ContainsKey(PcLow), "file uploaded after retry");
    }

    private static async Task PendingRemoteRestart()
    {
        var store = new MemoryRelayStore();
        store.PutSealed(Phone, RelayItem.FromText("等待写入剪贴板", 4000, "手机"), Code());
        var state = new SyncState { HeldHash = RelayItem.FromText("旧剪贴板", 1).Hash };
        var core = NewCore(store, PcLow, state);
        core.ApplyStartupBaseline("旧剪贴板");
        var candidate = await core.PollCandidateAsync();
        Check.True(candidate is not null && core.PendingRemote is not null, "pending remote stored");
        var gets = store.GetCount;

        var restarted = NewCore(store, PcLow, state);
        restarted.ApplyStartupBaseline("旧剪贴板");
        var again = await restarted.PollCandidateAsync();
        Check.True(again is not null && again.Stamp == 4000, "pending remote survives restart");
        Check.Equal(gets, store.GetCount, "no network fetch while pending");
        restarted.CommitRemoteApplied(again!);
        Check.Null(restarted.PendingRemote, "cleared after apply");
        Check.Equal(4000L, restarted.State.SeenStamp, "seen committed");
    }

    private static async Task ResumeBaselineSupersedes()
    {
        var store = new MemoryRelayStore();
        store.PutSealed(Phone, RelayItem.FromText("暂停期间收到的旧远端", 4000, "手机"), Code());
        var state = new SyncState { HeldHash = RelayItem.FromText("旧剪贴板", 1).Hash };
        var core = NewCore(store, PcLow, state);
        core.ApplyStartupBaseline("旧剪贴板");
        var candidate = await core.PollCandidateAsync();
        Check.True(candidate is not null && core.PendingRemote is not null, "pending remote stored");
        core.ApplyStartupBaseline("暂停期间电脑新复制", localBaselineIsNewer: true);
        Check.Null(core.PendingRemote, "stale candidate dropped on resume");
        Check.Equal(4000L, core.State.SeenStamp, "cursor advanced past dropped candidate");
        Check.Null(await core.PollCandidateAsync(), "no overwrite after resume");
        Check.Null(core.State.PendingUpload, "resume baseline is never uploaded");
    }

    private static async Task LocalCopyDuringPull()
    {
        var store = new MemoryRelayStore();
        store.PutSealed(Phone, RelayItem.FromText("远处较旧", 5000, "手机"), Code());
        var state = new SyncState();
        var core = NewCore(store, PcLow, state);
        var candidate = await core.PollCandidateAsync();
        Check.True(candidate is not null, "candidate fetched");
        var local = core.RecordLocalCopy("拉取期间本机复制", 6000);
        Check.Equal(LocalCopyResult.Accepted, local.Result, "local accepted");
        Check.True(local.Item!.Stamp > candidate!.Stamp, "local stamp newer than pending remote");
        Check.Null(core.PendingRemote, "older remote discarded");
        Check.True(await core.TryUploadPendingAsync(), "local uploaded");

        var other = NewCore(store, Phone, new SyncState());
        var got = await other.PollCandidateAsync();
        Check.True(got is not null && got.Text == "拉取期间本机复制", "other device sees local copy");
    }

    private static async Task StaleAndCorrupt()
    {
        var store = new MemoryRelayStore();
        var core = NewCore(store, PcLow, new SyncState());
        core.RecordLocalCopy("新内容", 7000);
        await core.TryUploadPendingAsync();
        store.PutSealed(Phone, RelayItem.FromText("旧内容", 6500, "手机"), Code());
        Check.Null(await core.PollCandidateAsync(), "stale remote ignored");

        store.ReturnCorruptOnGet = true;
        store.PutSealed(Phone, RelayItem.FromText("被篡改", 9000, "手机"), Code());
        Check.Null(await core.PollCandidateAsync(), "tampered remote ignored");
        Check.Equal(7000L, core.State.SeenStamp, "seen unchanged");
        Check.Null(core.State.PendingRemote, "nothing pending");
    }

    private static async Task MultiDeviceNewest()
    {
        var store = new MemoryRelayStore();
        var a = NewCore(store, PcLow, new SyncState());
        var b = NewCore(store, PcHigh, new SyncState());
        a.RecordLocalCopy("A 先复制", 1000);
        await a.TryUploadPendingAsync();
        b.RecordLocalCopy("B 后复制", 2000);
        await b.TryUploadPendingAsync();

        var aSees = await a.PollCandidateAsync();
        Check.True(aSees is not null && aSees.Text == "B 后复制", "A sees newer B");
        a.CommitRemoteApplied(aSees!);
        Check.Null(await b.PollCandidateAsync(), "B does not take older A");
        Check.Equal(RelayItem.FromText("B 后复制", 1).Hash, a.State.HeldHash, "A hash is B");
        Check.Equal(RelayItem.FromText("B 后复制", 1).Hash, b.State.HeldHash, "B still holds B");
    }

    private static async Task MultiDeviceTie()
    {
        var store = new MemoryRelayStore();
        var a = NewCore(store, PcLow, new SyncState());
        var b = NewCore(store, PcHigh, new SyncState());
        a.RecordLocalCopy("低设备号", 3000);
        b.RecordLocalCopy("高设备号", 3000);
        await a.TryUploadPendingAsync();
        await b.TryUploadPendingAsync();

        var aSees = await a.PollCandidateAsync();
        Check.True(aSees is not null && aSees.Text == "高设备号", "lower id takes higher id");
        a.CommitRemoteApplied(aSees!);
        Check.Null(await b.PollCandidateAsync(), "higher id keeps its own");
        Check.Equal(RelayItem.FromText("高设备号", 1).Hash, a.State.HeldHash, "A converged");
        Check.Equal(RelayItem.FromText("高设备号", 1).Hash, b.State.HeldHash, "B unchanged");
    }

    private static async Task AlreadyHeld()
    {
        var store = new MemoryRelayStore();
        var state = new SyncState { HeldHash = RelayItem.FromText("同一段", 1).Hash, HeldStamp = 1000 };
        store.PutSealed(Phone, RelayItem.FromText("同一段", 2000, "手机"), Code());
        var core = NewCore(store, PcLow, state);
        var candidate = await core.PollCandidateAsync();
        Check.Null(candidate, "same text needs no clipboard write");
        Check.Equal(2000L, core.State.SeenStamp, "seen still advances");
        Check.True(core.State.HeldReceived, "held marked received");
    }
}