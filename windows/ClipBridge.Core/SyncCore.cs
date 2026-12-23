namespace ClipBridge.Core;

public enum LocalCopyResult
{
    Rejected,
    Duplicate,
    Accepted,
}

public sealed record LocalCopyDecision(LocalCopyResult Result, string Reason, RelayItem? Item);

/// <summary>
/// Pure synchronization rules shared by the tray app and automated tests. It never touches the
/// Windows clipboard or disk; callers supply the encrypted persistence callback.
/// </summary>
public sealed class SyncCore
{
    private readonly IRelayStore _store;
    private readonly RelayCode _code;
    private readonly string _deviceId;
    private readonly ILog _log;
    private readonly Action<SyncState>? _onChanged;
    private RelaySyncClient _relay;

    public SyncState State { get; }

    /// <summary>HTTP status of the last network failure (0 = connect failure, 0 also after success).</summary>
    public int LastErrorStatus { get; private set; }

    public SyncCore(IRelayStore store, RelayCode code, string deviceId, SyncState state, ILog? log = null, Action<SyncState>? onChanged = null)
    {
        if (!Guid.TryParseExact(deviceId, "D", out var parsedDevice))
            throw new ArgumentException("deviceId must be a UUID", nameof(deviceId));
        _store = store;
        _code = code;
        _deviceId = parsedDevice.ToString("D").ToLowerInvariant();
        State = state;
        _log = log ?? NullLog.Instance;
        _onChanged = onChanged;
        _relay = new RelaySyncClient(store, code.Key, code.GroupId, _deviceId, _log);
    }

    public bool HasPendingUpload => State.PendingUpload is not null;

    public RelayItem? PendingRemote => State.PendingRemote;

    public void RebuildRelayClient()
    {
        _relay = new RelaySyncClient(_store, _code.Key, _code.GroupId, _deviceId, _log);
    }

    /// <summary>
    /// Called once at process startup. The clipboard text is only a baseline; it is never queued for upload.
    /// A pending upload survives a crash and takes priority over the baseline.
    /// </summary>
    public void ApplyStartupBaseline(string? clipboardText, bool localBaselineIsNewer = false)
    {
        if (State.PendingUpload is not null)
        {
            State.HeldHash = State.PendingUpload.Hash;
            State.HeldStamp = State.PendingUpload.Stamp;
            State.HeldReceived = false;
            Save();
            return;
        }

        var check = TextRules.Check(clipboardText);
        if (!check.Ok)
        {
            State.HeldHash = null;
            State.HeldStamp = 0;
            State.HeldReceived = false;
            Save();
            return;
        }

        // Keep previous ordering metadata when the clipboard is unchanged since last run.
        if (!string.Equals(State.HeldHash, check.Hash, StringComparison.OrdinalIgnoreCase))
        {
            // Clipboard changed while ClipBridge was not watching (paused or exited). Only when explicitly
        // resuming from pause do we know the local clipboard change happened after the stored
        // remote candidate, so discard that stale candidate; startup keeps recovery priority.
        if (localBaselineIsNewer && State.PendingRemote is not null)
            {
                State.SeenStamp = Math.Max(State.SeenStamp, State.PendingRemote.Stamp);
                State.PendingRemote = null;
            }
            State.HeldHash = check.Hash;
            State.HeldStamp = 0;
            State.HeldReceived = false;
        }
        Save();
    }

    public LocalCopyDecision RecordLocalCopy(string? text, long nowUnixMs)
    {
        var check = TextRules.Check(text);
        if (!check.Ok)
            return new LocalCopyDecision(LocalCopyResult.Rejected, TextRules.ReasonCode(check.Reason), null);

        var hash = check.Hash!;
        if (string.Equals(State.HeldHash, hash, StringComparison.OrdinalIgnoreCase))
            return new LocalCopyDecision(LocalCopyResult.Duplicate, "same_as_held", null);

        var stamp = Math.Max(nowUnixMs, Math.Max(State.SeenStamp, Math.Max(State.HeldStamp, 0)) + 1);
        if (State.PendingRemote is not null) stamp = Math.Max(stamp, State.PendingRemote.Stamp + 1);
        if (State.PendingUpload is not null) stamp = Math.Max(stamp, State.PendingUpload.Stamp + 1);

        var item = RelayItem.FromText(text!, stamp, "Windows");
        State.HeldHash = hash;
        State.HeldStamp = stamp;
        State.HeldReceived = false;
        State.PendingUpload = item;
        if (State.PendingRemote is not null && State.PendingRemote.Stamp <= stamp)
            State.PendingRemote = null;
        Save();
        _log.Info("clip.local", $"stamp={stamp} bytes={check.ByteCount}");
        return new LocalCopyDecision(LocalCopyResult.Accepted, "accepted", item);
    }

    /// <summary>Uploads the persisted pending item. Returns true when nothing remains pending.</summary>
    public async Task<bool> TryUploadPendingAsync(CancellationToken cancellationToken = default)
    {
        var item = State.PendingUpload;
        if (item is null) return true;
        try
        {
            var uploaded = await _relay.UploadAsync(item, State.SeenStamp, cancellationToken).ConfigureAwait(false);
            // uploaded == false means an equal/newer seen stamp already superseded this pending item.
            State.PendingUpload = null;
            State.SeenStamp = Math.Max(State.SeenStamp, item.Stamp);
            Save();
            LastErrorStatus = 0;
            _log.Info(uploaded ? "upload.ok" : "upload.superseded", $"stamp={item.Stamp} bytes={item.Size}");
            return true;
        }
        catch (RelayFailure ex)
        {
            LastErrorStatus = ex.Status;
            _log.Warn("upload.fail", $"http={ex.Status} stamp={item.Stamp}");
            return false;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException)
        {
            LastErrorStatus = 0;
            _log.Warn("upload.fail", $"http=0 stamp={item.Stamp}");
            return false;
        }
    }

    /// <summary>
    /// Finds a remote candidate newer than seen. Returns null when already current, while upload is pending,
    /// or no new item exists. A returned item is stored in PendingRemote until CommitRemoteApplied.
    /// </summary>
    public async Task<RelayItem?> PollCandidateAsync(CancellationToken cancellationToken = default)
    {
        if (State.PendingUpload is not null) return null;
        if (State.PendingRemote is not null) return State.PendingRemote;

        RelayItem? candidate;
        try
        {
            candidate = await _relay.PollAsync(State.SeenStamp, cancellationToken).ConfigureAwait(false);
        }
        catch (RelayFailure ex)
        {
            LastErrorStatus = ex.Status;
            _log.Warn("pull.fail", $"http={ex.Status}");
            throw;
        }

        LastErrorStatus = 0;
        if (candidate is null) return null;

        // Deterministic tie-break when another Windows device uploaded in the same millisecond as
    // our local copy. Any other equal-stamp remote event was already seen before a restart and
    // must not overwrite a new startup clipboard.
    if (candidate.Stamp == State.SeenStamp)
    {
        var winsTie = !State.HeldReceived && State.HeldStamp == candidate.Stamp &&
                      candidate.OriginDeviceId is not null &&
                      string.Compare(candidate.OriginDeviceId, _deviceId, StringComparison.OrdinalIgnoreCase) > 0;
        if (!winsTie)
        {
            _log.Info("pull.tie_seen", $"stamp={candidate.Stamp}");
            return null;
        }
    }

    if (string.Equals(candidate.Hash, State.HeldHash, StringComparison.OrdinalIgnoreCase))
        {
            State.SeenStamp = Math.Max(State.SeenStamp, candidate.Stamp);
            State.HeldStamp = Math.Max(State.HeldStamp, candidate.Stamp);
            State.HeldReceived = true;
            State.PendingRemote = null;
            Save();
            _log.Info("pull.same_text", $"stamp={candidate.Stamp} bytes={candidate.Size}");
            return null;
        }

        if (!candidate.IsSafeForClipboard)
        {
            State.SeenStamp = Math.Max(State.SeenStamp, candidate.Stamp);
            Save();
            _log.Warn("pull.unsafe_item", $"stamp={candidate.Stamp} bytes={candidate.Size}");
            return null;
        }

        State.PendingRemote = candidate;
        Save();
        _log.Info("pull.candidate", $"stamp={candidate.Stamp} bytes={candidate.Size}");
        return candidate;
    }

    public void CommitRemoteApplied(RelayItem item)
    {
        if (State.PendingRemote is null || State.PendingRemote.Stamp != item.Stamp ||
            !string.Equals(State.PendingRemote.Hash, item.Hash, StringComparison.OrdinalIgnoreCase))
            return;
        State.SeenStamp = Math.Max(State.SeenStamp, item.Stamp);
        State.HeldHash = item.Hash;
        State.HeldStamp = item.Stamp;
        State.HeldReceived = true;
        State.PendingRemote = null;
        Save();
        _log.Info("apply.ok", $"stamp={item.Stamp} bytes={item.Size}");
    }

    public void DefeatStalePendingRemote(RelayItem? newerLocal)
    {
        if (newerLocal is not null && State.PendingRemote is not null && State.PendingRemote.Stamp <= newerLocal.Stamp)
        {
            State.PendingRemote = null;
            Save();
        }
    }

    private void Save() => _onChanged?.Invoke(State);
}