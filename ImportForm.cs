using System;
using System.Drawing;
using System.Windows.Forms;

namespace TierHatch;

/// <summary>客户端导入连接信息：粘贴服务端复制出来的那串，解析成 主机/端口/密码。</summary>
internal sealed class ImportForm : Form
{
    private readonly TextBox input = new()
    {
        Multiline = true,
        ScrollBars = ScrollBars.Vertical,
        AcceptsReturn = true,
        WordWrap = false
    };

    private readonly Label error = new()
    {
        AutoSize = false,
        ForeColor = Color.Firebrick
    };

    public string Host { get; private set; } = "";
    public int Port { get; private set; } = ConnectionCode.DefaultPort;
    public string Password { get; private set; } = "";

    /// <summary>解析结果全量，含 EasyTier 组网参数。</summary>
    public ConnectionInfo? Info { get; private set; }

    /// <summary>本机已走系统已有组网时，允许导入不带组网参数的连接信息。</summary>
    private readonly bool allowExternal;

    public ImportForm(string? clipboardText, bool allowExternal = false)
    {
        this.allowExternal = allowExternal;
        Text = AppText.Text("import.title");
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        // 对话框交给 WinForms 自己的 DPI 缩放：TableLayoutPanel 的绝对行列、Dock 高度、
        // 控件字体都会按当前 DPI 等比放大，不必逐个改坐标。
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(472, 252);
        Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        BackColor = Color.FromArgb(242, 244, 248);

        var hint = new Label
        {
            Text = AppText.Text("import.hint"),
            AutoSize = false,
            Bounds = new Rectangle(16, 14, 440, 20),
            ForeColor = Color.FromArgb(60, 66, 78)
        };

        input.Bounds = new Rectangle(16, 38, 440, 112);
        input.Text = clipboardText ?? "";

        error.Bounds = new Rectangle(16, 156, 440, 36);
        error.Font = new Font("Microsoft YaHei UI", 8.5F);

        var okButton = new Button
        {
            Text = AppText.Text("import.ok"),
            Bounds = new Rectangle(276, 200, 92, 32),
            DialogResult = DialogResult.None
        };
        okButton.Click += (_, _) => Confirm();

        var cancelButton = new Button
        {
            Text = AppText.Text("import.cancel"),
            Bounds = new Rectangle(376, 200, 80, 32),
            DialogResult = DialogResult.Cancel
        };

        AcceptButton = okButton;
        CancelButton = cancelButton;
        Controls.Add(hint);
        Controls.Add(input);
        Controls.Add(error);
        Controls.Add(okButton);
        Controls.Add(cancelButton);
    }

    private void Confirm()
    {
        if (!ConnectionCode.TryParseFull(input.Text, out var info, out var legacy))
        {
            error.Text = AppText.Text("import.invalid");
            return;
        }

        // 并存安装时，两代的码长得像但组网方式完全不同，必须点破而不是静默接受。
        if (legacy)
        {
            error.Text = AppText.Text("import.legacy");
            return;
        }

        if (string.IsNullOrWhiteSpace(info.Password))
        {
            error.Text = AppText.Text("import.needPassword");
            return;
        }

        if (!info.HasNetwork && !allowExternal)
        {
            error.Text = AppText.Text("import.needNetwork");
            return;
        }

        Host = info.Host;
        Port = info.Port;
        Password = info.Password;
        Info = info;
        DialogResult = DialogResult.OK;
        Close();
    }
}
