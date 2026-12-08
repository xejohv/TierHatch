using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace TierHatch;

/// <summary>
/// 贴右边缘的紧凑面板：品牌头 + 「文本」「文件」两段。
/// 文件行带方向、类型色块、进度与暂停/取消按钮；鼠标离开 500 ms 自动收起。
/// </summary>
internal sealed class ShellForm : Form
{
    private static readonly Color PageBack = Color.FromArgb(253, 254, 255);
    private static readonly Color RowHover = Color.FromArgb(244, 248, 253);
    private static readonly Color CardBack = Color.White;
    private static readonly Color CardHover = Color.FromArgb(247, 250, 255);
    private static readonly Color TextMain = Color.FromArgb(24, 30, 40);
    private static readonly Color TextSub = Color.FromArgb(104, 116, 132);
    private static readonly Color TextFaint = Color.FromArgb(128, 139, 154);
    private static readonly Color Accent = Color.FromArgb(38, 104, 214);
    private static readonly Color Mint = Color.FromArgb(46, 196, 172);
    private static readonly Color Danger = Color.FromArgb(206, 72, 60);
    private static readonly Color Border = Color.FromArgb(220, 229, 240);
    private static readonly Color Hair = Color.FromArgb(238, 242, 247);
    private const int PanelWidth = 360;
    private const int Corner = 16;
    private const int PadX = 16;
    private const int InnerWidth = PanelWidth - PadX * 2;

    private readonly ContextMenuStrip menu;
    private readonly BufferPanel body = new BufferPanel { Dock = DockStyle.Fill };
    private readonly System.Windows.Forms.Timer hideTimer = new() { Interval = 100 };
    // 滑入/滑出的补间动画：15ms 一帧，位移带过冲，落位时有一点回弹。
    private readonly System.Windows.Forms.Timer slideTimer = new() { Interval = 15 };
    private const int SlideMs = 240;
    private long slideStartedAt;
    private int slideFromX;
    private int slideToX;
    private int slideY;
    private bool slideActive;
    private bool slideClosing;
    private DateTime outsideSince = DateTime.MinValue;
    private bool rendering;
    private string lastSignature = string.Empty;
    private bool hasRendered;
    // 面板打开的时刻。只要过了宽限期，鼠标不在面板上就自动收起，
    // 不再要求"鼠标曾经进入过面板"（旧 armed 逻辑的毛病：从悬浮条/托盘唤出后
    // 指针没落在面板内，armed 永远是 false，于是永远不收）。
    private DateTime shownAt = DateTime.MinValue;
    // 面板布局仍按 96 DPI 的数值书写，展示前整棵子树再按 DPI 缩放；
    // PerMonitorV2 下系统不再替我们放大窗口，所以这一步必须自己做。
    private float scale = 1f;
    private int lastNeeded = 320;

    public Func<IReadOnlyList<PanelTextRow>>? TextProvider { get; set; }
    public Func<IReadOnlyList<PanelFileRow>>? FileProvider { get; set; }

    public event Action<Guid>? CopyText;
    public event Action<string>? AcceptFile;
    public event Action<string>? ToggleFilePause;
    public event Action<string>? CancelFile;
    /// <summary>右上角「清空」：清掉系统剪贴板、面板上的记录，以及所有未接收/进行中的传输。</summary>
    public event Action? ClearAll;

    public ShellForm(ContextMenuStrip source, Icon icon)
    {
        menu = source;
        Text = "TierHatch";
        Icon = icon;
        ShowInTaskbar = false;
        TopMost = true;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        _ = Handle; // 先建句柄，DeviceDpi 才是真实 DPI
        scale = Dpi.Factor(this);
        ClientSize = new Size(Dpi.Px(scale, PanelWidth), Dpi.Px(scale, 320));
        BackColor = PageBack;
        DoubleBuffered = true;
        Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Regular, GraphicsUnit.Point);

        var area = (Screen.PrimaryScreen ?? Screen.FromPoint(Point.Empty)).WorkingArea;
        Location = new Point(area.Right - Width, area.Top + Dpi.Px(scale, 40));

        Controls.Add(body);
        FormClosing += OnClosing;
        hideTimer.Tick += (_, _) => CheckAutoHide();
        slideTimer.Tick += (_, _) => StepSlide();
        ApplyRegion();
        Render();
    }

    public void RefreshView()
    {
        if (Visible)
        {
            Render();
        }
    }

    public void SetProgress(string id, int percent)
    {
        foreach (var control in body.Controls)
        {
            if (control is not Panel row || row.Tag is not string tag || tag != id)
            {
                continue;
            }
            foreach (Control child in row.Controls)
            {
                switch (child)
                {
                    case Bar bar:
                        bar.Value = Math.Clamp(percent, 0, 100);
                        break;
                    case Label { Name: "detail", Tag: string baseText } detail:
                        detail.Text = $"{baseText} · {percent}%";
                        break;
                }
            }
            return;
        }
    }

    /// <summary>
    /// 抓取面板背后的桌面并做磨砂处理，作为玻璃底图。必须在 Show 之前调用，
    /// 否则会把面板自身也抓进去。抓取失败时退回纯色渐变，不影响使用。
    /// </summary>
    public void PrepareBackdrop()
    {
        try
        {
            // 抓一块比面板略大的区域（四周留 48px 余量）并按原位置贴回。
            // 以前是按「宽度 +32、高度不低于 360、再按 Top-16 推算」抓、再拉伸填满客户区，
            // 高度一刷新就整块压扁，背后的窗口边框和文字被挤成横向条带、位置也错开。
            const int Margin = 48;
            var bounds = Bounds;
            var rect = Rectangle.Inflate(bounds, Margin, Margin);
            rect.Intersect(Screen.FromPoint(bounds.Location).Bounds);
            if (rect.Width < 64 || rect.Height < 64)
            {
                return;
            }

            var offset = new Point(rect.Left - bounds.Left, rect.Top - bounds.Top);

            using var shot = new Bitmap(rect.Width, rect.Height);
            using (var graphics = Graphics.FromImage(shot))
            {
                graphics.CopyFromScreen(rect.Left, rect.Top, 0, 0, rect.Size);
            }

            // 缩小再模糊再放大，比原尺寸高斯模糊快得多，也更容易得到均匀的磨砂颗粒。
            var smallWidth = Math.Max(24, rect.Width / 6);
            var smallHeight = Math.Max(24, rect.Height / 6);
            using var small = new Bitmap(smallWidth, smallHeight);
            using (var graphics = Graphics.FromImage(small))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                graphics.DrawImage(shot, 0, 0, smallWidth, smallHeight);
            }
            BoxBlur(small, 2);

            var glass = new Bitmap(smallWidth, smallHeight);
            using (var graphics = Graphics.FromImage(glass))
            {
                graphics.DrawImage(small, 0, 0);
                // 白色雾面：保留一点桌面色相，但保证文字对比度。
                using var veil = new SolidBrush(Color.FromArgb(218, 255, 255, 255));
                graphics.FillRectangle(veil, 0, 0, smallWidth, smallHeight);
            }

            body.Backdrop?.Dispose();
            body.Backdrop = glass;
            body.BackdropRect = new Rectangle(offset.X * 6, offset.Y * 6,
                rect.Width, rect.Height);
            body.Invalidate();
        }
        catch
        {
            body.Backdrop = null;
            body.Invalidate();
        }
    }

    private static void BoxBlur(Bitmap bitmap, int radius)
    {
        if (radius < 1)
        {
            return;
        }
        var width = bitmap.Width;
        var height = bitmap.Height;
        var source = new int[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                source[y * width + x] = bitmap.GetPixel(x, y).ToArgb();
            }
        }

        var temp = new int[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var r = 0;
                var g = 0;
                var b = 0;
                var count = 0;
                for (var k = -radius; k <= radius; k++)
                {
                    var sx = Math.Clamp(x + k, 0, width - 1);
                    var color = Color.FromArgb(source[y * width + sx]);
                    r += color.R;
                    g += color.G;
                    b += color.B;
                    count++;
                }
                temp[y * width + x] = Color.FromArgb(255, r / count, g / count, b / count).ToArgb();
            }
        }

        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var r = 0;
                var g = 0;
                var b = 0;
                var count = 0;
                for (var k = -radius; k <= radius; k++)
                {
                    var sy = Math.Clamp(y + k, 0, height - 1);
                    var color = Color.FromArgb(temp[sy * width + x]);
                    r += color.R;
                    g += color.G;
                    b += color.B;
                    count++;
                }
                bitmap.SetPixel(x, y, Color.FromArgb(255, r / count, g / count, b / count));
            }
        }
    }

    /// <summary>从屏幕右缘滑进来：起手在屏外，末段略微越过目标几像素再吸回去。</summary>
    public void ShowSliding()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        var y = Math.Min(Math.Max(Top, area.Top + 8), Math.Max(area.Top + 8, area.Bottom - Height - 8));
        // 抓底图要在面板到达终点位置时按它自己的矩形抓，所以先把窗口摆到终点（此时还没 Show），
        // 抓完之后再挪去屏外起滑。
        Location = new Point(area.Right - Width, y);
        PrepareBackdrop();
        Location = new Point(area.Right, y);
        if (!Visible)
        {
            Show();
        }
        StartSlide(fromX: area.Right, toX: area.Right - Width, y: y, closing: false);
    }

    /// <summary>滑回屏幕右缘之后再真正隐藏；鼠标立刻回来时能原地接住，不用重新滑入。</summary>
    public void HideSliding()
    {
        if (!Visible || slideClosing)
        {
            return;
        }
        var area = Screen.FromPoint(new Point(Left + Width / 2, Top + Height / 2)).WorkingArea;
        StartSlide(fromX: Left, toX: area.Right + 4, y: Top, closing: true);
    }

    public bool IsSliding => slideActive;

    public bool IsClosing => slideClosing;

    /// <summary>收起动画进行到一半又要打开：从当前位置滑回来，别重新抓底图。</summary>
    public void CancelClosing()
    {
        if (!slideClosing)
        {
            return;
        }
        var area = Screen.FromPoint(new Point(Left, Top)).WorkingArea;
        StartSlide(fromX: Left, toX: area.Right - Width, y: Top, closing: false);
    }

    private void StartSlide(int fromX, int toX, int y, bool closing)
    {
        slideFromX = fromX;
        slideToX = toX;
        slideY = y;
        slideClosing = closing;
        slideActive = true;
        Location = new Point(fromX, y);
        slideStartedAt = Environment.TickCount64;
        slideTimer.Stop();
        slideTimer.Start();
    }

    private void StepSlide()
    {
        var t = (Environment.TickCount64 - slideStartedAt) / (double)SlideMs;
        if (t >= 1)
        {
            slideTimer.Stop();
            slideActive = false;
            Location = new Point(slideToX, slideY);
            if (slideClosing)
            {
                slideClosing = false;
                Hide();
            }
            return;
        }

        var x = slideFromX + (int)Math.Round((slideToX - slideFromX) * EaseOutBack(t));
        Location = new Point(x, slideY);
    }

    /// <summary>先冲过目标再回落，幅度约 4%，落位像被磁铁吸住。</summary>
    private static double EaseOutBack(double t)
    {
        const double c1 = 1.1;
        var p = t - 1;
        return 1 + (c1 + 1) * p * p * p + c1 * p * p;
    }

    public void ClampToWorkingArea()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        var x = Math.Min(Math.Max(Left, area.Left + 8), Math.Max(area.Left + 8, area.Right - Width));
        var y = Math.Min(Math.Max(Top, area.Top + 8), Math.Max(area.Top + 8, area.Bottom - Height - 8));
        if (slideActive)
        {
            slideToX = x;
            slideY = y;
            Location = new Point(Left, y);
            return;
        }
        Location = new Point(x, y);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Render();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        // 每次显示都要重启计时器：Show/Hide 复用同一个窗口时 OnShown 不一定再触发，
        // 旧实现只在这里停表，导致第二次打开后再也不会自动收起。
        if (Visible)
        {
            shownAt = DateTime.UtcNow;
            outsideSince = DateTime.MinValue;
            hideTimer.Start();
        }
        else
        {
            hideTimer.Stop();
            outsideSince = DateTime.MinValue;
        }
    }

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideSliding();
        }
    }

    private void CheckAutoHide()
    {
        if (!Visible)
        {
            return;
        }
        if (Bounds.Contains(Cursor.Position))
        {
            outsideSince = DateTime.MinValue;
            // 收起到一半又把鼠标挪回来：就地掉头滑出，别等它藏完再重开。
            if (slideClosing)
            {
                var area = Screen.FromPoint(Cursor.Position).WorkingArea;
                StartSlide(
                    fromX: Left,
                    toX: area.Right - Width,
                    y: slideY,
                    closing: false);
            }
            return;
        }
        // 刚打开的半秒内不判收起：此时鼠标可能还在托盘/悬浮条上，面板才刚滑出来。
        if ((DateTime.UtcNow - shownAt).TotalMilliseconds < 600)
        {
            return;
        }
        if (outsideSince == DateTime.MinValue)
        {
            outsideSince = DateTime.UtcNow;
        }
        else if ((DateTime.UtcNow - outsideSince).TotalMilliseconds >= 500)
        {
            outsideSince = DateTime.MinValue;
            HideSliding();
        }
    }

    private string BuildSignature()
    {
        var builder = new StringBuilder();
        foreach (var row in TextProvider?.Invoke() ?? Array.Empty<PanelTextRow>())
        {
            builder.Append("T:").Append(row.Id).Append(':').Append(row.Title).Append(':').Append(row.Time)
                .Append(':').Append(row.Enabled ? '1' : '0').Append('|');
        }
        foreach (var row in FileProvider?.Invoke() ?? Array.Empty<PanelFileRow>())
        {
            builder.Append("F:").Append(row.Id).Append(':').Append(row.Title).Append(':').Append(row.Detail)
                .Append(':').Append(row.Direction).Append(':').Append(row.Kind).Append(':').Append(row.Percent)
                .Append(':').Append(row.Started ? '1' : '0').Append(':').Append(row.Paused ? '1' : '0')
                .Append(':').Append(row.Completed ? '1' : '0').Append('|');
        }
        return builder.ToString();
    }

    private void Render()
    {
        if (rendering)
        {
            return;
        }
        var signature = BuildSignature();
        if (hasRendered && signature == lastSignature)
        {
            return;
        }
        lastSignature = signature;
        hasRendered = true;
        rendering = true;

        body.SuspendLayout();
        foreach (Control control in body.Controls.Cast<Control>().ToList())
        {
            body.Controls.Remove(control);
            control.Dispose();
        }

        IReadOnlyList<PanelTextRow> texts = TextProvider?.Invoke() ?? Array.Empty<PanelTextRow>();
        IReadOnlyList<PanelFileRow> files = FileProvider?.Invoke() ?? Array.Empty<PanelFileRow>();

        // 顶部只留一个「清空」：删掉品牌头以后面板需要一个轻量的动作入口，
        // 又不能把标题区搬回来，所以做成右上角一颗无边框的胶囊按钮。
        body.Controls.Add(ClearAction(8));

        var y = AddSection("文本", texts.Count == 0 ? "暂无文本记录" : null, 38, texts.Count);
        foreach (var row in texts)
        {
            body.Controls.Add(TextRow(row, y));
            y += 44;
        }

        y += texts.Count > 0 ? 6 : 0;
        y = AddSection("文件", files.Count == 0 ? "暂无文件记录" : null, y, files.Count);
        foreach (var row in files)
        {
            body.Controls.Add(FileRow(row, y));
            y += 70;
        }

        body.ResumeLayout(true);
        rendering = false;
        Dpi.ScaleTree(body, scale);
        FitToHeight(y + 12);
        ApplyRegion();
    }

    private int AddSection(string title, string? empty, int y, int count)
    {
        // 组标题只承担“这是文本还是文件”的区分，不再复述窗口身份，所以压到 9pt：
        // 左标题、右计数，中间一条极浅分隔线，把两栏分开又不抢内容的注意力。
        body.Controls.Add(new Label
        {
            Text = title,
            Bounds = new Rectangle(PadX, y, InnerWidth - 32, 20),
            ForeColor = TextSub,
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold, GraphicsUnit.Point),
            TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.Transparent
        });
        if (count > 0)
        {
            body.Controls.Add(new Label
            {
                Text = count.ToString(),
                Bounds = new Rectangle(PadX + InnerWidth - 32, y, 32, 20),
                ForeColor = TextFaint,
                Font = new Font("Microsoft YaHei UI", 8F, FontStyle.Regular, GraphicsUnit.Point),
                TextAlign = ContentAlignment.MiddleRight,
                BackColor = Color.Transparent
            });
        }
        body.Controls.Add(new Panel { Bounds = new Rectangle(PadX, y + 20, InnerWidth, 1), BackColor = Hair });
        y += 25;
        if (empty is not null)
        {
            body.Controls.Add(new Label
            {
                Text = empty,
                Bounds = new Rectangle(PadX + 2, y, InnerWidth - 2, 30),
                ForeColor = TextFaint,
                Font = new Font("Microsoft YaHei UI", 8.5F, FontStyle.Regular, GraphicsUnit.Point),
                TextAlign = ContentAlignment.MiddleLeft,
                BackColor = Color.Transparent
            });
            y += 32;
        }
        return y + 6;
    }

    private Control ClearAction(int y)
    {
        var button = new Ghost
        {
            Bounds = new Rectangle(PanelWidth - PadX - 52, y, 52, 22),
            Text = "清空",
            Cursor = Cursors.Hand
        };
        button.Click += (_, _) => ClearAll?.Invoke();
        return button;
    }

    private Control TextRow(PanelTextRow row, int y)
    {
        var panel = new Panel
        {
            Bounds = new Rectangle(PadX, y, InnerWidth, 42),
            BackColor = Color.Transparent,
            Cursor = row.Enabled ? Cursors.Hand : Cursors.Default
        };
        var label = new Label
        {
            Text = row.Title,
            Bounds = new Rectangle(6, 0, InnerWidth - 58, 42),
            ForeColor = row.Enabled ? TextMain : TextSub,
            Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Regular, GraphicsUnit.Point),
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            BackColor = Color.Transparent
        };
        var time = new Label
        {
            Text = row.Time,
            Bounds = new Rectangle(InnerWidth - 52, 0, 46, 42),
            ForeColor = TextFaint,
            Font = new Font("Microsoft YaHei UI", 8F, FontStyle.Regular, GraphicsUnit.Point),
            TextAlign = ContentAlignment.MiddleRight,
            BackColor = Color.Transparent
        };
        var hair = new Panel { Bounds = new Rectangle(6, 41, InnerWidth - 12, 1), BackColor = Hair };
        panel.Controls.Add(label);
        panel.Controls.Add(time);
        panel.Controls.Add(hair);
        if (row.Enabled)
        {
            EventHandler click = (_, _) =>
            {
                CopyText?.Invoke(row.Id);
                BeginInvoke(Render);
            };
            panel.Click += click;
            label.Click += click;
            panel.MouseEnter += (_, _) => panel.BackColor = RowHover;
            panel.MouseLeave += (_, _) => panel.BackColor = Color.Transparent;
        }
        return panel;
    }

    private Control FileRow(PanelFileRow row, int y)
    {
        var incoming = row.Direction == "down";
        var panel = new Panel
        {
            Bounds = new Rectangle(PadX, y, InnerWidth, 62),
            BackColor = CardBack,
            Cursor = incoming ? Cursors.Hand : Cursors.Default,
            Tag = row.Id
        };
        using (var path = Rounded(new Rectangle(0, 0, InnerWidth, 62), 12))
        {
            panel.Region = new Region(path);
        }
        panel.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(Color.FromArgb(232, 238, 246));
            using var outline = Rounded(new Rectangle(0, 0, InnerWidth - 1, 61), 12);
            e.Graphics.DrawPath(pen, outline);
        };

        var chip = new Chip
        {
            Bounds = new Rectangle(12, 13, 28, 28),
            Text = ChipText(row.Kind),
            Fill = ChipColor(row.Kind)
        };
        var title = new Label
        {
            Text = row.Title,
            Bounds = new Rectangle(48, 8, InnerWidth - 88, 24),
            ForeColor = TextMain,
            Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Regular, GraphicsUnit.Point),
            AutoEllipsis = true,
            BackColor = Color.Transparent
        };
        var detail = new Label
        {
            Name = "detail",
            Text = row.Started && !row.Completed ? $"{row.Detail} · {row.Percent}%" : row.Detail,
            Tag = row.Detail,
            Bounds = new Rectangle(48, 30, InnerWidth - 88, 18),
            ForeColor = row.Started && !row.Completed && incoming ? Accent : TextSub,
            Font = new Font("Microsoft YaHei UI", 7.5F, FontStyle.Regular, GraphicsUnit.Point),
            AutoEllipsis = true,
            BackColor = Color.Transparent
        };
        var glyph = new GlyphButton
        {
            Bounds = new Rectangle(InnerWidth - 40, 19, 26, 26),
            Glyph = !incoming ? "↑" : row.Paused ? "Ⅱ" : row.Started && !row.Completed ? "×" : "↓",
            Fore = !incoming ? Accent : row.Paused ? Accent : row.Started && !row.Completed ? Danger : Mint,
            Fill = !incoming ? Color.FromArgb(16, 38, 104, 214)
                : row.Paused ? Color.FromArgb(16, 38, 104, 214)
                : row.Started && !row.Completed ? Color.FromArgb(14, 206, 72, 60)
                : Color.FromArgb(16, 46, 196, 172),
            Cursor = incoming && row.Started && !row.Completed ? Cursors.Hand : Cursors.Default
        };
        var bar = new Bar
        {
            Bounds = new Rectangle(48, 52, InnerWidth - 96, 3),
            Value = row.Percent,
            Visible = incoming && row.Started && !row.Completed
        };

        panel.Controls.Add(chip);
        panel.Controls.Add(title);
        panel.Controls.Add(detail);
        panel.Controls.Add(glyph);
        panel.Controls.Add(bar);

        EventHandler toggle = (_, _) =>
        {
            if (!incoming)
            {
                return;
            }
            if (!row.Started)
            {
                AcceptFile?.Invoke(row.Id);
            }
            else if (!row.Completed)
            {
                ToggleFilePause?.Invoke(row.Id);
            }
        };
        title.Click += toggle;
        detail.Click += toggle;
        panel.Click += toggle;
        chip.Click += toggle;
        glyph.Click += (_, _) =>
        {
            if (incoming && row.Started && !row.Completed)
            {
                CancelFile?.Invoke(row.Id);
            }
        };
        panel.MouseEnter += (_, _) => panel.BackColor = incoming ? CardHover : Color.FromArgb(250, 252, 255);
        panel.MouseLeave += (_, _) => panel.BackColor = CardBack;
        return panel;
    }

    private static string ChipText(string kind)
    {
        return kind switch
        {
            "pdf" => "PDF",
            "zip" or "rar" or "7z" => "ZIP",
            "mp4" or "mov" or "mkv" or "avi" => "MOV",
            "png" or "jpg" or "jpeg" or "gif" or "webp" => "IMG",
            _ => "FILE"
        };
    }

    private static Color ChipColor(string kind)
    {
        return kind switch
        {
            "pdf" => Color.FromArgb(222, 82, 74),
            "zip" or "rar" or "7z" => Color.FromArgb(232, 156, 58),
            "mp4" or "mov" or "mkv" or "avi" => Color.FromArgb(132, 104, 214),
            "png" or "jpg" or "jpeg" or "gif" or "webp" => Color.FromArgb(46, 176, 158),
            _ => Color.FromArgb(72, 116, 200)
        };
    }

    private static GraphicsPath Rounded(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        path.AddArc(rect.Left, rect.Top, radius, radius, 180, 90);
        path.AddArc(rect.Right - radius, rect.Top, radius, radius, 270, 90);
        path.AddArc(rect.Right - radius, rect.Bottom - radius, radius, radius, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - radius, radius, radius, 90, 90);
        path.CloseFigure();
        return path;
    }

    private void FitToHeight(int needed)
    {
        var area = Screen.FromControl(this).WorkingArea;
        lastNeeded = needed;
        var neededPx = Dpi.Px(scale, needed);
        var target = Math.Min(Math.Max(neededPx, Dpi.Px(scale, 140)),
            area.Height - Dpi.Px(scale, 80));
        if (Math.Abs(ClientSize.Height - target) > 2)
        {
            ClientSize = new Size(ClientSize.Width, target);
        }
        var right = area.Right - Width;
        var y = Math.Max(area.Top + Dpi.Px(scale, 8),
            Math.Min(Location.Y, area.Bottom - Height - Dpi.Px(scale, 8)));
        if (slideActive)
        {
            // 动画中途内容变高：更新终点，别把正在滑的窗口拽回去。
            slideToX = right;
            slideY = y;
            Location = new Point(Left, y);
        }
        else
        {
            Location = new Point(right, y);
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        // 面板被拖到 DPI 不同的屏幕上：按新屏幕的比例重新算尺寸、重排内容。
        base.OnDpiChanged(e);
        scale = Dpi.Factor(this);
        ClientSize = new Size(Dpi.Px(scale, PanelWidth), ClientSize.Height);
        Render();
        ApplyRegion();
    }

    private void ApplyRegion()
    {
        // 贴屏右缘：左侧圆角，右侧直角，避免圆角被屏幕裁掉后出现一圈锯齿。
        using var path = RoundedLeft(new Rectangle(0, 0, Width, Height), Dpi.Px(scale, Corner));
        Region = new Region(path);
    }

    private static GraphicsPath RoundedLeft(Rectangle rect, int radius)
    {
        var path = new GraphicsPath();
        path.AddArc(rect.Left, rect.Top, radius, radius, 180, 90);
        path.AddLine(rect.Right, rect.Top, rect.Right, rect.Bottom);
        path.AddArc(rect.Left, rect.Bottom - radius, radius, radius, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(Border);
        using var path = RoundedLeft(new Rectangle(0, 0, Width - 1, Height - 1), Dpi.Px(scale, Corner));
        e.Graphics.DrawPath(pen, path);
    }

    private sealed class Bar : Panel
    {
        private int value;
        public int Value
        {
            get => value;
            set { this.value = Math.Clamp(value, 0, 100); Invalidate(); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var track = new SolidBrush(Color.FromArgb(232, 238, 246));
            using var fill = new SolidBrush(Accent);
            using var trackPath = Rounded(new Rectangle(0, 0, Width, Height), Height);
            using var fillPath = Rounded(new Rectangle(0, 0, Math.Max(2, Width * value / 100), Height), Height);
            e.Graphics.FillPath(track, trackPath);
            if (value > 0)
            {
                e.Graphics.FillPath(fill, fillPath);
            }
        }
    }

    private sealed class Chip : Panel
    {
        public string Text { get; set; } = "";
        public Color Fill { get; set; } = Color.Gray;

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(Fill);
            using var path = Rounded(new Rectangle(0, 0, Width, Height), 8);
            e.Graphics.FillPath(brush, path);
            TextRenderer.DrawText(e.Graphics, Text, new Font("Microsoft YaHei UI", 6.5F, FontStyle.Bold),
                ClientRectangle, Color.White, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    private sealed class GlyphButton : Panel
    {
        public string Glyph { get; set; } = "";
        public Color Fore { get; set; } = Color.Black;
        public Color Fill { get; set; } = Color.Transparent;
        private bool hovered;

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(hovered ? Color.FromArgb(28, Fill) : Fill);
            using var path = Rounded(new Rectangle(0, 0, Width, Height), Width);
            e.Graphics.FillPath(brush, path);
            using (var ring = new Pen(Color.FromArgb(54, Fore)))
            {
                e.Graphics.DrawPath(ring, path);
            }
            TextRenderer.DrawText(e.Graphics, Glyph, new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
                ClientRectangle, Fore, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            hovered = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hovered = false;
            Invalidate();
            base.OnMouseLeave(e);
        }
    }

    private sealed class Ghost : Panel
    {
        public string Text { get; set; } = "";
        private bool hovered;

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = Rounded(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2);
            if (hovered)
            {
                using var fill = new SolidBrush(Color.FromArgb(20, 38, 104, 214));
                e.Graphics.FillPath(fill, path);
            }
            using var pen = new Pen(hovered ? Color.FromArgb(198, 214, 236) : Color.FromArgb(229, 235, 243));
            e.Graphics.DrawPath(pen, path);
            TextRenderer.DrawText(e.Graphics, Text, new Font("Microsoft YaHei UI", 8.5F, FontStyle.Regular),
                ClientRectangle, hovered ? Accent : TextSub,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            hovered = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            hovered = false;
            Invalidate();
            base.OnMouseLeave(e);
        }
    }

    private sealed class BufferPanel : Panel
    {
        /// <summary>磨砂底图（已缩小到 1/6），按 BackdropRect 原样放大回贴，绝不拉伸到整个客户区。</summary>
        public Bitmap? Backdrop;
        public Rectangle BackdropRect;

        public BufferPanel()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
            AutoScroll = false;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // QQ 式浅色卡面：自上而下由纯白过渡到冷灰蓝，再叠一层极淡的青绿光晕。
            var rect = ClientRectangle;
            using (var gradient = new LinearGradientBrush(rect,
                       Color.FromArgb(255, 255, 255), Color.FromArgb(238, 245, 252),
                       LinearGradientMode.Vertical))
            {
                e.Graphics.FillRectangle(gradient, rect);
            }

            if (Backdrop is not null)
            {
                // 底图按抓取时的位置贴回：缩放比例恒定 6 倍，份量不随面板变高变矮而变化，
                // 所以内容刷新导致高度变化时，桌面特征不会跟着被压扁错位。
                e.Graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
                e.Graphics.DrawImage(Backdrop, BackdropRect);
            }

            using (var veil = new LinearGradientBrush(rect,
                       Color.FromArgb(226, 255, 255, 255), Color.FromArgb(234, 238, 246, 252),
                       LinearGradientMode.Vertical))
            {
                e.Graphics.FillRectangle(veil, rect);
            }

            var glow = new Rectangle(rect.Right - 190, -150, 260, 260);
            using var path = new GraphicsPath();
            path.AddEllipse(glow);
            using var brush = new PathGradientBrush(path)
            {
                CenterColor = Color.FromArgb(30, 96, 176, 255),
                SurroundColors = new[] { Color.Transparent }
            };
            e.Graphics.FillEllipse(brush, glow);

            using var border = new Pen(Border);
            using var outline = RoundedLeft(new Rectangle(0, 0, Width - 1, Height - 1), Corner);
            e.Graphics.DrawPath(border, outline);
        }
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x02000000; // WS_EX_COMPOSITED
            parameters.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            parameters.ClassStyle |= 0x00020000; // CS_DROPSHADOW
            return parameters;
        }
    }
}

internal sealed class PanelTextRow
{
    public required Guid Id { get; init; }
    public required string Title { get; init; }
    public string Time { get; init; } = "";
    public bool Enabled { get; init; } = true;
}

internal sealed class PanelFileRow
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string Detail { get; init; } = "";
    public string Kind { get; init; } = "";
    /// <summary>"up" = 本机发出，"down" = 对端发来。</summary>
    public required string Direction { get; init; }
    public int Percent { get; init; }
    public bool Started { get; init; }
    public bool Paused { get; init; }
    public bool Completed { get; init; }
}
