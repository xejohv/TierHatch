using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace TierHatch;

/// <summary>关于：版本、随包附带的 EasyTier 内核版本、许可证与仓库地址。只读，不写任何状态。</summary>
internal sealed class AboutForm : Form
{
    private const string RepoUrl = "https://github.com/xejohv/TierHatch";

    public AboutForm()
    {
        Text = AppText.Format("about.title", AppText.Text("app.name"));
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(420, 268);
        Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);
        BackColor = Color.FromArgb(242, 244, 248);

        var icon = new PictureBox
        {
            Bounds = new Rectangle(20, 20, 44, 44),
            SizeMode = PictureBoxSizeMode.Zoom,
            Image = LoadAppImage()
        };

        var name = new Label
        {
            Text = AppText.Text("app.name"),
            Font = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(78, 22)
        };

        var version = new Label
        {
            Text = AppText.Format("about.version", VersionText()),
            AutoSize = true,
            Location = new Point(80, 52),
            ForeColor = Color.FromArgb(60, 66, 78)
        };

        var kernel = new Label
        {
            Text = AppText.Format("about.kernel", CoreVersion()),
            AutoSize = true,
            Location = new Point(80, 72),
            ForeColor = Color.FromArgb(60, 66, 78)
        };

        var license = new Label
        {
            Text = AppText.Text("about.license"),
            AutoSize = true,
            Location = new Point(20, 118),
            ForeColor = Color.FromArgb(60, 66, 78)
        };

        var repo = new LinkLabel
        {
            Text = RepoUrl,
            AutoSize = true,
            Location = new Point(20, 142),
            LinkColor = Color.FromArgb(46, 100, 180),
            ActiveLinkColor = Color.FromArgb(30, 70, 140),
            VisitedLinkColor = Color.FromArgb(46, 100, 180)
        };
        repo.LinkClicked += (_, _) => Open(RepoUrl);

        var note = new Label
        {
            Text = AppText.Text("about.note"),
            AutoSize = false,
            Bounds = new Rectangle(20, 168, 380, 40),
            ForeColor = Color.FromArgb(110, 116, 128),
            Font = new Font("Microsoft YaHei UI", 8.5F)
        };

        var copyButton = new Button
        {
            Text = AppText.Text("about.copy"),
            Bounds = new Rectangle(180, 224, 112, 30)
        };
        copyButton.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(
                    $"{AppText.Text("app.name")} {VersionText()}{Environment.NewLine}" +
                    $"{AppText.Format("about.kernel", CoreVersion())}{Environment.NewLine}" +
                    $"{AppText.Text("about.license")}{Environment.NewLine}{RepoUrl}");
                copyButton.Text = AppText.Text("about.copied");
            }
            catch
            {
                // 剪贴板被别的进程占着就什么也不做，不值得为此弹窗
            }
        };

        var closeButton = new Button
        {
            Text = AppText.Text("about.close"),
            Bounds = new Rectangle(300, 224, 100, 30),
            DialogResult = DialogResult.OK
        };

        Controls.AddRange([icon, name, version, kernel, license, repo, note, copyButton, closeButton]);
        AcceptButton = closeButton;
        CancelButton = closeButton;
    }

    private static string VersionText()
    {
        var informational = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational;
        }

        return Application.ProductVersion;
    }

    /// <summary>随包附带的 easytier-core.exe 版本号，取不到就给一个短横线。</summary>
    private static string CoreVersion()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "EasyTier", "easytier-core.exe");
        if (!File.Exists(path))
        {
            return "—";
        }

        try
        {
            var raw = FileVersionInfo.GetVersionInfo(path).FileVersion ?? "";
            var cut = raw.IndexOf('-');
            var version = cut > 0 ? raw[..cut] : raw;
            return string.IsNullOrWhiteSpace(version) ? "—" : version;
        }
        catch
        {
            return "—";
        }
    }

    private static Image? LoadAppImage()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "tierhatch.ico");
        if (File.Exists(path))
        {
            try
            {
                return new Icon(path).ToBitmap();
            }
            catch
            {
                // 图标坏了不影响对话框本身
            }
        }

        return null;
    }

    private static void Open(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            // 没有默认浏览器时不弹错，链接点不动也不影响看版本
        }
    }
}