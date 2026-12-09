using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Win32;

namespace TierHatch;

/// <summary>
/// 屏幕右边缘的小悬浮条：常驻、不进任务栏、不进 Alt+Tab，点一下开/关面板，按住可上下拖动。
/// </summary>
internal sealed class DockTabForm : Form
{
    private const int TabWidth = 46;
    private const int TabHeight = 46;
    // 浅底方案：这块常驻在屏幕边上，深青底在浅色桌面上就是一块黑方块，
    // 读起来像系统托盘里的坏图标。改成浅青白底、深青只做线条，
    // 图形语义（一张纸 + 拓扑）不变，只是明暗对调。
    private static readonly Color TabBack = Color.FromArgb(210, 231, 236);
    private static readonly Color TabBackDeep = Color.FromArgb(190, 214, 220);
    private static readonly Color TabBorder = Color.FromArgb(140, 178, 190);
    // 落盘：整块先进这个青，恢复色从底部往上把它洗掉。浅底上不能太深，否则跳一下。
    private static readonly Color FlowTop = Color.FromArgb(96, 202, 190);
    private static readonly Color FlowDeep = Color.FromArgb(52, 158, 162);
    // 纸是白的，底是浅青白，只差十来级——必须靠描边把纸的轮廓立起来。
    private static readonly Color PaperTint = Color.FromArgb(253, 253, 252);
    private static readonly Color PaperBack = Color.FromArgb(206, 222, 226);
    private static readonly Color PaperFold = Color.FromArgb(188, 208, 214);
    private static readonly Color PaperStroke = Color.FromArgb(108, 146, 160);
    private static readonly Color Ink = Color.FromArgb(10, 38, 47);
    private static readonly Color Accent = Color.FromArgb(20, 148, 130);

    private bool hovered;
    private bool panelOpen;
    // 折叠态只露 SliverWidth 像素的一条边，鼠标扫到就整块平移滑出来，离开再缩回去。
    private int expandedLeft;
    private int collapsedLeft;
    private readonly System.Windows.Forms.Timer glideTimer = new() { Interval = 15 };
    // 滑出后窗口会离开指针原来的位置，MouseLeave 不一定来；巡检兜住，否则会一直停在展开状态。
    // 折叠态窗口只有 SliverWidth 像素落在屏内，MouseEnter 的命中面太小，"扫过去"基本取不到，
    // 真正的触发表其实是这里的巡检：60ms 一次，快速划过（15px 只要十几毫秒）常常整段被跳过，
    // 表现就是"鼠标明明扫过，它没动"。提到 25ms（40Hz），单次只做一次坐标换算和矩形包含，不构成负担。
    private readonly System.Windows.Forms.Timer hoverWatch = new() { Interval = 25 };
    private const int SliverWidth = 7;
    // 设计尺寸（96 DPI）与运行尺寸：高 DPI 下 ClientSize、图标、折叠宽度都要按比例放大，
    // 否则 PerMonitorV2 声明之后窗口仍然是 46 像素，图标却按 1.25 倍字体放大，显得挤。
    private float scale = 1f;
    private int tabWidth = TabWidth;
    private int tabHeight = TabHeight;
    private int sliverWidth = SliverWidth;
    private const int GlideMs = 180;
    private long glideStartedAt;
    private int glideFromX;
    private int glideToX;
    private bool glideReturning;
    // 连通状态只有三种颜色，且橙色是"过渡"不是"状态"：只允许挂 GraceSeconds 秒。
    // 具体色值统一放在 StatusPalette，托盘菜单读的是同一组。
    private const double GraceSeconds = 10;
    private Color statusColor = StatusPalette.Connecting;
    private bool? onlineState;
    // 第一次落到"未知"的时刻。不为 null 就说明还欠一个结果。
    private DateTime? nullSince;
    private int topMostTicks;
    private bool pressed;
    private bool moved;
    // 菜单弹着的时候不能按指针位置判定“离开”，否则一弹菜单悬浮条就缩回去。
    private bool menuOpen;
    private Point pressCursor;
    private int pressTop;
    // 指针正带着文件压在条上：整块翻成投放靶，告诉用户"松手就发"。
    private bool dropHover;
    // 真的在 OLE 拖放会话里（收到过 DragEnter 且还没离开）。用来和上面的预判区分开：
    // 只有预判才靠"左键松开"来撤销。
    private bool dragActive;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
    private const int VkLeftButton = 0x01;

    /// <summary>点击（非拖动）时触发。</summary>
    /// 左键单击：领取。没有待领取时上层直接忽略，悬浮条自己不做第二件事。
    public event Action? Claim;
    /// 文件或文件夹被拖到这条边上：交上层弹设备列表，选定后投送。
    public event Action<string[]>? Dropped;

    public enum Signal
    {
        /// 没有待领取，也不在传：灯固定亮度。
        Silent,
        /// 有待领取：呼吸。
        Pending,
        /// 正在落盘：亮区从下往上长，并急促快闪。
        Landing
    }

    private Signal signal = Signal.Silent;
    private float progress;
    private double phase;
    private int flashLeft;
    private readonly System.Windows.Forms.Timer signalTimer = new() { Interval = 30 };

    /// <summary>右键时触发，参数是屏幕坐标；由外面决定弹什么菜单。</summary>
    public event Action<Point>? ContextMenuRequested;

    public DockTabForm()
    {
        Text = "TierHatch 悬浮条";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        _ = Handle; // 先建句柄，DeviceDpi 才是这台显示器真实的 DPI
        scale = Dpi.Factor(this);
        tabWidth = Dpi.Px(scale, TabWidth);
        tabHeight = Dpi.Px(scale, TabHeight);
        sliverWidth = Dpi.Px(scale, SliverWidth);
        ClientSize = new Size(tabWidth, tabHeight);
        BackColor = TabBack;
        DoubleBuffered = true;
        Cursor = Cursors.Hand;

        // 拖入即落点：FileDrop 认文件和文件夹，能不能传由上层判断。

        AllowDrop = true;
        DragEnter += (_, e) => BeginDrop(e);
        DragOver += (_, e) => BeginDrop(e);
        DragLeave += (_, _) =>
        {
            dragActive = false;
            SetDropHover(false);
            VerifyHover();
        };
        DragDrop += (_, e) =>
        {
            dragActive = false;
            SetDropHover(false);
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
            {
                // 不能在这里直接弹设备列表：这一刻 OLE 拖放还没收尾，菜单会 set capture 之后
                // 立刻被拖放的结束消息关掉——表现就是"松手了，什么都没出来"，拖和被拖都白做。
                // 排进消息队列，等这一轮拖放彻底退出再弹。
                BeginInvoke(new Action(() => Dropped?.Invoke(paths)));
            }
        };

        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1024, 768);
        Top = Math.Max(area.Top + Dpi.Px(scale, 8), LoadSavedTop(area));
        ApplyGeometry(false);
        ApplyRegion();
        glideTimer.Tick += (_, _) => StepGlide();
        signalTimer.Tick += (_, _) => StepSignal();
        hoverWatch.Tick += (_, _) => VerifyHover();
        hoverWatch.Start();

        // 改分辨率 / 改缩放 / 拔插显示器：屏幕右缘变了，贴边坐标得跟着重算。
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        FormClosed += (_, _) =>
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            glideTimer.Stop();
            hoverWatch.Stop();
            signalTimer.Stop();
        };

        foreach (Control control in new Control[] { this })
        {
            control.MouseEnter += (_, _) => SetHover(true);
            // 不接 MouseLeave：窗口自己往左滑时会从指针底下溜走，触发假的离开事件，
            // 展开动画刚走两帧就被打断。收缩统一交给 VerifyHover 按指针实际位置判。
            control.MouseDown += OnDown;
            control.MouseMove += OnMove;
            control.MouseUp += OnUp;
        }
    }



    /// <summary>
    /// 连通状态只表达一件事：现在能不能用。
    /// 橙色只给"还没连上"的前 10 秒，超时一律按不通处理——橙色是过渡，不是一种长期状态。
    /// 否则橙（正在连）和红（断开）在 7px 宽的条上是两团几乎一样的暖色，谁也读不出来。
    /// </summary>
    public void SetStatus(bool? online)
    {
        onlineState = online;
        nullSince = online is null ? (nullSince ?? DateTime.UtcNow) : null;
        statusColor = ResolveStatusColor();
        Invalidate();
    }

    private Color ResolveStatusColor()
    {
        if (onlineState is true)
        {
            return StatusPalette.Online;
        }
        if (onlineState is false)
        {
            return StatusPalette.Offline;
        }
        var waited = nullSince is null ? 0 : (DateTime.UtcNow - nullSince.Value).TotalSeconds;
        return waited >= GraceSeconds ? StatusPalette.Offline : StatusPalette.Connecting;
    }

    /// <summary>
    /// 由悬停巡检顺手推进：上层隔很久才报一次状态时，橙色也要能自己到期转红。
    /// </summary>
    private void RefreshStatusColor()
    {
        if (onlineState is not null)
        {
            return;
        }
        var want = ResolveStatusColor();
        if (want != statusColor)
        {
            statusColor = want;
            Invalidate();
        }
    }

    /// 灯的状态：待领取呼吸、落盘快闪带进度；只有这两种情况才开动画定时器，静止时不占 CPU。
    public void SetSignal(Signal value, float percent = 0f)
    {
        var next = value == Signal.Landing ? Math.Clamp(percent, 0f, 1f) : 0f;
        if (signal == value && Math.Abs(progress - next) < 0.004f)
        {
            return;
        }
        signal = value;
        progress = next;
        PumpSignal();
        Invalidate();
    }

    /// 落地失败：红闪三下再回静默，具体原因由上层弹一次气泡说明。
    public void FlashFailure()
    {
        flashLeft = 6;
        PumpSignal();
        Invalidate();
    }

    private void PumpSignal()
    {
        var run = signal != Signal.Silent || flashLeft > 0;
        if (run && !signalTimer.Enabled)
        {
            signalTimer.Start();
        }
        else if (!run && signalTimer.Enabled)
        {
            signalTimer.Stop();
            phase = 0;
        }
    }

    private void StepSignal()
    {
        phase += 0.035;
        if (flashLeft > 0)
        {
            flashLeft--;
            if (flashLeft == 0)
            {
                PumpSignal();
            }
        }
        Invalidate();
    }

    private void BeginDrop(DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
        {
            // 拖着东西靠近右缘就先把边滑出来，否则 5px 的落点根本瞄不准。
            dragActive = true;
            SetHover(true);
            SetDropHover(true);
            e.Effect = DragDropEffects.Copy;
        }
        else
        {
            SetDropHover(false);
            e.Effect = DragDropEffects.None;
        }
    }

    private void SetDropHover(bool value)
    {
        if (dropHover == value)
        {
            return;
        }
        dropHover = value;
        Invalidate();
    }

    /// <summary>
    /// 左键现在是不是按着。拖文件时 OLE 会话把鼠标消息全吃掉了，窗口既收不到 MouseEnter
    /// 也收不到 MouseMove，唯一还能拿到的实时信号就是系统光标位置和键状态。
    /// </summary>
    private static bool IsLeftButtonDown() => (GetAsyncKeyState(VkLeftButton) & 0x8000) != 0;

    /// <summary>
    /// 指针是否压在屏幕右缘那一条上。这里必须用"离屏幕右缘多少像素"来算，不能用客户区坐标：
    /// 条一滑出，窗口左边界就变了 41px，同一个屏幕点在客户区里的 X 会从 6 变成 47，
    /// 用客户区判会把自己刚滑出来的那一帧判成"离开"。
    /// </summary>
    private bool NearRightEdge(int tolerance)
    {
        var area = CurrentWorkingArea();
        var p = Cursor.Position;
        var fromEdge = area.Right - p.X;
        if (fromEdge < 0 || fromEdge > Dpi.Px(scale, tolerance))
        {
            return false;
        }
        var slack = Dpi.Px(scale, 14);
        return p.Y >= Top - slack && p.Y <= Top + Height + slack;
    }

    public void SetPanelOpen(bool open)
    {
        panelOpen = open;
        Invalidate();
    }

    private void SetHover(bool hover)
    {
        if (hovered == hover)
        {
            return;
        }
        hovered = hover;
        ApplyRegion();
        GlideTo(hover ? expandedLeft : collapsedLeft, expanding: hover);
        Invalidate();
    }

    private void VerifyHover()
    {
        if (!IsHandleCreated || !Visible || menuOpen)
        {
            return;
        }
        SyncDpi();
        RefreshStatusColor();
        // 别的置顶窗口（助手球、录屏浮层、全屏覆盖层）会把自己插到最前面，
        // 覆盖层一旦盖住这条边，鼠标事件就再也到不了这里。低频重新置顶，把 z 序抢回来。
        if (++topMostTicks >= 8)
        {
            topMostTicks = 0;
            RaiseTopMost();
        }
        // 指针必须先换算到客户区再比。Cursor.Position 拿的是屏幕物理像素，而 Form 的
        // Left/Top 在缩放屏上走的是另一套坐标；直接跟窗口位置相减，整体会偏出去一截，
        // 表现就是"条明明在眼前，鼠标放上去死活不弹"——缩放比例越大概率越高。
        var pointer = Cursor.Position;
        var local = PointToClient(pointer);
        // 左键松开又没在真正的拖放会话里，那投放靶就是上一轮预判留下的，收掉。
        if (dropHover && !dragActive && !IsLeftButtonDown())
        {
            SetDropHover(false);
        }
        var dragging = IsLeftButtonDown() && NearRightEdge(38);
        if (!hovered)
        {
            // 折叠时窗口只有一条窄边露在屏内，指针擦边而过未必触发 MouseEnter。
            // 触发带取屏内 21px（客户区 -14..+7），比窗口实际露出的 7px 宽出两倍：
            // 贴边时手不会精确停在 7px 里，容差太小就会"看着到了却没反应"。
            // 再宽就会盖住桌面右缘的滚动条和关闭按钮，所以到此为止。
            var hot = new Rectangle(-Dpi.Px(scale, 14), 0,
                sliverWidth + Dpi.Px(scale, 21), Height);
            if (hot.Contains(local) || dragging)
            {
                SetHover(true);
                // 拖着文件过来时先把整块翻成投放靶：折叠态的 7px 里看不出"能往这儿放"，
                // 不点明的话用户只会以为拖不上去。
                SetDropHover(dragging);
            }
            return;
        }
        var keep = new Rectangle(0, 0, Width, Height);
        keep.Inflate(Dpi.Px(scale, 6), Dpi.Px(scale, 6));
        if (!keep.Contains(local))
        {
            // 拖文件的时候这里没有 MouseEnter 可用：OLE 会话把鼠标消息全吃了，而 DragEnter
            // 又要求指针先精确压进折叠时露在屏内那 7px。两边都卡在"必须先命中 7px"上，
            // 所以文件几乎拖不上来。按住左键贴着右缘时先不收回，把 46px 留在屏内当落点。
            if (dragging)
            {
                SetDropHover(true);
                return;
            }
            SetHover(false);
        }
    }

    /// <summary>菜单弹着的时候钉在展开态；收起来再按指针位置决定收不收。</summary>
    public void SetMenuOpen(bool open)
    {
        menuOpen = open;
        if (open)
        {
            SetHover(true);
            return;
        }
        VerifyHover();
    }

    /// <summary>
    /// 按当前所在显示器重算贴边坐标。改分辨率之后屏幕右缘挪了位置，而 expandedLeft /
    /// collapsedLeft 还停在旧边缘上，窗口就会卡在半空中，这就是"调完分辨率贴不住边"的来源。
    /// </summary>
    private void ApplyGeometry(bool clampTop)
    {
        var area = CurrentWorkingArea();
        expandedLeft = area.Right - tabWidth - Dpi.Px(scale, 2);
        collapsedLeft = area.Right - sliverWidth;
        if (clampTop)
        {
            var minTop = area.Top + Dpi.Px(scale, 8);
            var maxTop = area.Bottom - tabHeight - Dpi.Px(scale, 8);
            Top = maxTop >= minTop ? Math.Clamp(Top, minTop, maxTop) : minTop;
        }
        Left = hovered ? expandedLeft : collapsedLeft;
    }

    /// <summary>取窗口现在主要压在哪块屏上；一块都不沾（分辨率改小后落到屏外）就回主屏。</summary>
    private Rectangle CurrentWorkingArea()
    {
        var bounds = Bounds;
        var picked = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1024, 768);
        var bestArea = 0;
        foreach (var screen in Screen.AllScreens)
        {
            var overlap = Rectangle.Intersect(screen.Bounds, bounds);
            var size = overlap.Width * overlap.Height;
            if (size > bestArea)
            {
                bestArea = size;
                picked = screen.WorkingArea;
            }
        }
        return picked;
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (!IsHandleCreated || IsDisposed)
        {
            return;
        }
        // 事件可能来自系统线程，几何操作必须回到 UI 线程。
        BeginInvoke(() =>
        {
            ApplyGeometry(true);
            Invalidate();
        });
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        // WM_DISPLAYCHANGE：有些改分辨率的方式不发 SystemEvents，兜一层。
        if (m.Msg == 0x007E && IsHandleCreated && Visible)
        {
            ApplyGeometry(true);
            Invalidate();
        }
    }

    /// <summary>屏幕 DPI 变了（换屏、改缩放）就按新比例重排；平时什么都不做。</summary>
    private void SyncDpi()
    {
        var factor = Dpi.Factor(this);
        if (Math.Abs(factor - scale) < 0.01f)
        {
            return;
        }
        scale = factor;
        tabWidth = Dpi.Px(scale, TabWidth);
        tabHeight = Dpi.Px(scale, TabHeight);
        sliverWidth = Dpi.Px(scale, SliverWidth);
        ClientSize = new Size(tabWidth, tabHeight);
        ApplyGeometry(true);
        ApplyRegion();
        Invalidate();
    }

    private void GlideTo(int x, bool expanding)
    {
        glideFromX = Left;
        glideToX = x;
        glideReturning = expanding;
        if (glideFromX == glideToX)
        {
            return;
        }
        glideStartedAt = Environment.TickCount64;
        glideTimer.Stop();
        glideTimer.Start();
    }

    private void StepGlide()
    {
        var t = (Environment.TickCount64 - glideStartedAt) / (double)GlideMs;
        if (t >= 1)
        {
            glideTimer.Stop();
            Left = glideToX;
            // 折叠态在最左边画的那道亮线是画在客户区里的，滑出后不重绘就会跟着露出来。
            Invalidate();
            return;
        }
        // 滑出来时略微冲过目标几像素再吸住；缩回去一路缓出。
        var eased = glideReturning ? EaseOutBack(t) : EaseOutCubic(t);
        Left = glideFromX + (int)Math.Round((glideToX - glideFromX) * eased);
    }

    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);

    private static double EaseOutBack(double t)
    {
        const double c1 = 2.2;
        var p = t - 1;
        return 1 + (c1 + 1) * p * p * p + c1 * p * p;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        // 面板关掉、悬浮条重新出现时一律回到折叠态，别把上次展开的位置带出来。
        if (Visible)
        {
            hovered = false;
            glideTimer.Stop();
            Left = collapsedLeft;
            Invalidate();
        }
    }

    private void OnDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            return;
        }
        pressed = true;
        moved = false;
        pressCursor = Cursor.Position;
        pressTop = Top;
    }

    private void OnMove(object? sender, MouseEventArgs e)
    {
        if (!pressed)
        {
            return;
        }
        var delta = Cursor.Position.Y - pressCursor.Y;
        if (Math.Abs(delta) > Dpi.Px(scale, 3))
        {
            moved = true;
        }
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        var target = Math.Clamp(pressTop + delta, area.Top + Dpi.Px(scale, 8),
            area.Bottom - Height - Dpi.Px(scale, 8));
        Top = target;
    }

    private void OnUp(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            // 右键先摆成展开态：折叠时只有 5px，菜单贴着一条边弹出来会很奇怪。
            SetHover(true);
            ContextMenuRequested?.Invoke(Cursor.Position);
            return;
        }
        if (!pressed)
        {
            return;
        }
        pressed = false;
        if (moved)
        {
            SaveTop();
        }
        else if (signal != Signal.Landing)
        {
            // 落盘期间单击直接忽略：还没落地，领了也没东西可粘。
            Claim?.Invoke();
        }
    }

    private static string StatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TierHatch", "dock.json");

    private int LoadSavedTop(Rectangle area)
    {
        try
        {
            if (File.Exists(StatePath))
            {
                var json = File.ReadAllText(StatePath);
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("top", out var top))
                {
                    return Math.Clamp(top.GetInt32(), area.Top + Dpi.Px(scale, 8),
                        area.Bottom - tabHeight - Dpi.Px(scale, 8));
                }
            }
        }
        catch
        {
            // 配置损坏就回到默认位置。
        }
        return area.Top + (int)(area.Height * 0.18);
    }

    private void SaveTop()
    {
        try
        {
            var directory = Path.GetDirectoryName(StatePath)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(StatePath, JsonSerializer.Serialize(new { top = Top }));
        }
        catch
        {
            // 位置记不住不影响使用。
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        scale = Dpi.Factor(this);
        tabWidth = Dpi.Px(scale, TabWidth);
        tabHeight = Dpi.Px(scale, TabHeight);
        sliverWidth = Dpi.Px(scale, SliverWidth);
        ClientSize = new Size(tabWidth, tabHeight);
        ApplyGeometry(true);
        ApplyRegion();
        Invalidate();
    }

    private void ApplyRegion()
    {
        if (!hovered)
        {
            // 折叠时窗口只有 sliverWidth 宽在屏幕内，圆角会把这几像素裁成中间一小段：
            // 看着比实际短，鼠标也更容易落在被裁掉的位置上。折叠态直接用直角矩形，满高可点。
            Region = new Region(new Rectangle(0, 0, Width, Height));
            return;
        }
        using var path = new GraphicsPath();
        var radius = Dpi.Px(scale, 10);
        var rect = new Rectangle(0, 0, Width, Height);
        path.AddArc(rect.Left, rect.Top, radius, radius, 180, 90);
        path.AddArc(rect.Right - radius, rect.Top, radius, radius, 270, 90);
        path.AddArc(rect.Right - radius, rect.Bottom - radius, radius, radius, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - radius, radius, radius, 90, 90);
        path.CloseFigure();
        Region = new Region(path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new Rectangle(0, 0, Width - 1, Height - 1);
        using var path = new GraphicsPath();
        if (!hovered)
        {
            // 折叠态与 Region 保持一致：直角满高，条才不会两头缩进。
            path.AddRectangle(rect);
        }
        else
        {
            var radius = Dpi.Px(scale, 11);
            path.AddArc(rect.Left, rect.Top, radius, radius, 180, 90);
            path.AddArc(rect.Right - radius, rect.Top, radius, radius, 270, 90);
            path.AddArc(rect.Right - radius, rect.Bottom - radius, radius, radius, 0, 90);
            path.AddArc(rect.Left, rect.Bottom - radius, radius, radius, 90, 90);
            path.CloseFigure();
        }

        using (var fill = new LinearGradientBrush(rect, TabBack, TabBackDeep, LinearGradientMode.Vertical))
        {
            g.FillPath(fill, path);
        }

        // 顶部一道玻璃高光：整块像一块贴在桌面上的深色玻璃，而不是一块色板。
        var glossHeight = Dpi.Px(scale, 16);
        using (var gloss = new LinearGradientBrush(new Rectangle(0, 0, Width, glossHeight),
                   Color.FromArgb(16, 255, 255, 255), Color.FromArgb(0, 255, 255, 255),
                   LinearGradientMode.Vertical))
        {
            var clip = g.Clip;
            g.SetClip(path, CombineMode.Intersect);
            g.FillRectangle(gloss, 0, 0, Width, glossHeight);
            g.Clip = clip;
        }


        // 展开态：整块当一盏灯。进度用"铺满整宽、下实上虚"的光场整体明暗推进，
        // 而不是那条 2px 竖线——46px 的方块里一根线读不出量，它只在折叠时才有意义。
        if (hovered)
        {
            PaintField(g, path);
        }

        if (dropHover)
        {
            PaintDropTarget(g, path);
        }
        else
        {
            // 图标最后画，且永远是本色：进度只改背景，不改主体。
            DrawGlyph(g);
        }

        using (var pen = new Pen(TabBorder, 1f))
        {
            g.DrawPath(pen, path);
        }

        if (panelOpen)
        {
            using var accent = new SolidBrush(Color.FromArgb(190, Accent));
            g.FillRectangle(accent, 0, Dpi.Px(scale, 15), Dpi.Px(scale, 3),
                Height - Dpi.Px(scale, 30));
        }

        // 折叠态：整条就是唯一表达面。
        // 以前是一条 2px 深蓝细线压在屏幕边上，跟背景几乎同色，远看就是一根黑边——这正是
        // 和 ClipHatch 折叠条分不清的根因。现在整条铺状态色的竖向渐变，颜色本身带状态。
        if (!hovered)
        {
            var dim = 1f;
            if (signal == Signal.Pending)
            {
                // 呼吸：约两秒一个来回。
                dim = 0.58f + 0.42f * (float)(0.5 + 0.5 * Math.Sin(phase * 3.2));
            }
            var tint = flashLeft > 0
                ? (flashLeft % 2 == 0 ? StatusPalette.Offline : Color.FromArgb(120, 34, 18))
                : statusColor;
            // 整条平涂，不再做上暗下亮的渐变：渐变会让上半截退回底色，
            // 在深色桌面上又变回一根黑边，等于没改。亮度压到 0.85 免得太扎眼。
            var fillCol = Color.FromArgb(255,
                (int)(tint.R * 0.85f * dim), (int)(tint.G * 0.85f * dim), (int)(tint.B * 0.85f * dim));
            var sliver = new Rectangle(0, 0, Math.Max(sliverWidth, 2), Height);
            using (var wash = new SolidBrush(fillCol))
            {
                g.FillRectangle(wash, sliver);
            }

            // 外沿留一道白芯：缩到几像素也能看出这是一条有颜色的边，不是窗口边框。
            var coreW = Math.Max(2, sliverWidth - 5);
            var coreTop = Dpi.Px(scale, 13);
            var coreH = Height - coreTop * 2;
            if (signal == Signal.Landing)
            {
                coreH = Math.Max(3, (int)(coreH * progress));
            }
            using var core = new SolidBrush(Color.FromArgb(flashLeft > 0 ? 240 : 150, 255, 255, 255));
            g.FillRectangle(core, sliverWidth - coreW - 1, Height - coreTop - coreH, coreW, coreH);
        }

    }

    /// <summary>
    /// 投放靶：整块翻成浅青，内缩一圈虚线，中间一个向下的箭头。
    /// 折叠态那条 7px 里没有任何空间表达"这里能放东西"，所以拖拽一开始就得把整块让出来，
    /// 用固定的形状告诉用户落点在哪、松手会发生什么。
    /// </summary>
    private void PaintDropTarget(Graphics g, GraphicsPath path)
    {
        var clip = g.Clip;
        g.SetClip(path, CombineMode.Intersect);
        using (var back = new SolidBrush(Color.FromArgb(228, 249, 245)))
        {
            g.FillRectangle(back, ClientRectangle);
        }
        g.Clip = clip;

        var inset = Dpi.Px(scale, 5);
        var box = new Rectangle(inset, inset, Width - inset * 2 - 1, Height - inset * 2 - 1);
        using (var pen = new Pen(Accent, Math.Max(1f, 1.3f * scale)))
        {
            pen.DashStyle = DashStyle.Custom;
            pen.DashPattern = new[] { 3f, 2.2f };
            g.DrawRectangle(pen, box);
        }

        var cx = box.Left + box.Width / 2f;
        var top = box.Top + box.Height * 0.24f;
        var tip = box.Top + box.Height * 0.76f;
        var half = (float)Dpi.Px(scale, 6);
        using var brush = new SolidBrush(Accent);
        using (var stem = new Pen(Accent, Math.Max(2f, 2.4f * scale))
               {
                   StartCap = LineCap.Round,
                   EndCap = LineCap.Round
               })
        {
            g.DrawLine(stem, cx, top, cx, tip - half * 0.9f);
        }
        g.FillPolygon(brush, new[]
        {
            new PointF(cx - half, tip - half),
            new PointF(cx + half, tip - half),
            new PointF(cx, tip)
        });
    }

    /// <summary>
    /// 展开态的进度：开始落盘时整块跳成蓝色，恢复色从底部往上推进，把蓝洗掉。
    /// 推到顶时这块正好等于静息态本身，所以 100% 不存在“跳回原色”的突兀。
    /// </summary>
    private void PaintField(Graphics g, GraphicsPath path)
    {
        if (flashLeft > 0)
        {
            // 失败：整块红闪，和折叠态同频。
            using var bad = new SolidBrush(flashLeft % 2 == 0
                ? Color.FromArgb(224, 122, 110) : Color.FromArgb(248, 205, 199));
            var clip0 = g.Clip;
            g.SetClip(path, CombineMode.Intersect);
            g.FillRectangle(bad, ClientRectangle);
            g.Clip = clip0;
            return;
        }

        if (signal == Signal.Pending)
        {
            // 待领取：不给颜色，只让整块玻璃极慢地亮暗一次，约两秒半一个来回。
            // 用白叠层而不是换色，否则会跟落盘那块蓝混起来。
            var breathe = 0.5f + 0.5f * (float)Math.Sin(phase * 2.6);
            using var layer = new SolidBrush(Color.FromArgb((int)(26 * breathe), 255, 255, 255));
            var clip1 = g.Clip;
            g.SetClip(path, CombineMode.Intersect);
            g.FillRectangle(layer, ClientRectangle);
            g.Clip = clip1;
            return;
        }

        if (signal != Signal.Landing)
        {
            return;
        }

        var progress = Math.Clamp(this.progress, 0f, 1f);
        var clip = g.Clip;
        g.SetClip(path, CombineMode.Intersect);

        if (progress >= 0.999f)
        {
            // 走完就一点都不留，整块就是静息态的那条渐变，避免亚像素残留。
            using var done = new LinearGradientBrush(ClientRectangle, TabBack, TabBackDeep,
                LinearGradientMode.Vertical);
            g.FillRectangle(done, ClientRectangle);
            g.Clip = clip;
            return;
        }

        // 底色：落盘中是这块蓝，带一点点纵向变化，不铺成死平的色块。
        using (var flow = new LinearGradientBrush(ClientRectangle, FlowTop, FlowDeep,
                   LinearGradientMode.Vertical))
        {
            g.FillRectangle(flow, ClientRectangle);
        }
        // 传输中的急促抖动，隔着桌面也能看出它在动。
        var shiver = (int)(14 + 12 * (0.5f + 0.5f * (float)Math.Sin(phase * 22f)));
        using (var pulse = new SolidBrush(Color.FromArgb(shiver, 255, 255, 255)))
        {
            g.FillRectangle(pulse, ClientRectangle);
        }

        // 已恢复区：填的渐变按整块坐标算，所以推到顶时和静息态严丝合缝。
        var top = (int)Math.Round(Height * (1f - progress));
        if (top < Height)
        {
            using (var restored = new LinearGradientBrush(ClientRectangle, TabBack, TabBackDeep,
                       LinearGradientMode.Vertical))
            {
                g.FillRectangle(restored, 0, top, Width, Height - top);
            }
            // 交界只留几像素羽化，不画线——线会让它看着像一根液位标尺。
            var band = Math.Min((int)Math.Round(2.5f * scale), top);
            if (band > 0)
            {
                var bandRect = new Rectangle(0, top - band, Width, band);
                using var fade = new LinearGradientBrush(bandRect, TabBack, TabBackDeep,
                    LinearGradientMode.Vertical);
                fade.InterpolationColors = new ColorBlend
                {
                    Colors = new[] { Color.FromArgb(0, TabBack), Color.FromArgb(255, TabBackDeep) },
                    Positions = new[] { 0f, 1f }
                };
                g.FillRectangle(fade, bandRect);
            }
        }

        g.Clip = clip;
    }

    /// <summary>
    /// 纸面 + 三角拓扑，全部直接画，不再拿托盘图标染色。
    /// 旧的染色路径会把新图标的米白纸整片刷成便签黄——那正好是 ClipHatch 的母题，
    /// 两个程序的悬浮条于是变成同一个东西。现在这张纸就是应用图标本身。
    /// </summary>
    private void DrawGlyph(Graphics g)
    {
        var ox = (float)Dpi.Px(scale, 8);
        var oy = (float)Dpi.Px(scale, 8);
        var u = Dpi.Px(scale, 30) / 30f;

        // 后纸：只露右下一条边，制造叠压厚度。
        using (var back = new SolidBrush(PaperBack))
        {
            g.FillRectangle(back, ox + 3.2f * u, oy + 3.2f * u, 24f * u, 24f * u);
        }

        var px = ox + 1.0f * u;
        var py = oy + 1.0f * u;
        var pw = 25f * u;
        var ph = 25f * u;
        using (var paperPath = RoundedRect(px, py, pw, ph, 2.4f * u))
        using (var fill = new SolidBrush(PaperTint))
        using (var edge = new Pen(PaperStroke, 0.9f * u))
        {
            g.FillPath(fill, paperPath);
            g.DrawPath(edge, paperPath);
        }

        // 右上折角：折过来的纸背深一档，小图上才看得出是折角而不是缺角。
        var fold = 7f * u;
        using (var folded = new SolidBrush(PaperFold))
        {
            g.FillPolygon(folded, new[]
            {
                new PointF(px + pw - fold, py),
                new PointF(px + pw, py),
                new PointF(px + pw, py + fold)
            });
        }

        // 三角拓扑：三点不等边，连起来像一张网，不像警告标志。
        var a = new PointF(ox + 8.2f * u, oy + 10.0f * u);
        var b = new PointF(ox + 20.4f * u, oy + 13.2f * u);
        var c = new PointF(ox + 14.0f * u, oy + 21.8f * u);
        using (var pen = new Pen(Ink, 1.7f * u))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;
            g.DrawLine(pen, a, b);
            g.DrawLine(pen, b, c);
            g.DrawLine(pen, c, a);
        }
        using (var dot = new SolidBrush(Ink))
        {
            var r = 2.05f * u;
            foreach (var pt in new[] { a, b, c })
            {
                g.FillEllipse(dot, pt.X - r, pt.Y - r, r * 2, r * 2);
            }
        }

        // 状态点画在纸面右下角已有的留白里，不占额外尺寸，窗口还是 46×46。
        // 滑出之后读到的事实必须和折叠条完全一致，否则一悬停状态信息就消失，等于两套读法。
        var dotR = 2.3f * u;
        var dotX = ox + 22.6f * u;
        var dotY = oy + 22.6f * u;
        using (var ring = new SolidBrush(Ink))
        {
            g.FillEllipse(ring, dotX - dotR - 1.1f * u, dotY - dotR - 1.1f * u,
                (dotR + 1.1f * u) * 2, (dotR + 1.1f * u) * 2);
        }
        using (var dotFill = new SolidBrush(statusColor))
        {
            g.FillEllipse(dotFill, dotX - dotR, dotY - dotR, dotR * 2, dotR * 2);
        }
    }

    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        var d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
        int x, int y, int cx, int cy, uint flags);

    private static readonly IntPtr HwndTopMost = new(-1);

    /// <summary>
    /// 不改变位置和尺寸，只把自己重新插回最顶层。
    /// 有别的置顶窗口（全屏覆盖层、助手球）覆盖到这条边上时，鼠标事件会全部落到对方身上，
    /// 表现出来就是"鼠标放上去没反应"——低频抢一次 z 序，把这种遮蔽顶回去。
    /// </summary>
    private void RaiseTopMost()
    {
        if (!IsHandleCreated)
        {
            return;
        }
        const uint noMove = 0x0002;
        const uint noSize = 0x0001;
        const uint noActivate = 0x0010;
        SetWindowPos(Handle, HwndTopMost, 0, 0, 0, 0, noMove | noSize | noActivate);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW：不进 Alt+Tab
            parameters.ExStyle |= 0x02000000; // WS_EX_COMPOSITED：减少重绘闪烁
            return parameters;
        }
    }
}
