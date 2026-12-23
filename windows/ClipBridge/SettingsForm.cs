using ClipBridge.Core;

namespace ClipBridge;

public sealed class SettingsForm : Form
{
    private readonly TrayApplicationContext _context;
    private readonly AppConfig _config;
    private readonly TableLayoutPanel _root;
    private readonly TableLayoutPanel _fields;
    private readonly TextBox _urlBox = new();
    private readonly TextBox _userBox = new();
    private readonly TextBox _passwordBox = new();
    private readonly TextBox _codeBox = new();
    private readonly TextBox _pollBox = new();
    private readonly Label _groupLabel = new();
    private readonly Label _statusLabel = new();
    private readonly Label _resultLabel = new();
    private readonly CheckBox _pausedBox = new();
    private readonly CheckBox _startupBox = new();
    private readonly Button _importButton = new();
    private readonly Button _testButton = new();
    private readonly Button _saveButton = new();
    private readonly Button _cancelButton = new();

    public SettingsForm(TrayApplicationContext context, AppConfig config, string? configLoadError)
    {
        _context = context;
        _config = config;
        Text = "ClipBridge 设置与配对";
        Icon = TrayIcons.CreateAppIcon();
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(640, 460);
        MinimumSize = new Size(560, 400);
        MaximizeBox = true;
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Dpi;

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(16),
            ColumnCount = 1,
            RowCount = 6,
            AutoScroll = true,
        };
        _root = root;
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (var i = 0; i < 6; i++) root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _statusLabel.AutoSize = true;
        _statusLabel.MaximumSize = new Size(700, 0);
        _statusLabel.Margin = new Padding(0, 0, 0, 10);
        root.Controls.Add(_statusLabel, 0, 0);

        var intro = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(700, 0),
            Margin = new Padding(0, 0, 0, 10),
            Text = "先在手机 CyIME 打开“通过网盘同步”并复制同步码；这里粘贴同步码后填写你自己的 HTTPS WebDAV 账号。同步组密钥和密码只会加密保存在本机，不会写入日志。",
        };
        root.Controls.Add(intro, 0, 1);

        var fields = new TableLayoutPanel
        {
            Dock = DockStyle.None,
            AutoSize = true,
            ColumnCount = 2,
            Margin = new Padding(0, 0, 0, 8),
        };
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 420));
        _fields = fields;

        _urlBox.Dock = DockStyle.Fill;
        _urlBox.PlaceholderText = "https://你的网盘域名/远程路径/";
        _userBox.Dock = DockStyle.Fill;
        _passwordBox.Dock = DockStyle.Fill;
        _passwordBox.UseSystemPasswordChar = true;
        _pollBox.Width = 80;
        _pollBox.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        _groupLabel.AutoSize = true;
        _groupLabel.ForeColor = SystemColors.GrayText;

        _codeBox.Dock = DockStyle.Fill;
        _codeBox.UseSystemPasswordChar = true;
        _codeBox.PlaceholderText = "粘贴 cyime://relay?v=1&g=...&k=...&u=...";
        _importButton.Text = "导入同步码";
        _importButton.AutoSize = true;
        _importButton.Margin = new Padding(6, 0, 0, 0);
        _importButton.Click += (_, _) => ImportCode();
        var codePanel = new Panel { Dock = DockStyle.Fill, Height = 30 };
        _codeBox.Location = new Point(0, 2);
        _codeBox.Width = 390;
        _codeBox.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        _importButton.Location = new Point(396, 1);
        _importButton.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        codePanel.Controls.Add(_codeBox);
        codePanel.Controls.Add(_importButton);
        codePanel.Resize += (_, _) =>
        {
            _importButton.Left = Math.Max(0, codePanel.ClientSize.Width - _importButton.Width);
            _codeBox.Width = Math.Max(80, _importButton.Left - 6);
        };

        AddField(fields, "WebDAV 地址", _urlBox);
        AddField(fields, "用户名", _userBox);
        AddField(fields, "应用密码", _passwordBox);
        AddField(fields, "CyIME 同步码", codePanel);
        AddField(fields, "当前同步组", _groupLabel);
        AddField(fields, "轮询间隔（秒）", _pollBox);
        root.Controls.Add(fields, 0, 2);

        _pausedBox.AutoSize = true;
        _pausedBox.Text = "暂停同步（暂停时不读剪贴板、不联网，不影响本机剪贴板与 Clippi）";
        _pausedBox.Margin = new Padding(0, 8, 0, 2);
        _startupBox.AutoSize = true;
        _startupBox.Text = "登录 Windows 后自动启动（当前用户，无需管理员权限）";
        _startupBox.Margin = new Padding(0, 2, 0, 8);
        var checks = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false, Dock = DockStyle.Top };
        checks.Controls.Add(_pausedBox);
        checks.Controls.Add(_startupBox);
        root.Controls.Add(checks, 0, 3);

        var buttons = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft,
            AutoSize = true,
            Dock = DockStyle.Top,
            Margin = new Padding(0, 4, 0, 8),
        };
        _saveButton.Text = "保存并启用";
        _saveButton.AutoSize = true;
        _saveButton.MinimumSize = new Size(110, 30);
        _saveButton.Click += async (_, _) => await SaveAsync();
        _cancelButton.Text = "关闭";
        _cancelButton.AutoSize = true;
        _cancelButton.MinimumSize = new Size(80, 30);
        _cancelButton.Click += (_, _) => Close();
        _testButton.Text = "测试连接";
        _testButton.AutoSize = true;
        _testButton.MinimumSize = new Size(100, 30);
        _testButton.Click += async (_, _) => await TestConnectionAsync();
        buttons.Controls.Add(_saveButton);
        buttons.Controls.Add(_cancelButton);
        buttons.Controls.Add(_testButton);
        root.Controls.Add(buttons, 0, 4);

        _resultLabel.AutoSize = true;
        _resultLabel.MaximumSize = new Size(700, 0);
        _resultLabel.ForeColor = SystemColors.ControlText;
        _resultLabel.Margin = new Padding(0, 4, 0, 0);
        root.Controls.Add(_resultLabel, 0, 5);

        Controls.Add(root);
        root.SizeChanged += (_, _) => UpdateWrapWidths(root, intro);
        DpiChanged += (_, _) =>
        {
            ApplyLogicalWidths();
            root.PerformLayout();
        };
        Shown += (_, _) => FitInitialSize();
        Load += (_, _) => LoadFields();
        FormClosed += (_, _) => _context.StatusChanged -= HandleStatusChanged;
        _context.StatusChanged += HandleStatusChanged;
    }

    private void UpdateWrapWidths(TableLayoutPanel root, Label intro)
    {
        var width = Math.Max(320, root.ClientSize.Width - root.Padding.Horizontal - 28);
        var max = new Size(width, 0);
        _statusLabel.MaximumSize = max;
        intro.MaximumSize = max;
        _resultLabel.MaximumSize = max;
    }

    private void ApplyLogicalWidths()
    {
        var scale = Math.Max(1.0, DeviceDpi / 96.0);
        _fields.ColumnStyles[1].Width = (float)Math.Round(420 * scale);
        _pollBox.Width = (int)Math.Round(80 * scale);
    }

    private void FitInitialSize()
    {
        var area = Screen.FromControl(this).WorkingArea;
        var scale = Math.Max(1.0, DeviceDpi / 96.0);
        ApplyLogicalWidths();

        const int logicalWidth = 640;
        var width = Math.Min((int)Math.Round(logicalWidth * scale), Math.Max(420, area.Width - 20));

        // 先按目标宽度布局，让说明文字完成换行。
        ClientSize = new Size(width, ClientSize.Height);
        _root.PerformLayout();

        var preferred = _root.GetPreferredSize(new Size(ClientSize.Width, 0));
        var chromeHeight = Height - ClientSize.Height;
        var height = Math.Min(
            preferred.Height + chromeHeight + 4,
            Math.Max(320, area.Height - 20));

        Bounds = new Rectangle(
            area.Left + Math.Max(0, (area.Width - width) / 2),
            area.Top + Math.Max(0, (area.Height - height) / 2),
            width,
            height);
    }

    private static void AddField(TableLayoutPanel panel, string label, Control control)
    {
        var row = panel.RowCount++;
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var caption = new Label
        {
            Text = label,
            AutoSize = true,
            Anchor = AnchorStyles.Left | AnchorStyles.Top,
            Margin = new Padding(0, 5, 8, 5),
        };
        control.Margin = new Padding(0, 4, 0, 4);
        panel.Controls.Add(caption, 0, row);
        panel.Controls.Add(control, 1, row);
    }

    private void LoadFields()
    {
        _statusLabel.Text = "当前状态：" + _context.StatusText;
        _statusLabel.ForeColor = _context.StatusIsError ? Color.Firebrick : SystemColors.ControlText;
        _urlBox.Text = _config.WebDavUrl;
        _userBox.Text = _config.Username;
        _passwordBox.Text = _config.Password;
        _pollBox.Text = _config.PollIntervalSeconds.ToString();
        _pausedBox.Checked = _config.Paused;
        _startupBox.Checked = _config.StartWithWindows;
        _groupLabel.Text = _config.HasRelayKey ? _config.GroupId : "尚未导入同步码";
        if (!string.IsNullOrEmpty(_context.ConfigLoadError))
        {
            _resultLabel.ForeColor = Color.Firebrick;
            _resultLabel.Text = "上次配置无法读取或已损坏，请重新填写并保存。";
        }
        else if (!_context.IsConfigured)
        {
            _resultLabel.ForeColor = Color.DarkOrange;
            _resultLabel.Text = "首次使用：请先导入 CyIME 同步码，再填写 WebDAV 账号并保存。";
        }
    }

    private void HandleStatusChanged(string text, bool error)
    {
        if (IsDisposed) return;
        _statusLabel.Text = "当前状态：" + text;
        _statusLabel.ForeColor = error ? Color.Firebrick : Color.FromArgb(0, 110, 40);
    }

    private bool ApplyCodeFromBox()
    {
        var codeText = _codeBox.Text.Trim();
        if (codeText.Length == 0) return true;
        try
        {
            _config.ApplyRelayCode(codeText);
            _urlBox.Text = _config.WebDavUrl;
            _groupLabel.Text = _config.GroupId;
            _codeBox.Clear();
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            ShowResult("同步码格式不正确：" + ex.Message, true);
            return false;
        }
    }

    private void ImportCode()
    {
        if (!ApplyCodeFromBox()) return;
        ShowResult("已导入同步码。请确认 WebDAV 地址、用户名和应用密码后保存。", false);
    }

    private bool ReadFieldsIntoConfig()
    {
        _config.WebDavUrl = _urlBox.Text.Trim();
        _config.Username = _userBox.Text.Trim();
        _config.Password = _passwordBox.Text;
        _config.Paused = _pausedBox.Checked;
        _config.StartWithWindows = _startupBox.Checked;
        if (!int.TryParse(_pollBox.Text.Trim(), out var seconds) || seconds < 2 || seconds > 60)
        {
            ShowResult("轮询间隔请填写 2 到 60 之间的整数秒。", true);
            return false;
        }
        _config.PollIntervalSeconds = seconds;
        if (string.IsNullOrWhiteSpace(_config.WebDavUrl) || !Uri.TryCreate(_config.WebDavUrl, UriKind.Absolute, out _))
        {
            ShowResult("请填写有效的 WebDAV 地址（生产使用必须是 HTTPS）。", true);
            return false;
        }
        if (string.IsNullOrWhiteSpace(_config.Username) || string.IsNullOrEmpty(_config.Password))
        {
            ShowResult("请填写 WebDAV 用户名和应用密码（不是网页登录密码）。", true);
            return false;
        }
        if (!_config.HasRelayKey)
        {
            ShowResult("请先粘贴并导入 CyIME 同步码。", true);
            return false;
        }
        return true;
    }

    private async Task TestConnectionAsync()
    {
        if (!ApplyCodeFromBox()) return;
        if (!ReadFieldsIntoConfig()) return;
        _testButton.Enabled = false;
        ShowResult("正在测试连接...", false);
        try
        {
            var error = await _context.TestConnectionAsync(_config);
            if (IsDisposed) return;
            ShowResult(error is null ? "连接成功：网盘可用，未上传任何内容。" : "连接失败：" + error, error is not null);
        }
        finally
        {
            if (!IsDisposed) _testButton.Enabled = true;
        }
    }

    private async Task SaveAsync()
    {
        if (!ApplyCodeFromBox()) return;
        if (!ReadFieldsIntoConfig()) return;
        var (ok, message) = _context.SaveConfigFromForm(_config);
        if (!ok)
        {
            ShowResult(message, true);
            return;
        }
        if (!string.IsNullOrEmpty(message))
            MessageBox.Show(this, "配置已保存，但" + message + "。", "ClipBridge", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        Close();
        await Task.CompletedTask;
    }

    private void ShowResult(string message, bool error)
    {
        _resultLabel.ForeColor = error ? Color.Firebrick : Color.FromArgb(0, 110, 40);
        _resultLabel.Text = message;
    }
}