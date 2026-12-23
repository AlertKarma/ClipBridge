using ClipBridge.Pairing;

namespace ClipBridge.Pairing.App;

internal sealed class QrForm : Form
{
    private readonly Label _statusLabel;
    private readonly Label _hintLabel;
    private readonly Panel _root;
    private readonly int _contentWidth;
    private readonly int _statusTop;
    private readonly int _hintTop;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly PairingSession _session;
    private readonly CancellationTokenSource _stop;
    private bool _pairedShown;

    public QrForm(string qrPngPath, PairingSession session, CancellationTokenSource stop)
    {
        _session = session;
        _stop = stop;
        Text = "ClipBridge 重新配对手机";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = true;
        AutoScaleMode = AutoScaleMode.None;
        AutoSize = false;
        BackColor = Color.White;
        KeyPreview = true;

        using var imageStream = new MemoryStream(File.ReadAllBytes(qrPngPath));
        using var loaded = Image.FromStream(imageStream);
        var qrImage = new Bitmap(loaded);

        var titleFont = new Font("Microsoft YaHei UI", 13F, FontStyle.Bold);
        var statusFont = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold);
        var hintFont = new Font("Microsoft YaHei UI", 10F);
        const string titleText = "请用手机 CyIME 扫描二维码完成配对";

        // Explicitly stack every element with real pixel sizes. This keeps the
        // initial window exactly as large as the QR plus the wrapped hint text,
        // with no AutoScroll viewport or anchoring blank band above the QR.
        var titleWidth = TextRenderer.MeasureText(titleText, titleFont).Width + 8;
        _contentWidth = Math.Max(qrImage.Width, Math.Min(640, titleWidth));

        _root = new Panel
        {
            Location = new Point(16, 16),
            Size = new Size(_contentWidth, 1),
            BackColor = Color.White,
        };

        var titleHeight = MeasureHeight(titleText, titleFont, _contentWidth);
        var title = new Label
        {
            Text = titleText,
            AutoSize = false,
            Font = titleFont,
            Bounds = new Rectangle(0, 0, _contentWidth, titleHeight),
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        _root.Controls.Add(title);

        var qrTop = titleHeight + 10;
        var picture = new PictureBox
        {
            Image = qrImage,
            SizeMode = PictureBoxSizeMode.AutoSize,
            Location = new Point(Math.Max(0, (_contentWidth - qrImage.Width) / 2), 0),
            Margin = Padding.Empty,
        };
        var pictureHost = new Panel
        {
            Bounds = new Rectangle(0, qrTop, _contentWidth, qrImage.Height),
            BackColor = Color.White,
        };
        pictureHost.Controls.Add(picture);
        _root.Controls.Add(pictureHost);

        _statusTop = qrTop + qrImage.Height + 10;
        _statusLabel = new Label
        {
            Text = "等待手机扫码",
            AutoSize = false,
            ForeColor = Color.FromArgb(30, 90, 180),
            Font = statusFont,
            Bounds = new Rectangle(0, _statusTop, _contentWidth,
                MeasureHeight("等待手机扫码", statusFont, _contentWidth)),
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        _root.Controls.Add(_statusLabel);

        _hintTop = _statusTop + _statusLabel.Height + 4;
        _hintLabel = new Label
        {
            Text = "二维码仅对本次配对有效；请保持此窗口打开。配对完成后按任意键退出。\r\n本工具只做配对握手，不传输剪贴板正文；WebDAV 配置不会改变。",
            AutoSize = false,
            ForeColor = Color.DimGray,
            Font = hintFont,
            Bounds = new Rectangle(0, _hintTop, _contentWidth,
                MeasureHeight("二维码仅对本次配对有效；请保持此窗口打开。配对完成后按任意键退出。\r\n本工具只做配对握手，不传输剪贴板正文；WebDAV 配置不会改变。", hintFont, _contentWidth)),
            Margin = Padding.Empty,
            Padding = Padding.Empty,
        };
        _root.Controls.Add(_hintLabel);

        Controls.Add(_root);
        Reflow();

        _timer = new System.Windows.Forms.Timer { Interval = 150 };
        _timer.Tick += (_, _) => Poll();
        _timer.Start();

        KeyDown += (_, e) =>
        {
            if (_session.Paired)
            {
                e.Handled = true;
                Close();
            }
        };
        FormClosing += (_, _) =>
        {
            _stop.Cancel();
        };
        Shown += (_, _) => Activate();
        Load += (_, _) => Poll();
    }

    private static int MeasureHeight(string text, Font font, int width)
    {
        return TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue), TextFormatFlags.WordBreak).Height + 2;
    }

    private void Reflow()
    {
        var statusBackup = _statusLabel.Text;
        _statusLabel.Height = MeasureHeight(statusBackup, _statusLabel.Font, _contentWidth);
        _hintLabel.Top = _statusTop + _statusLabel.Height + 4;
        _hintLabel.Height = MeasureHeight(_hintLabel.Text, _hintLabel.Font, _contentWidth);
        _root.Height = _hintLabel.Top + _hintLabel.Height;
        ClientSize = new Size(_contentWidth + 32, _root.Height + 32);
    }

    private void Poll()
    {
        if (_stop.IsCancellationRequested)
        {
            Close();
            return;
        }
        if (!_session.Paired || _pairedShown) return;
        _pairedShown = true;
        _statusLabel.Text = "配对成功，可按任意键退出";
        _statusLabel.ForeColor = Color.FromArgb(20, 130, 60);
        _hintLabel.Text = "手机已连接 ClipBridge 电脑；WebDAV 配置保持不变。\r\n关闭本窗口或按任意键后，将自动清理临时二维码与反向端口。";
        Reflow();
        Activate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer?.Dispose();
        base.Dispose(disposing);
    }
}