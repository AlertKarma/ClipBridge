using System.Collections.Concurrent;
using System.Threading.Channels;
using ClipBridge.Core;
using Microsoft.Win32;

namespace ClipBridge;

public sealed class TrayApplicationContext : ApplicationContext
{
    private readonly ProtectedJsonStore _store;
    private readonly FileLogger _log;
    private readonly Control _invoker;
    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _pauseItem;
    private readonly ToolStripMenuItem _syncNowItem;
    private readonly System.Windows.Forms.Timer _clipboardTimer;
    private readonly System.Windows.Forms.Timer _firstRunTimer;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Channel<WorkerCommand> _commands = Channel.CreateUnbounded<WorkerCommand>();
    private readonly ConcurrentQueue<CaptureEvent> _captures = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _workerTask;
    private readonly object _stateGate = new();

    private AppConfig _config;
    private readonly SyncState _initialState;
    private SettingsForm? _settingsForm;
    private volatile string _statusText = "启动中";
    private volatile bool _statusError;
    private TrayIconState? _trayIconState;
    private uint _lastSequence;
    private string? _configLoadError;

    public event Action<string, bool>? StatusChanged;

    public string StatusText => _statusText;
    public bool StatusIsError => _statusError;
    public string? ConfigLoadError => _configLoadError;

    public bool IsConfigured => IsConfigComplete(_config);

    public bool IsShuttingDown => _cts.IsCancellationRequested;

    public void PostShowSettings()
    {
        try { _invoker.BeginInvoke(new Action(ShowSettings)); }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    public AppConfig ConfigSnapshot => CloneConfig(_config);

    public TrayApplicationContext(bool openSettings)
    {
        _store = new ProtectedJsonStore(AppPaths.ConfigPath, AppPaths.StatePath);
        _log = new FileLogger(AppPaths.LogDirectory);
        _invoker = new Control();
        _ = _invoker.Handle;

        try
        {
            _config = _store.LoadConfig();
        }
        catch (Exception ex)
        {
            _log.Error("config.load_fail", ex.GetType().Name);
            _config = new AppConfig();
            _configLoadError = ex.Message;
        }

        try
        {
            _initialState = _store.LoadState();
        }
        catch (Exception ex)
        {
            _log.Error("state.load_fail", ex.GetType().Name);
            _initialState = new SyncState();
        }

        _menu = new ContextMenuStrip();
        _statusItem = new ToolStripMenuItem("状态：启动中") { Enabled = false };
        _pauseItem = new ToolStripMenuItem("暂停同步");
        _syncNowItem = new ToolStripMenuItem("立即同步");
        var settingsItem = new ToolStripMenuItem("设置与配对...");
        var repairItem = new ToolStripMenuItem("重新配对手机…");
        var logsItem = new ToolStripMenuItem("打开日志文件夹");
        var exitItem = new ToolStripMenuItem("退出");
        _pauseItem.Click += (_, _) => TogglePause();
        _syncNowItem.Click += (_, _) => RequestSyncNow();
        settingsItem.Click += (_, _) => ShowSettings();
        repairItem.Click += (_, _) => ConfirmRepairPairing();
        logsItem.Click += (_, _) => OpenLogs();
        exitItem.Click += (_, _) => ExitApp();
        _menu.Items.AddRange(new ToolStripItem[]
        {
            _statusItem, new ToolStripSeparator(), _syncNowItem, _pauseItem,
            new ToolStripSeparator(), settingsItem, repairItem, logsItem, new ToolStripSeparator(), exitItem,
        });

        _tray = new NotifyIcon
        {
            Icon = TrayIcons.Get(TrayIconState.Unconfigured),
            Text = "ClipBridge",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => ShowSettings();

        _clipboardTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _clipboardTimer.Tick += (_, _) => PollClipboardOnUi();
        _clipboardTimer.Start();

        _workerTask = Task.Run(() => WorkerLoopAsync(_cts.Token));

        var baseline = CaptureBaselineOnUi();
        _lastSequence = baseline.Sequence;
        _config.Paused = _config.Paused || _configLoadError is not null;
        _commands.Writer.TryWrite(new WorkerCommand(CommandKind.Reconfigure, CloneConfig(_config), baseline.Text));
        SignalWorker();

        _firstRunTimer = new System.Windows.Forms.Timer { Interval = 350 };
        _firstRunTimer.Tick += (_, _) =>
        {
            _firstRunTimer.Stop();
            if (openSettings || !IsConfigured || _configLoadError is not null) ShowSettings();
        };
        _firstRunTimer.Start();
        _log.Info("app.start", $"configured={IsConfigured}");
        UpdateUi();
    }

    public void ShowSettings()
    {
        if (_settingsForm is not null && !_settingsForm.IsDisposed)
        {
            _settingsForm.Activate();
            return;
        }
        _settingsForm = new SettingsForm(this, ConfigSnapshot, _configLoadError);
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show();
    }

    public (bool ok, string message) SaveConfigFromForm(AppConfig config)
    {
        if (!IsConfigComplete(config))
            return (false, "请填写 HTTPS WebDAV 地址、用户名、应用密码，并导入 CyIME 同步码。");
        try
        {
            config.PollIntervalSeconds = Math.Clamp(config.PollIntervalSeconds, 2, 60);
            config.EnsureDeviceId();
            _store.SaveConfig(config);
            _config = CloneConfig(config);
            _configLoadError = null;
            var warning = string.Empty;
            try { SetStartup(config.StartWithWindows); }
            catch (Exception ex)
            {
                _log.Warn("startup.registry_fail", ex.GetType().Name);
                warning = "；但开机启动设置失败，请检查权限";
            }

            var baseline = CaptureBaselineOnUi();
            _lastSequence = baseline.Sequence;
            _commands.Writer.TryWrite(new WorkerCommand(CommandKind.Reconfigure, CloneConfig(_config), baseline.Text));
            SignalWorker();
            _log.Info("config.saved", $"paused={_config.Paused} poll={_config.PollIntervalSeconds}");
            PostStatus(_config.Paused ? "已暂停" : "配置已保存，正在连接", false);
            return (true, warning);
        }
        catch (Exception ex)
        {
            _log.Error("config.save_fail", ex.GetType().Name);
            return (false, "保存失败：" + ex.Message);
        }
    }

    public async Task<string?> TestConnectionAsync(AppConfig config)
    {
        if (!config.HasRelayKey) return "请先导入 CyIME 同步码。";
        if (string.IsNullOrWhiteSpace(config.WebDavUrl)) return "请填写 WebDAV 地址。";
        if (string.IsNullOrWhiteSpace(config.Username) || string.IsNullOrEmpty(config.Password))
            return "请填写 WebDAV 用户名和应用密码。";
        try
        {
            var code = new RelayCode(config.GroupId, config.GetRelayKey(), config.WebDavUrl);
            using var store = new WebDavRelayStore(config.WebDavUrl, code.GroupId, config.Username, config.Password);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await store.ListAsync(cts.Token).ConfigureAwait(false);
            return null;
        }
        catch (RelayFailure ex) { return ex.Message; }
        catch (ArgumentException ex) { return ex.Message; }
        catch (OperationCanceledException) { return "连接超时，请检查网络。"; }
        catch (Exception ex)
        {
            _log.Warn("test.fail", ex.GetType().Name);
            return "连接失败，请检查地址、账号和网络。";
        }
    }

    public void TogglePause()
    {
        if (!IsConfigured) return;
        var updated = CloneConfig(_config);
        updated.Paused = !updated.Paused;
        try { _store.SaveConfig(updated); }
        catch (Exception ex)
        {
            _log.Error("config.pause_fail", ex.GetType().Name);
            PostStatus("无法保存暂停状态", true);
            return;
        }
        _config = updated;
        var baseline = CaptureBaselineOnUi();
        _lastSequence = baseline.Sequence;
        _commands.Writer.TryWrite(new WorkerCommand(CommandKind.Reconfigure, CloneConfig(updated), baseline.Text, Resumed: !updated.Paused));
        SignalWorker();
        _log.Info(updated.Paused ? "sync.paused" : "sync.resumed");
        PostStatus(updated.Paused ? "已暂停" : "正在恢复同步", false);
    }

    public void RequestSyncNow()
    {
        if (!IsConfigured) return;
        _commands.Writer.TryWrite(new WorkerCommand(CommandKind.SyncNow));
        SignalWorker();
        _log.Info("sync.now");
    }

    private void ConfirmRepairPairing()
    {
        try
        {
            var answer = MessageBox.Show(
                "将生成新的配对二维码。\n手机需要重新扫码。\nWebDAV 配置不会改变。\n旧配对会被新配对替换。\n\n是否继续？",
                "重新配对手机",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2);
            if (answer == DialogResult.OK) LaunchPairPhoneScript();
        }
        catch (Exception ex)
        {
            _log.Warn("pair.confirm_fail", ex.GetType().Name);
        }
    }

    private void LaunchPairPhoneScript()
    {
        try
        {
            var baseDir = Path.GetDirectoryName(Application.ExecutablePath) ?? AppContext.BaseDirectory;
            var script = Path.Combine(baseDir, "Pair-Phone.cmd");
            if (!File.Exists(script))
            {
                _log.Warn("pair.launch_skip", "reason=missing");
                return;
            }
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = script,
                WorkingDirectory = baseDir,
                UseShellExecute = true,
            };
            System.Diagnostics.Process.Start(startInfo);
            _log.Info("pair.launch", "started=true");
        }
        catch (Exception ex)
        {
            _log.Warn("pair.launch_fail", ex.GetType().Name);
        }
    }

    private void OpenLogs()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = AppPaths.LogDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) { _log.Warn("logs.open_fail", ex.GetType().Name); }
    }

    private void ExitApp()
    {
        _log.Info("app.exit");
        Dispose();
        ExitThread();
    }

    private void PollClipboardOnUi()
    {
        if (!IsConfigured || _config.Paused || _configLoadError is not null) return;
        if (ClipboardNative.Sequence == _lastSequence) return;

        if (ClipboardNative.IsOwnProcessForeground())
        {
            _lastSequence = ClipboardNative.Sequence;
            _log.Info("clip.skip", "reason=own_window");
            return;
        }

        var read = ClipboardNative.ReadPlainText();
        if (read.Kind == ClipboardReadKind.Busy) return; // retry the same sequence next tick
        _lastSequence = read.Sequence;
        if (read.Kind != ClipboardReadKind.PlainText)
        {
            _log.Info("clip.skip", $"reason={read.Reason} formats={read.FormatCount} names={read.FormatSummary}");
            return;
        }
        if (read.Text is null)
        {
            _log.Info("clip.skip", $"reason={read.Reason}");
            return;
        }

        var check = TextRules.Check(read.Text);
        if (!check.Ok)
        {
            _log.Info("clip.skip", $"reason={TextRules.ReasonCode(check.Reason)} bytes={check.ByteCount}");
            return;
        }

        _captures.Enqueue(new CaptureEvent(read.Text, read.Sequence, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        SignalWorker();
    }

    private (string? Text, uint Sequence) CaptureBaselineOnUi()
    {
        var read = ClipboardNative.ReadPlainText();
        var text = read.Kind == ClipboardReadKind.PlainText ? read.Text : null;
        return (text, read.Sequence == 0 ? ClipboardNative.Sequence : read.Sequence);
    }

    private bool ApplyRemoteOnUi(RelayItem item, uint expectedSequence)
    {
        if (_config.Paused) return false;
        var result = ClipboardNative.WritePlainText(item.Text, expectedSequence);
        if (!result.Ok)
        {
            _log.Warn("apply.defer", $"stamp={item.Stamp} reason={result.Reason}");
            return false;
        }
        _lastSequence = result.Sequence;
        _log.Info("clipboard.write", $"stamp={item.Stamp}");
        return true;
    }

    private async Task WorkerLoopAsync(CancellationToken cancellationToken)
    {
        AppConfig? config = null;
        SyncState? state = null;
        SyncCore? core = null;
        WebDavRelayStore? store = null;
        long nextPollAt = Environment.TickCount64;
        var intervalMs = 5000L;
        var backoffSeconds = 5;
        string? lastFailure = null;
        var warnedMissingFolder = false;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                while (_commands.Reader.TryRead(out var command))
                {
                    if (command.Kind == CommandKind.Reconfigure && command.Config is not null)
                    {
                        var next = CloneConfig(command.Config);
                        var first = config is null;
                        var resetState = !first && (
                                         !string.Equals(config!.GroupId, next.GroupId, StringComparison.OrdinalIgnoreCase) ||
                                         config.KeyBase64 != next.KeyBase64 ||
                                         !string.Equals(config.DeviceId, next.DeviceId, StringComparison.OrdinalIgnoreCase));
                        core = null;
                        store?.Dispose();
                        store = null;
                        config = next;
                        if (first || resetState)
                        {
                            var loaded = state ?? _initialState;
                            state = loaded.GroupId.Length > 0 &&
                                    !string.Equals(loaded.GroupId, config.GroupId, StringComparison.OrdinalIgnoreCase)
                                ? new SyncState()
                                : loaded;
                        }
                        state ??= new SyncState();
                        state.GroupId = config.GroupId;
                        lastFailure = null;
                        backoffSeconds = 5;
                        warnedMissingFolder = false;
                        intervalMs = Math.Clamp(config.PollIntervalSeconds, 2, 60) * 1000L;
                        nextPollAt = Environment.TickCount64;

                        if (!IsConfigComplete(config))
                        {
                            PostStatus("未配置：请在设置中导入 CyIME 同步码", true);
                        }
                        else
                        {
                            try
                            {
                                var code = new RelayCode(config.GroupId, config.GetRelayKey(), config.WebDavUrl);
                                store = new WebDavRelayStore(config.WebDavUrl, code.GroupId, config.Username, config.Password);
                                core = new SyncCore(store, code, config.DeviceId, state, _log, PersistState);
                                core.ApplyStartupBaseline(command.BaselineText, command.Resumed);
                                PostStatus(config.Paused ? "已暂停" : "准备同步", false);
                            }
                            catch (Exception ex)
                            {
                                core = null;
                                store?.Dispose();
                                store = null;
                                _log.Error("config.invalid", ex.GetType().Name);
                                PostStatus("配置无效：" + ex.Message, true);
                            }
                        }
                        continue;
                    }

                    if (command.Kind == CommandKind.ApplyBaseline)
                    {
                        core?.ApplyStartupBaseline(command.BaselineText);
                        nextPollAt = Environment.TickCount64;
                        lastFailure = null;
                        backoffSeconds = 5;
                        continue;
                    }

                    if (command.Kind == CommandKind.SyncNow)
                    {
                        nextPollAt = Environment.TickCount64;
                        lastFailure = null;
                        backoffSeconds = 5;
                        SignalWorker();
                    }
                }

                if (config is null || core is null || config.Paused)
                {
                    while (_captures.TryDequeue(out _)) { }
                    await _wake.WaitAsync(500, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                while (_captures.TryDequeue(out var capture))
                {
                    var decision = core.RecordLocalCopy(capture.Text, capture.NowUnixMs);
                    if (decision.Result == LocalCopyResult.Accepted)
                    {
                        PostStatus("检测到本机复制，正在上传", false);
                        nextPollAt = Environment.TickCount64;
                    }
                    else if (decision.Result == LocalCopyResult.Rejected)
                    {
                        _log.Info("clip.skip", $"reason={decision.Reason} seq={capture.Sequence}");
                    }
                    else if (decision.Result == LocalCopyResult.Duplicate)
                    {
                        _log.Info("clip.skip", "reason=same_as_held");
                    }
                }

                if (core.HasPendingUpload)
                {
                    var uploaded = await core.TryUploadPendingAsync(cancellationToken).ConfigureAwait(false);
                    if (uploaded)
                    {
                        backoffSeconds = 5;
                        lastFailure = null;
                        PostStatus("已连接，等待新内容", false);
                        nextPollAt = Environment.TickCount64 + intervalMs;
                    }
                    else
                    {
                        var error = FailureMessage(core.LastErrorStatus);
                        if (lastFailure != error)
                        {
                            _log.Warn("sync.failure", $"stage=upload http={core.LastErrorStatus}");
                            lastFailure = error;
                        }
                        PostStatus(error, true);
                        var waitMs = Math.Max(1000, backoffSeconds * 1000L);
                        nextPollAt = Environment.TickCount64 + waitMs;
                        backoffSeconds = Math.Min(backoffSeconds * 2, 300);
                        await WaitSmallAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }

                if (!core.HasPendingUpload && Environment.TickCount64 >= nextPollAt)
                {
                    try
                    {
                        var snapshot = await OnUiAsync(() => ClipboardNative.Sequence).ConfigureAwait(false);
                        var candidate = await core.PollCandidateAsync(cancellationToken).ConfigureAwait(false);
                        if (candidate is not null)
                        {
                            if (config.Paused) continue;
                            var applied = await OnUiAsync(() => ApplyRemoteOnUi(candidate, snapshot)).ConfigureAwait(false);
                            if (applied)
                            {
                                core.CommitRemoteApplied(candidate);
                                backoffSeconds = 5;
                                lastFailure = null;
                                PostStatus("已收到新内容", false);
                                nextPollAt = Environment.TickCount64 + intervalMs;
                            }
                            else
                            {
                                PostStatus("远端有新内容，等待剪贴板可用", true);
                                nextPollAt = Environment.TickCount64 + 1500;
                            }
                        }
                        else
                        {
                            backoffSeconds = 5;
                            lastFailure = null;
                            if (store is not null && store.FolderMissing)
                            {
                                if (!warnedMissingFolder)
                                {
                                    _log.Info("pull.no_folder");
                                    warnedMissingFolder = true;
                                }
                                PostStatus("已连接；等待手机上传（网盘还没有同步组目录）", false);
                            }
                            else
                            {
                                warnedMissingFolder = false;
                                PostStatus("已连接，等待新内容", false);
                            }
                            nextPollAt = Environment.TickCount64 + intervalMs;
                        }
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (RelayFailure ex)
                    {
                        var error = FailureMessage(ex.Status);
                        if (lastFailure != error)
                        {
                            _log.Warn("sync.failure", $"stage=pull http={ex.Status}");
                            lastFailure = error;
                        }
                        PostStatus(error, true);
                        var waitMs = Math.Max(1000, backoffSeconds * 1000L);
                        nextPollAt = Environment.TickCount64 + waitMs;
                        backoffSeconds = Math.Min(backoffSeconds * 2, 300);
                    }
                    catch (Exception ex)
                    {
                        _log.Error("worker.error", ex.GetType().Name);
                        PostStatus("同步出错，稍后重试", true);
                        nextPollAt = Environment.TickCount64 + 5000;
                    }
                }

                var remaining = nextPollAt - Environment.TickCount64;
                if (remaining <= 0) remaining = 1;
                await _wake.WaitAsync((int)Math.Min(remaining, 30_000), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log.Error("worker.fatal", ex.GetType().Name);
            PostStatus("同步线程异常，请重启程序", true);
        }
        finally
        {
            store?.Dispose();
        }
    }

    private async Task WaitSmallAsync(CancellationToken cancellationToken)
    {
        try { await _wake.WaitAsync(1000, cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private void PersistState(SyncState state)
    {
        lock (_stateGate)
        {
            try { _store.SaveState(state); }
            catch (Exception ex)
            {
                _log.Error("state.save_fail", ex.GetType().Name);
                PostStatus("状态保存失败，请检查磁盘", true);
            }
        }
    }

    private static string FailureMessage(int status) => status switch
    {
        401 or 403 => "认证失败：请检查网盘账号或应用密码",
        0 => "离线：无法连接网盘，稍后重试",
        _ => "网盘服务异常（HTTP " + status + "），稍后重试",
    };

    private Task<T> OnUiAsync<T>(Func<T> action)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _invoker.BeginInvoke(new Action(() =>
            {
                try { tcs.TrySetResult(action()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            }));
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }
        return tcs.Task;
    }

    private void SignalWorker()
    {
        try
        {
            if (_wake.CurrentCount == 0) _wake.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    private void PostStatus(string text, bool error)
    {
        _statusText = text;
        _statusError = error;
        try
        {
            _invoker.BeginInvoke(new Action(() =>
            {
                UpdateUi();
                StatusChanged?.Invoke(_statusText, _statusError);
            }));
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
    }

    private void UpdateUi()
    {
        _statusItem.Text = "状态：" + _statusText;
        _pauseItem.Text = _config.Paused ? "恢复同步" : "暂停同步";
        _pauseItem.Enabled = IsConfigured;
        _syncNowItem.Enabled = IsConfigured && !_config.Paused;
        var iconState = TrayIcons.Resolve(IsConfigured, _config.Paused, _statusError);
        if (_trayIconState != iconState)
        {
            _tray.Icon = TrayIcons.Get(iconState);
            _trayIconState = iconState;
        }
        var text = "ClipBridge - " + _statusText;
        _tray.Text = text.Length <= 63 ? text : text.Substring(0, 60) + "...";
    }

    private static bool IsConfigComplete(AppConfig config) =>
        !string.IsNullOrWhiteSpace(config.WebDavUrl) &&
        !string.IsNullOrWhiteSpace(config.Username) &&
        !string.IsNullOrEmpty(config.Password) &&
        config.HasRelayKey &&
        Guid.TryParseExact(config.DeviceId, "D", out _);

    private static AppConfig CloneConfig(AppConfig source) => new()
    {
        WebDavUrl = source.WebDavUrl,
        Username = source.Username,
        Password = source.Password,
        GroupId = source.GroupId,
        KeyBase64 = source.KeyBase64,
        DeviceId = source.DeviceId,
        PollIntervalSeconds = source.PollIntervalSeconds,
        Paused = source.Paused,
        StartWithWindows = source.StartWithWindows,
    };

    private static void SetStartup(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true)
                        ?? Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (enabled)
            key.SetValue("ClipBridge", "\"" + Application.ExecutablePath + "\" --autostart", RegistryValueKind.String);
        else
            key.DeleteValue("ClipBridge", throwOnMissingValue: false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _clipboardTimer?.Stop();
            _firstRunTimer?.Stop();
            _cts.Cancel();
            try { _workerTask?.Wait(1200); } catch (Exception) { }
            _tray.Visible = false;
            _tray.Dispose();
            _menu.Dispose();
            _invoker.Dispose();
            _wake.Dispose();
            _cts.Dispose();
        }
        base.Dispose(disposing);
    }

    private enum CommandKind { Reconfigure, ApplyBaseline, SyncNow }

    private sealed record WorkerCommand(CommandKind Kind, AppConfig? Config = null, string? BaselineText = null, bool Resumed = false);

    private sealed record CaptureEvent(string Text, uint Sequence, long NowUnixMs);
}