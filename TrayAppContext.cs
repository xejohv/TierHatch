using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms;

namespace TierHatch;

internal sealed class TrayAppContext : ApplicationContext
{
    private static readonly JsonSerializerOptions MessageJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly NotifyIcon notifyIcon;
    // 刚落盘的文件路径，等用户点那条“已接收”提示时才打开所在目录。
    private string? pendingRevealPath;
    private bool initialSetupPending;
    private readonly ContextMenuStrip trayMenu;
    private readonly ToolStripMenuItem statusItem;
    private readonly ToolStripMenuItem statusActionItem;
    private readonly ToolStripMenuItem dockVisibleItem;
    private readonly ToolStripMenuItem configureItem;
    private readonly ToolStripMenuItem exitItem;

    private readonly Dictionary<string, PendingRowState> pendingOffers = [];

    /// <summary>打了这个标记的菜单项只在右键菜单里出现，不进左键面板。</summary>
    internal const string PanelHiddenTag = "panel-hidden";

    internal static bool IsPanelHidden(ToolStripItem item) => item.Tag as string == PanelHiddenTag;
    internal static readonly Color PeerOnlineColor = Color.FromArgb(24, 158, 88);
    private readonly ToolStripMenuItem inputStatusItem;
    private readonly ToolStripMenuItem inputSharingItem;
    private readonly ToolStripMenuItem keyEventHudItem;
    private KeyEventHudForm? keyEventHud;
    private readonly ToolStripMenuItem controlDeviceItem;
    private readonly ToolStripMenuItem checkForUpdatesItem;
    private readonly Dictionary<string, InputDeviceMenuDevice> inputDevices = [];
    private readonly ToolStripMenuItem launchAtLoginItem;
    private readonly ToolStripMenuItem sleepPreventionItem;
    private readonly ToolStripMenuItem sleepPreventionStatusItem;
    private readonly ToolStripMenuItem lowBatterySleepPreventionItem;
    private readonly Dictionary<SleepPreventionDuration, ToolStripMenuItem> sleepPreventionItems = [];
    private TimePlanForm? timePlanForm;
    private readonly SleepPreventionController sleepPreventionController;
    private readonly System.Windows.Forms.Timer sleepPreventionStatusTimer = new() { Interval = 30_000 };
    private readonly ToolStripMenuItem peersItem;
    private readonly ToolStripMenuItem shareConnectionItem;
    private readonly ToolStripMenuItem importConnectionItem;
    private readonly ToolStripMenuItem aboutItem;
    private readonly ToolStripMenuItem inputSharingToggleItem;
    private readonly ToolStripMenuItem netCheckItem;
    private readonly ToolStripMenuItem screenLayoutItem;
    private readonly ToolStripMenuItem portForwardItem;
    private readonly ToolStripMenuItem transfersItem;
    private readonly ToolStripMenuItem textsItem;
    private readonly ToolStripMenuItem clearAllItem;
    private readonly ToolStripMenuItem exitUiItem;
    private readonly ToolStripMenuItem exitFullItem;
    private DateTime lastShareAt = DateTime.MinValue;
    private readonly FileTransferCoordinator fileTransferCoordinator = new();
    private readonly ClipboardMonitor clipboardMonitor;
    private readonly ScreenLayoutStore screenLayoutStore = new();
    private readonly PortForwardStore portForwardStore = new();
    private readonly PortForwardCoordinator portForwardCoordinator = new();
    private readonly Dictionary<string, PortForwardStatus> localForwardStatuses = [];
    private readonly Dictionary<string, PortForwardStatus> remoteForwardStatuses = [];
    private PortForwardForm? portForwardForm;
    // The device-option list the open dialog's rows were last built from, so presence changes only
    // rebuild the rows (which would discard in-progress edits) when the choices actually changed.
    private string portForwardFormDeviceSignature = "";
    private readonly InputSharingCoordinator inputCoordinator;
    private readonly WinUpdateController updateController;
    private readonly object inputCoordinatorLock = new();
    private readonly SynchronizationContext uiContext;
    private readonly Icon trayIcon;
    private readonly EasyTierController easyTier;
    private ShellForm? shellForm;
    private DockTabForm? dockTab;
    private readonly List<ClipboardHistoryEntry> history = [];
    private readonly Dictionary<Guid, Image> historyThumbnails = [];
    private ScreenLayoutForm? screenLayoutForm;

    private AppConfig config;
    private ISyncTransport? transport;
    private int peerCount;
    private bool pendingInputConfigSync;
    private string status = AppText.Text("status.stopped");
    private readonly System.Windows.Forms.Timer presenceTimer;
    private DateTimeOffset lastCursorBroadcastAt = DateTimeOffset.MinValue;
    private string? lastCursorBroadcastScreenId;
    private double lastCursorBroadcastX;
    private double lastCursorBroadcastY;
    private readonly Dictionary<string, DateTimeOffset> lastCursorMessageAt = [];
    private static readonly TimeSpan PresenceStaleTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CursorBroadcastInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CursorReceiveInterval = TimeSpan.FromMilliseconds(125);
    private const double CursorBroadcastMinDelta = 0.0025;
    private bool isLocalLayoutWindowOpen;
    private readonly HashSet<string> layoutWatchers = [];
    private System.Windows.Forms.Timer? cursorReportTimer;
    private const int CursorReportIntervalMs = 33;

    /// <summary>面板「文件」栏的一行：本机发出的和対端发来的都记在这里。</summary>
    private sealed class PendingRowState
    {
        public required string Title { get; set; }
        public string Detail { get; set; } = "";
        public string Direction { get; set; } = "down";
        public int Percent { get; set; }
        public bool Started { get; set; }
        public bool Paused { get; set; }
        public bool Completed { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }

    private sealed class InputDeviceMenuDevice
    {
        public string Id { get; init; } = "";
        public string? Name { get; init; }
        public string? Address { get; init; }
        public string? Role { get; init; }
        public bool? InputEnabled { get; init; }
        public DateTimeOffset LastSeen { get; init; } = DateTimeOffset.UtcNow;

        public string BaseTitle
        {
            get
            {
                var name = string.IsNullOrWhiteSpace(Name) ? AppText.Text("device.unknown") : Name!;
                return string.IsNullOrWhiteSpace(Address) ? name : $"{name} ({Address})";
            }
        }

        public string Title
        {
            get
            {
                var status = InputEnabled is null
                    ? AppText.Text("state.unknown")
                    : InputEnabled.Value ? AppText.Text("state.enabled") : AppText.Text("state.disabled");
                return AppText.Format("device.titleStatus", BaseTitle, status);
            }
        }
    }

    public TrayAppContext()
    {
        uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        sleepPreventionController = new SleepPreventionController(uiContext);
        initialSetupPending = !ConfigStore.HasSavedConfiguration;
        config = ConfigStore.Load();
        RepairLaunchAtLoginPath();

        statusItem = new ToolStripMenuItem(AppText.Format("status.prefix", status)) { Enabled = false };
        statusItem.Tag = PanelHiddenTag;
        statusActionItem = new ToolStripMenuItem(AppText.Text("menu.completeSetup"), null, (_, _) => HandleStatusAction());
        dockVisibleItem = new ToolStripMenuItem(AppText.Text("menu.showDock"), null, (_, _) => ToggleDockVisible());
        dockVisibleItem.Tag = PanelHiddenTag;
        inputStatusItem = new ToolStripMenuItem(AppText.Text("input.off")) { Enabled = false };
        inputSharingToggleItem = new ToolStripMenuItem(AppText.Text("menu.enableInputSharing"), null, (_, _) => ToggleInputSharing());
        inputSharingItem = new ToolStripMenuItem(AppText.Text("menu.inputSharing"));
        inputSharingItem.DropDownItems.Add(inputSharingToggleItem);
        keyEventHudItem = new ToolStripMenuItem(AppText.Text("menu.keyEventHUD"), null, (_, _) => ToggleKeyEventHud());
        inputSharingItem.DropDownItems.Add(new ToolStripSeparator());
        inputSharingItem.DropDownItems.Add(keyEventHudItem);
        controlDeviceItem = new ToolStripMenuItem(AppText.Text("menu.controlDevice"));
        // 控制设备、按键浮层只在输入共享开着的时候才有意义，关掉就一起收起来。
        inputSharingItem.DropDownItems.Add(controlDeviceItem);
        launchAtLoginItem = new ToolStripMenuItem(AppText.Text("menu.launchAtLogin"), null, (_, _) => ToggleLaunchAtLogin());
        sleepPreventionItem = new ToolStripMenuItem(AppText.Text("menu.preventSystemSleep"));
        sleepPreventionStatusItem = new ToolStripMenuItem(AppText.Text("sleep.statusOff")) { Enabled = false };
        lowBatterySleepPreventionItem = new ToolStripMenuItem(
            AppText.Text("sleep.disableBelow20OnBattery"),
            null,
            (_, _) => ToggleLowBatterySleepPreventionGuard());
        configureItem = new ToolStripMenuItem(AppText.Text("menu.configure"), null, (_, _) => ShowConfiguration());
        configureItem.Tag = PanelHiddenTag;
        exitItem = new ToolStripMenuItem(AppText.Text("menu.exit"), null, (_, _) => ExitThread());
        exitUiItem = new ToolStripMenuItem(AppText.Text("menu.exitUi"), null, (_, _) => HideDockTab());
        exitFullItem = new ToolStripMenuItem(AppText.Text("menu.exitFull"), null, (_, _) => RequestExit());
        exitUiItem.Tag = PanelHiddenTag;
        exitFullItem.Tag = PanelHiddenTag;
        netCheckItem = new ToolStripMenuItem(AppText.Text("menu.netSelfCheck"), null, async (_, _) => await RunNetSelfCheckAsync());
        // 这两块窗体早就在，只是一直没有地方能打开它们。
        screenLayoutItem = new ToolStripMenuItem(AppText.Text("menu.screenLayout"), null, (_, _) => ShowScreenLayout());
        portForwardItem = new ToolStripMenuItem(AppText.Text("menu.portForward"), null, (_, _) => ShowPortForward());
        transfersItem = new ToolStripMenuItem(AppText.Text("menu.transfersCount"));
        textsItem = new ToolStripMenuItem(AppText.Text("menu.recentTexts"));
        clearAllItem = new ToolStripMenuItem(AppText.Text("menu.clearAll"), null, (_, _) => ClearEverything());
        aboutItem = new ToolStripMenuItem(AppText.Format("menu.about", AppVersion()), null, (_, _) => ShowAbout());
        exitItem.Tag = PanelHiddenTag;
        peersItem = new ToolStripMenuItem(AppText.Text("menu.peers"));
        shareConnectionItem = new ToolStripMenuItem(AppText.Text("menu.shareConnection"), null, (_, _) => ShareConnection());
        shareConnectionItem.Tag = PanelHiddenTag;
        importConnectionItem = new ToolStripMenuItem(AppText.Text("menu.importConnection"), null, (_, _) => ImportConnection());
        importConnectionItem.Tag = PanelHiddenTag;
        Diag.Write("stage: before tray icon");
        trayIcon = LoadTrayIcon();
        Diag.Write("stage: tray icon ok");
        Diag.Write("stage: before easytier controller");
        easyTier = new EasyTierController();
        Diag.Write("stage: easytier controller ok");
        inputCoordinator = new InputSharingCoordinator(config.DeviceId, screenLayoutStore);
        updateController = new WinUpdateController(trayIcon, CloseForUpdate);
        checkForUpdatesItem = new ToolStripMenuItem(AppText.Text("menu.checkForUpdates"), null, (_, _) => updateController.CheckForUpdates());
        Diag.Write("stage: before build menu");
        trayMenu = BuildMenu();
        Diag.Write("stage: menu ok");
        // 设备行是绿字，系统默认的蓝底会把绿字压没；只给这些行换淡绿底，别的菜单项照旧。
        trayMenu.Renderer = new PeerRowRenderer();
        // 菜单收起来就放开悬浮条的收起判定，否则它一直停在展开态。
        trayMenu.Closed += (_, _) => dockTab?.SetMenuOpen(false);

        // 窗口可见时系统会渲染这个通知区域图标：右下角有图标，点一下就把面板叫回来。
        notifyIcon = new NotifyIcon
        {
            Icon = trayIcon,
            Text = AppText.Text("app.name"),
            Visible = true,
            ContextMenuStrip = trayMenu
        };
        Diag.Write("stage: notify icon ok");
        notifyIcon.MouseUp += OnNotifyIconMouseUp;
        notifyIcon.BalloonTipClicked += (_, _) => RevealPendingReceived();

        Diag.Write("stage: before clipboard monitor");
        clipboardMonitor = new ClipboardMonitor();
        Diag.Write("stage: clipboard ok");
        ApplyStorageSettings();
        clipboardMonitor.LocalContentChanged += content => Publish(content);
        clipboardMonitor.LocalSkipped += reason => OnUi(() =>
        {
            status = reason;
            UpdateMenu();
        });
        // Deliberately NOT marshaled to the UI thread: input messages originate on the hook
        // thread and its flush timers, and encrypt+send is thread-safe. Hopping through the UI
        // thread would queue realtime mouse moves behind clipboard polls and menu rebuilds.
        inputCoordinator.MessageReady += message => PublishInput(message);
        inputCoordinator.StatusChanged += text => OnUi(() => inputStatusItem.Text = text);
        inputCoordinator.LocalPhysicalInput += () => OnUi(HandleLocalPhysicalMouseActivity);
        // Like input, tunnel traffic is sent straight from the coordinator's worker threads;
        // encrypt+send is thread-safe and must not queue behind UI-thread work.
        portForwardCoordinator.MessageReady += message => PublishTunnel(message);
        portForwardCoordinator.DataReady += PublishTunnelDataAsync;
        fileTransferCoordinator.ChunkReady += PublishFileChunk;
        portForwardCoordinator.StatusChanged += text => OnUi(() =>
        {
            status = text;
            UpdateMenu();
        });
        portForwardCoordinator.StatusesChanged += statuses => OnUi(() => HandleLocalForwardStatuses(statuses));

        // File-transfer chunks are sent straight from the coordinator's lock, like tunnel data;
        // encrypt+send is thread-safe. Status/completion touch the UI, so those hop threads.
        fileTransferCoordinator.Configure(config.DeviceId);
        fileTransferCoordinator.MessageReady += message =>
        {
            Diag.Write($"file tx kind={message.Kind} target='{message.Target}' transfer={message.TransferId}");
            _ = SendEncrypted(message, realtime: true, routedTo: message.Target);
        };
        fileTransferCoordinator.StatusChanged += text => OnUi(() =>
        {
            status = text;
            UpdateMenu();
        });
        fileTransferCoordinator.FilesReceived += (paths, totalBytes) => OnUi(() =>
        {
            deliveredPaths = paths.Where(path => File.Exists(path) || Directory.Exists(path)).ToArray();
            receivePercent = -1;
            RefreshDockSignal();
            if (paths.Count == 1 && paths[0].EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(paths[0]).StartsWith("clipboard-", StringComparison.OrdinalIgnoreCase))
            {
                if (clipboardMonitor.ApplyReceivedImageFile(paths[0]))
                {
                    status = AppText.Text("status.filesReceived");
                    UpdateMenu();
                    return;
                }
            }
            clipboardMonitor.ApplyReceivedFilePaths(paths);
            status = AppText.Text("status.filesReceived");
            UpdateMenu();
            pendingRevealPath = paths.Count > 0 ? paths[0] : null;
            notifyIcon.ShowBalloonTip(5000, AppText.Text("app.name"), AppText.Text("status.filesReceivedRevealHint"), ToolTipIcon.Info);
        });
        fileTransferCoordinator.OfferReceived += offer => OnUi(() =>
        {
            var title = FileRowTitle(offer.Files);
            var row = new PendingRowState
            {
                Title = title,
                Detail = $"{FormatBytes(offer.TotalBytes)} · 点文件名开始接收",
                Direction = "down",
                Percent = 0
            };
            PruneFileRows();
            pendingOffers[offer.TransferId] = row;
            status = AppText.Format("status.filesOffered", FormatBytes(offer.TotalBytes), offer.Files.Count);
            UpdateMenu();
            pendingRevealPath = null;
            notifyIcon.ShowBalloonTip(5000, AppText.Text("app.name"), title, ToolTipIcon.Info);
            shellForm?.RefreshView();
        });
        fileTransferCoordinator.ReceiveProgress += (transferId, percent) => OnUi(() =>
        {
            receivePercent = percent;
            RefreshDockSignal();
            if (!pendingOffers.TryGetValue(transferId, out var row) || row.Completed)
            {
                return;
            }
            row.Percent = percent;
            row.Started = true;
            shellForm?.SetProgress(transferId, percent);
        });
        fileTransferCoordinator.SlotFailed += reason => OnUi(() =>
        {
            dockTab.FlashFailure();
            status = AppText.Format("status.fileTransferFailed", reason);
            UpdateMenu();
            notifyIcon.ShowBalloonTip(5000, AppText.Text("app.name"), status, ToolTipIcon.Warning);
        });
        fileTransferCoordinator.TransferCompleted += (transferId, paths, totalBytes) => OnUi(() =>
        {
            // 收完即从「文件」栏消失，不占位。
            if (pendingOffers.Remove(transferId))
            {
                shellForm?.RefreshView();
            }
        });
        fileTransferCoordinator.OfferWithdrawn += transferId => OnUi(() =>
        {
            if (pendingOffers.Remove(transferId))
            {
                shellForm?.RefreshView();
            }
        });
        fileTransferCoordinator.SendProgress += percent => OnUi(() =>
        {
            sendPercent = percent;
            RefreshDockSignal();
        });
        fileTransferCoordinator.OutgoingFinished += transferId => OnUi(() =>
        {
            sendPercent = -1;
            RefreshDockSignal();
            // 对端收完了，本机"已发出"那一行也一起收掉。
            if (pendingOffers.Remove("out-" + transferId))
            {
                shellForm?.RefreshView();
            }
        });

        clipboardMonitor.LocalFilesChanged += paths => OnUi(() =>
        {
            Diag.Write($"local files detected count={paths.Count} first={System.IO.Path.GetFileName(paths[0])}");
            if (transport is null)
            {
                RestartTransport();
            }
            if (transport is null)
            {
                return;
            }
            // 文件不再自动同步：复制文件只在本机剪贴板里待着，
            // 要送到别的机器必须显式投送（拖到悬浮条选设备）。
        });

        // Periodically re-broadcasts our own hello (so peers keep our LastSeen fresh even when we
        // have nothing else to send) and prunes any peer we haven't heard from in a while -
        // otherwise a disconnected device's menu entry would linger forever, since nothing else
        // ever removes it. Its screen layout entries are deliberately NOT touched here - see
        // RemoveKnownDevice.
        presenceTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        presenceTimer.Tick += (_, _) =>
        {
            // Keep our own screens registered (covers monitor hot-plug and display
            // rearrangement) before the hello advertises them.
            RegisterLocalScreen();
            SendInputHello();
            PruneStaleDevices();
            easyTier.Refresh();
        };

        sleepPreventionController.Expired += () =>
        {
            config.SleepPreventionDuration = SleepPreventionDuration.Disabled;
            config.SleepPreventionUntil = null;
            ConfigStore.Save(config);
            UpdateMenu();
        };
        sleepPreventionController.Failure += ShowSleepPreventionError;
        sleepPreventionController.StateChanged += UpdateMenu;
        sleepPreventionStatusTimer.Tick += (_, _) => UpdateSleepPreventionStatus();
        sleepPreventionStatusTimer.Start();
        bool savedSleepPreventionExpired;
        try
        {
            sleepPreventionController.SetLowBatteryGuardEnabled(
                config.DisableSleepPreventionBelow20PercentOnBattery);
            savedSleepPreventionExpired = sleepPreventionController.Restore(
                config.SleepPreventionDuration,
                config.SleepPreventionUntil,
                SleepTimePlan.FromStorageValue(config.SleepPreventionTimePlan));
        }
        catch (Exception ex)
        {
            ShowSleepPreventionError(ex);
            savedSleepPreventionExpired = false;
        }
        if (savedSleepPreventionExpired)
        {
            config.SleepPreventionDuration = SleepPreventionDuration.Disabled;
            config.SleepPreventionUntil = null;
            ConfigStore.Save(config);
        }
        UpdateMenu();

        // 主入口是通知区域图标：启动时静默驻留，左键点图标才展开面板。
        // 注意不能挂到 ApplicationContext.MainForm，否则 Run 时会自动把面板显示出来。
        shellForm = new ShellForm(trayMenu, trayIcon)
        {
            TextProvider = () => history
                .Where(entry => entry.Content.Kind == "text")
                .Take(5)
                .Select(entry => new PanelTextRow
                {
                    Id = entry.Id,
                    Title = TextPreview(entry.Content.Text),
                    Time = entry.CreatedAt.ToLocalTime().ToString("HH:mm")
                })
                .ToList(),
            FileProvider = () => pendingOffers
                .OrderByDescending(pair => pair.Value.CreatedAt)
                .Take(5)
                .Select(pair => new PanelFileRow
                {
                    Id = pair.Key,
                    Title = pair.Value.Title,
                    Detail = pair.Value.Detail,
                    Direction = pair.Value.Direction,
                    Kind = Path.GetExtension(pair.Value.Title).TrimStart('.').ToLowerInvariant(),
                    Percent = pair.Value.Percent,
                    Started = pair.Value.Started,
                    Paused = pair.Value.Paused,
                    Completed = pair.Value.Completed
                })
                .ToList()
        };
        shellForm.CopyText += id =>
        {
            UseHistoryItem(id);
            shellForm?.RefreshView();
        };
        shellForm.AcceptFile += transferId =>
        {
            if (pendingOffers.TryGetValue(transferId, out var row) && !row.Started)
            {
                row.Started = true;
                row.Paused = false;
                row.Percent = 1;
                row.Detail = "正在接收…";
                fileTransferCoordinator.AcceptOffer(transferId);
                shellForm?.RefreshView();
            }
        };
        shellForm.ToggleFilePause += transferId =>
        {
            if (!pendingOffers.TryGetValue(transferId, out var row) || !row.Started || row.Completed)
            {
                return;
            }
            row.Paused = !row.Paused;
            if (row.Paused)
            {
                fileTransferCoordinator.PauseIncoming(transferId);
                row.Detail = "已暂停 · 点文件名继续";
            }
            else
            {
                fileTransferCoordinator.ResumeIncoming(transferId);
                row.Detail = "正在接收…";
            }
            shellForm?.RefreshView();
        };
        shellForm.CancelFile += transferId =>
        {
            fileTransferCoordinator.CancelIncoming(transferId);
            pendingOffers.Remove(transferId);
            shellForm?.RefreshView();
        };
        shellForm.ClearAll += () =>
        {
            // 三件事一起做：系统剪贴板、面板上的记录、所有还没接收/进行中的传输。
            // 顺序上先撤传输再清列表，避免撤销回调里再往已清空的字典写行。
            fileTransferCoordinator.ClearAllTransfers();
            pendingOffers.Clear();
            history.Clear();
            PruneHistoryThumbnails();
            clipboardMonitor.ClearClipboard();
            status = AppText.Text("status.cleared");
            UpdateMenu();
            shellForm?.RefreshView();
        };
        // 建好句柄但不显示，这样后台刷新还能 Invoke 回 UI 线程。
        Diag.Write("stage: before shell form");
        _ = shellForm.Handle;
        Diag.Write("stage: shell form ok");
        Diag.Write("stage: before dock tab");
        dockTab = new DockTabForm();
        Diag.Write("stage: dock tab ok");
        // 左键只有一件事：领取。没有待领取时什么也不做，绝不退化成"打开某某"。
        dockTab.Claim += () => ClaimDelivered();
        // 拖到边上：先在指针处列出设备，选定哪台就往哪台投，不再广播给所有人。
        dockTab.Dropped += paths => ShowTransferTargets(paths);
        // 悬浮条右键就地弹托盘菜单：同一套菜单、同一份勾选状态，不另维护一份精简版。
        dockTab.ContextMenuRequested += point => ShowDockMenu(point);
        ApplyDockVisibility();
        ListenForActivate();
        easyTier.Anchor = shellForm;
        easyTier.StateChanged += () => shellForm.RefreshView();
        // TierHatch 自己托管 easytier-core：开机后把子进程拉起来，不需要系统服务。
        easyTier.EnsureBackendNow();
        easyTier.Refresh();

        clipboardMonitor.Start();
        RegisterLocalScreen();
        inputCoordinator.Start();
        UpdateInputCoordinator();
        RestartTransport();
        presenceTimer.Start();
        if (initialSetupPending)
        {
            Application.Idle += ShowInitialSetupWhenIdle;
        }
    }

    private void ShowInitialSetupWhenIdle(object? sender, EventArgs e)
    {
        Application.Idle -= ShowInitialSetupWhenIdle;
        if (!initialSetupPending)
        {
            return;
        }
        initialSetupPending = false;
        ShowConfiguration(firstRun: true);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            presenceTimer.Stop();
            presenceTimer.Dispose();
            cursorReportTimer?.Stop();
            cursorReportTimer?.Dispose();
            transport?.Dispose();
            updateController.Dispose();
            fileTransferCoordinator.Dispose();
            portForwardCoordinator.Dispose();
            portForwardForm?.Dispose();
            inputCoordinator.Dispose();
            clipboardMonitor.Dispose();
            notifyIcon.Dispose();
            trayMenu.Dispose();
            trayIcon.Dispose();
            screenLayoutForm?.Dispose();
            timePlanForm?.Dispose();
            sleepPreventionStatusTimer.Stop();
            sleepPreventionStatusTimer.Dispose();
            sleepPreventionController.Dispose();
        }

        base.Dispose(disposing);
    }

    private void PruneStaleDevices()
    {
        var cutoff = DateTimeOffset.UtcNow - PresenceStaleTimeout;
        var staleIds = inputDevices.Values.Where(d => d.LastSeen < cutoff).Select(d => d.Id).ToList();
        if (staleIds.Count == 0)
        {
            return;
        }

        foreach (var staleId in staleIds)
        {
            RemoveKnownDevice(staleId);
        }

        UpdateCursorReporting();
        UpdateMenu();
        UpdateInputCoordinator();
        RefreshScreenLayoutFormIfVisible();
    }

    /// Forgets everything we knew about one peer device's *live presence*: its menu entry and
    /// layout-watch state. Deliberately does NOT touch screenLayoutStore - a device going offline
    /// (whether it quit, restarted, or just dropped its connection momentarily) shouldn't erase the
    /// position the user dragged it to. Screens for offline devices stay in the layout, drawn as
    /// disconnected, until the user explicitly forgets them (see ForgetDevice). The user's chosen
    /// ControlDeviceId is likewise kept: a restarting control device must get control back when it
    /// returns, and (on a server) clearing it here would make hellos broadcast this device as the
    /// controller, permanently reassigning control on every peer. Only ForgetDevice drops it.
    private void RemoveKnownDevice(string staleId)
    {
        inputDevices.Remove(staleId);
        layoutWatchers.Remove(staleId);
    }

    /// Called the moment the last remaining peer disconnects. At that point we know with certainty
    /// every other device we'd been tracking is gone, so we can mark them offline immediately
    /// instead of waiting for the slower staleness sweep (PruneStaleDevices) to notice one-by-one.
    private void ClearAllKnownPeers()
    {
        if (inputDevices.Count == 0)
        {
            return;
        }
        foreach (var staleId in inputDevices.Keys.ToList())
        {
            RemoveKnownDevice(staleId);
        }

        UpdateCursorReporting();
        UpdateMenu();
        UpdateInputCoordinator();
        RefreshScreenLayoutFormIfVisible();
    }

    /// Explicitly and permanently drops a device's saved screens from the shared layout - the only
    /// path that should ever delete layout entries (offline devices are kept, just drawn as
    /// disconnected). Triggered from the layout window's right-click "Forget This Device" menu, and
    /// only offered there for devices that are currently offline.
    private void ForgetDevice(string id)
    {
        if (id == config.DeviceId)
        {
            return;
        }
        RemoveKnownDevice(id);
        if (config.ControlDeviceId == id)
        {
            config.ControlDeviceId = null;
            ConfigStore.Save(config);
            UpdateInputCoordinator();
            SyncInputConfig();
        }
        var changed = screenLayoutStore.Remove(id);
        UpdateMenu();
        if (changed)
        {
            RefreshScreenLayoutFormIfVisible();
        }
        if (config.Mode == SyncMode.Server)
        {
            if (changed)
            {
                BroadcastLayout();
            }
        }
        else
        {
            SendLayoutForgetRequest(id);
        }
    }

    private ContextMenuStrip BuildMenu()
    {
        var menu = new ContextMenuStrip();
        // 左键面板不再复述 EasyTier 状态：那一整组只在右键菜单里出现。
        easyTier.Menu.Tag = PanelHiddenTag;
        // 顺序按看的频率排：先状态和设备（瞄一眼就知道谁在、能不能用），再连接层，
        // 然后才是同步开关与连接串，最后一组是窗口与程序本身。
        menu.Items.Add(statusItem);
        menu.Items.Add(peersItem);
        menu.Items.Add(statusActionItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(easyTier.Menu);
        menu.Items.Add(screenLayoutItem);
        menu.Items.Add(portForwardItem);
        menu.Items.Add(netCheckItem);
        menu.Items.Add(new ToolStripSeparator());
        // 服务端：显示地址端口密码并一键复制；客户端：一键导入这串信息。
        menu.Items.Add(shareConnectionItem);
        menu.Items.Add(importConnectionItem);
        // 眼下要处理的东西：最近复制过的文本、一键清空。没有内容时这两项自己藏起来。
        menu.Items.Add(transfersItem);
        menu.Items.Add(textsItem);
        menu.Items.Add(clearAllItem);
        menu.Items.Add(new ToolStripSeparator());
        // 这台机器自己的行为。
        menu.Items.Add(inputSharingItem);
        menu.Items.Add(sleepPreventionItem);
        menu.Items.Add(launchAtLoginItem);
        menu.Items.Add(new ToolStripSeparator());
        // 界面与程序本身。
        menu.Items.Add(dockVisibleItem);
        menu.Items.Add(configureItem);
        menu.Items.Add(aboutItem);
        menu.Items.Add(checkForUpdatesItem);
        menu.Items.Add(new ToolStripSeparator());
        // 退出分两种：收起界面但继续跑，还是真的停掉。
        menu.Items.Add(exitItem);
        exitItem.DropDownItems.Add(exitUiItem);
        exitItem.DropDownItems.Add(exitFullItem);
        return menu;
    }

    private void ListenForActivate()
    {
        try
        {
            var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\TierHatch.Activate");
            Task.Run(() =>
            {
                while (true)
                {
                    if (!activateEvent.WaitOne())
                    {
                        continue;
                    }

                    uiContext.Post(_ => ClaimDelivered(), null);
                }
            });
        }
        catch
        {
        }
    }

    /// <summary>
    /// 悬浮条的显隐：面板占用右缘时让位，其它时候只看用户有没有在菜单里关掉它。
    /// 关掉后托盘图标还在，右键「显示悬浮窗」能再叫回来。
    /// </summary>
    private void ApplyDockVisibility()
    {
        if (dockTab is null || shellForm is null)
        {
            return;
        }
        var show = !config.HideDockTab;
        if (show && !dockTab.Visible)
        {
            dockTab.Show();
        }
        else if (!show && dockTab.Visible)
        {
            dockTab.Visible = false;
        }
    }

    private void ToggleDockVisible()
    {
        config.HideDockTab = !config.HideDockTab;
        ConfigStore.Save(config);
        ApplyDockVisibility();
        UpdateMenu();
    }

    /// <summary>悬浮条右键：就地弹托盘菜单，省得为了点一下设置先跑去通知区域找图标。</summary>
    private void ShowDockMenu(Point screenPoint)
    {
        if (dockTab is null)
        {
            return;
        }
        if (trayMenu.Visible)
        {
            trayMenu.Close();
            return;
        }
        UpdateMenu();
        dockTab.SetMenuOpen(true);
        // 悬浮条贴在屏幕最右侧，菜单若从点击点向右下展开就整块落到屏幕外——
        // 表现是"右键没反应"。这里先按菜单实际尺寸把它压回工作区内再显示。
        var area = Screen.FromPoint(screenPoint).WorkingArea;
        var size = trayMenu.PreferredSize;
        var menuX = Math.Min(screenPoint.X, area.Right - size.Width - 4);
        var menuY = Math.Min(screenPoint.Y, area.Bottom - size.Height - 4);
        menuX = Math.Max(area.Left + 4, menuX);
        menuY = Math.Max(area.Top + 4, menuY);
        try
        {
            trayMenu.Show(dockTab, dockTab.PointToClient(new Point(menuX, menuY)));
        }
        catch (ObjectDisposedException)
        {
            dockTab.SetMenuOpen(false);
        }
    }

    /// <summary>把面板叫出来：托盘左键、桌面图标再点一次，都走这里。</summary>
    private void ShowPanel()
    {
        if (shellForm is null || shellForm.IsDisposed)
        {
            return;
        }

        if (shellForm.Visible && shellForm.IsClosing)
        {
            shellForm.CancelClosing();
            shellForm.Activate();
            return;
        }

        if (!shellForm.Visible)
        {
            // 先收悬浮条再抓玻璃底图。悬浮条正好落在面板要覆盖的位置，
            // 不先藏起来会在磨砂底上留一块深色残影。
            if (dockTab is { Visible: true })
            {
                dockTab.Visible = false;
                System.Threading.Thread.Sleep(120);
            }
        }

        shellForm.WindowState = FormWindowState.Normal;
        // 从屏幕右缘滑入，末段过冲几像素再吸住；换过显示器时 ClampToWorkingArea 由它内部兜住。
        shellForm.ShowSliding();
        shellForm.Activate();
    }

    // 接收完成后只弹一条提示，用户点这条提示才把资源管理器摆到文件所在目录，
    // 免得每次传文件都被一个系统窗口打断。单文件 /select 高亮，多文件直接开目录
    // （explorer 的 /select 只认一个目标）。
    private void RevealPendingReceived()
    {
        var path = pendingRevealPath;
        pendingRevealPath = null;
        if (path is null)
        {
            return;
        }

        try
        {
            var arguments = File.Exists(path)
                ? "/select,\"" + path + "\""
                : "\"" + (Path.GetDirectoryName(path) ?? path) + "\"";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", arguments)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // 资源管理器拉不起来不影响接收本身
        }

        shellForm?.Hide();
    }

    private void OnNotifyIconMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button is not (MouseButtons.Left or MouseButtons.Right))
        {
            return;
        }

        // 托盘左键和悬浮条左键做同一件事：领取眼前那一条。右键才弹菜单。
        if (e.Button == MouseButtons.Left)
        {
            ClaimDelivered();
            return;
        }

        UpdateMenu();
        if (!trayMenu.Visible)
        {
            trayMenu.Show(Cursor.Position);
        }
    }

    private static Icon LoadTrayIcon()
    {
        // 优先用嵌入资源。此前只按磁盘路径找 Assets\tierhatch.ico，安装包把这个文件
        // 落在了安装根目录，File.Exists 恒为 false，托盘一直显示的是系统默认图标。
        var stream = typeof(TrayAppContext).Assembly
            .GetManifestResourceStream("TierHatch.Assets.dock.ico");
        if (stream is not null)
        {
            try { return new Icon(stream); }
            catch (ArgumentException) { /* 资源损坏时继续走磁盘兜底 */ }
        }

        // 兜底按文件找。安装器放 Assets 子目录，早期版本放在根目录，两种位置都认。
        foreach (var candidate in new[]
                 {
                     Path.Combine(AppContext.BaseDirectory, "Assets", "tierhatch.ico"),
                     Path.Combine(AppContext.BaseDirectory, "tierhatch.ico"),
                 })
        {
            if (File.Exists(candidate))
            {
                return new Icon(candidate);
            }
        }

        return SystemIcons.Application;
    }

    private static void OpenProjectHomepage()
    {
        // UseShellExecute is required to open a URL in the default browser on .NET Core+.
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://clipboardsync.fuzhuo.me")
        {
            UseShellExecute = true
        });
    }

    private static void OpenFeedbackEmail()
    {
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mailto:qiudaomao@gmail.com?subject=Clipboard%20Sync%20Feedback")
        {
            UseShellExecute = true
        });
    }

    /// <summary>程序版本。InformationalVersion 带「+commit」后缀，界面上不显示那一段。</summary>
    internal static string AppVersion()
    {
        var version = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (string.IsNullOrWhiteSpace(version))
        {
            version = Application.ProductVersion;
        }

        var plus = version.IndexOf('+');
        return plus > 0 ? version[..plus] : version;
    }

    private void ShowAbout()
    {
        using var form = new AboutForm();
        form.ShowDialog(dockTab ?? (IWin32Window?)null);
    }

    private int addressLogCount;

    /// <summary>判断地址是否落在 EasyTier 虚拟网段里，而不是局域网地址。</summary>
    private bool IsOverlayAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        var subnet = easyTier.Config.Subnet;
        if (string.IsNullOrWhiteSpace(subnet))
        {
            return false;
        }

        var dot = subnet.LastIndexOf('.');
        if (dot <= 0)
        {
            return false;
        }

        return address.StartsWith(subnet[..(dot + 1)], StringComparison.Ordinal);
    }

    /// <summary>由对端地址推出本机地址：主机位加一，撞到边界就回退一位。</summary>
    private static string NextIpv4(string peerIp)
    {
        var parts = (peerIp ?? "").Split('.');
        if (parts.Length != 4 || !int.TryParse(parts[3], out var last))
        {
            return "";
        }

        var next = last >= 250 ? Math.Max(2, last - 1) : last + 1;
        if (next == last)
        {
            return "";
        }

        return $"{parts[0]}.{parts[1]}.{parts[2]}.{next}";
    }

    private void UpdateMenu()
    {
        // 菜单刷新被传输层的状态回调直接调用，而那时正处在连接循环的任务里：
        // 这里抛任何异常都会顺着调用栈把循环一起带走，之后既不连也不重试。
        // 菜单刷新失败是小事，断线重试必须活着，所以在这一层收口。
        try
        {
            UpdateMenuCore();
        }
        catch (Exception ex)
        {
            Diag.Write($"menu update failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void UpdateMenuCore()
    {
        // 服务器模式下面板要显示的是"别的设备该填的地址"：优先用虚拟网段的 Host。
        NetworkAddress.SetPreferredHost(
            config.Mode == SyncMode.Server && IsOverlayAddress(config.Host)
                ? config.Host
                : easyTier.SelfIp);
        if (addressLogCount < 30)
        {
            addressLogCount++;
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tierhatch-address.log"),
                    $"#{addressLogCount} selfIp=[{easyTier.SelfIp}] server=[{NetworkAddress.ServerAddress(config.Port)}] status=[{status}]\r\n");
            }
            catch
            {
            }
        }

        // 服务器地址会变（先内网、EasyTier 起来后才有虚拟网段地址）：每轮刷新把旧地址纠正过来。
        if (config.Mode == SyncMode.Server && status.Contains(":" + config.Port, StringComparison.Ordinal))
        {
            try
            {
                var before = status;
                status = System.Text.RegularExpressions.Regex.Replace(
                    status,
                    @"\d{1,3}(?:\.\d{1,3}){3}:" + config.Port,
                    NetworkAddress.ServerAddress(config.Port));
            }
            catch
            {
                // 文本修正失败不影响状态显示。
            }
        }

        var needsSetup = !CanStartTransport(config);
        var statusSymbol = needsSetup ? "⚠" : peerCount > 0 ? "●" : transport is null ? "○" : "◌";
        // 彩色圆点：绿=在线、黄=重试中、红=断开/未就绪。
        // 和悬浮条同一支色，只压暗一档给浅底文字用。
        statusItem.ForeColor = StatusPalette.AsText(needsSetup || transport is null
            ? StatusPalette.Offline
            : peerCount > 0 ? StatusPalette.Online : StatusPalette.Connecting);
        statusItem.Enabled = true;
        statusItem.Text = $"● {AppText.Format("status.prefix", status)}";
        dockTab?.SetStatus(needsSetup || transport is null ? false : peerCount > 0 ? true : null);
        var tooltip = $"{AppText.Text("app.name")} v{AppVersion()}: {status}";
        notifyIcon.Text = tooltip.Length <= 63 ? tooltip : tooltip[..63];
        dockVisibleItem.Checked = !config.HideDockTab;
        statusActionItem.Visible = needsSetup || transport is null;
        statusActionItem.Text = AppText.Text(needsSetup ? "menu.completeSetup" : "menu.reconnect");

        // 服务端给出可直接复制的连接串，客户端只需要粘一下。
        var isServerMode = config.Mode == SyncMode.Server;
        shareConnectionItem.Visible = isServerMode;
        importConnectionItem.Visible = !isServerMode;
        if (isServerMode)
        {
            shareConnectionItem.Text = AppText.Text(
                DateTime.UtcNow - lastShareAt < TimeSpan.FromSeconds(4)
                    ? "menu.shareConnectionDone"
                    : "menu.shareConnection");
        }
        else
        {
            importConnectionItem.Text = AppText.Text("menu.importConnection");
        }

        inputSharingItem.Text = AppText.Text(config.InputSharingEnabled ? "menu.inputSharingOn" : "menu.inputSharing");
        inputSharingToggleItem.Checked = config.InputSharingEnabled;
        launchAtLoginItem.Checked = IsLaunchAtLoginEnabled();
        foreach (var (duration, item) in sleepPreventionItems)
        {
            item.Checked = sleepPreventionController.Selection == duration;
        }
        lowBatterySleepPreventionItem.Checked = sleepPreventionController.LowBatteryGuardEnabled;
        UpdateSleepPreventionStatus();
        sleepPreventionItem.Text = sleepPreventionController.SuspensionReason switch
        {
            SleepPreventionSuspensionReason.LowBattery => AppText.Text("menu.preventSystemSleepPausedLowBattery"),
            SleepPreventionSuspensionReason.BatteryStatusUnavailable => AppText.Text("menu.preventSystemSleepPausedBatteryUnavailable"),
            null => AppText.Text("menu.preventSystemSleep"),
            _ => throw new InvalidOperationException("Unknown sleep-prevention suspension reason.")
        };
        RefreshControlDeviceMenu();
        RefreshPeersMenu();
        RefreshTransfersMenu();
        RefreshTextsMenu();
        shellForm?.RefreshView();
    }

    private string deviceListSignature = "";

    /// <summary>
    /// 右键「设备」列表：服务端显示已连上的接收端，客户端显示服务器与其他在线设备。
    /// 只列已连上服务器的设备（心跳在 20 秒内），不做局域网扫描。
    /// </summary>
    private void RefreshPeersMenu()
    {
        var isServer = config.Mode == SyncMode.Server;
        var rows = new List<(string Id, string Name, string Address, string Tag)>();
        if (!isServer)
        {
            rows.Add((config.DeviceId, LocalDeviceName,
                NetworkAddress.LocalLanIPv4Address() ?? "-", AppText.Text("device.localTag")));
        }
        foreach (var device in inputDevices.Values
                     .Where(item => item.Id != config.DeviceId)
                     .OrderBy(item => item.Role == "server" ? 0 : 1)
                     .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var tag = isServer
                ? ""
                : device.Role == "server" ? AppText.Text("device.serverTag") : AppText.Text("device.clientTag");
            rows.Add((device.Id, device.Name ?? AppText.Text("device.unknown"),
                device.Address ?? "-", tag));
        }

        var signature = (isServer ? "S" : "C") + "#" + string.Join("|",
            rows.Select(row => row.Id + ":" + row.Name + ":" + row.Address + ":" + row.Tag));
        if (signature == deviceListSignature)
        {
            return;
        }
        deviceListSignature = signature;

        var count = isServer ? rows.Count : rows.Count;
        peersItem.Text = AppText.Format(isServer ? "menu.receivers" : "menu.services", count);
        peersItem.DropDownItems.Clear();
        if (rows.Count == 0)
        {
            peersItem.DropDownItems.Add(new ToolStripMenuItem(AppText.Text("menu.noOnlineDevice"))
            {
                Enabled = false
            });
            return;
        }

        foreach (var row in rows)
        {
            var label = string.IsNullOrEmpty(row.Tag)
                ? $"●  {row.Name}    {row.Address}"
                : $"●  {row.Name}    {row.Address}    {row.Tag}";
            // 绿色 = 这台在线上、地址能直接用；圆点跟着整行一起绿，不再是个黑点。
            var item = new ToolStripMenuItem(label)
            {
                Tag = row.Address,
                ForeColor = PeerOnlineColor
            };
            item.ToolTipText = $"{row.Name}  {row.Address}";
            // 投送是定向的，菜单里点一台设备就是"发给它"：选完文件立刻发，不再让人手抄地址。
            item.Click += (_, _) => PickAndSend(row.Id, row.Name);
            peersItem.DropDownItems.Add(item);
        }
    }

    private void UpdateSleepPreventionStatus()
    {
        var paused = sleepPreventionController.SuspensionReason is not null;
        sleepPreventionStatusItem.Text = sleepPreventionController.Selection switch
        {
            SleepPreventionDuration.Disabled => AppText.Text("sleep.statusOff"),
            SleepPreventionDuration.Forever => AppText.Text(
                paused ? "sleep.statusPausedForever" : "sleep.statusForever"),
            SleepPreventionDuration.TimePlan => FormatTimePlanSleepPreventionStatus(paused),
            _ => FormatTimedSleepPreventionStatus(paused)
        };
    }

    private string FormatTimePlanSleepPreventionStatus(bool paused)
    {
        // The battery pause only matters while the plan would otherwise be preventing sleep;
        // outside every planned hour, reporting "Paused" would blame the wrong thing.
        if (sleepPreventionController.TimePlan.IsEmpty)
        {
            return AppText.Text("sleep.statusTimePlanEmpty");
        }
        if (!sleepPreventionController.IsInsideTimePlan)
        {
            return AppText.Text("sleep.statusTimePlanOff");
        }
        return AppText.Text(paused ? "sleep.statusPausedTimePlan" : "sleep.statusTimePlanOn");
    }

    private void ShowTimePlan()
    {
        // Modeless (like the screen layout window) so the schedule can be adjusted while the tray
        // menu keeps reporting live status.
        if (timePlanForm is null || timePlanForm.IsDisposed)
        {
            timePlanForm = new TimePlanForm();
            timePlanForm.PlanChanged += ApplySleepPreventionTimePlan;
            timePlanForm.FormClosed += (_, _) => timePlanForm = null;
        }
        timePlanForm.UpdatePlan(SleepTimePlan.FromStorageValue(config.SleepPreventionTimePlan));
        timePlanForm.Show();
        timePlanForm.Activate();
    }

    private void ApplySleepPreventionTimePlan(SleepTimePlan plan)
    {
        try
        {
            sleepPreventionController.SetTimePlan(plan);
        }
        catch (Exception ex)
        {
            ShowSleepPreventionError(ex);
            return;
        }
        config.SleepPreventionTimePlan = plan.StorageValue;
        ConfigStore.Save(config);
        UpdateMenu();
    }

    private string FormatTimedSleepPreventionStatus(bool paused)
    {
        var expiration = sleepPreventionController.ExpiresAt
            ?? throw new InvalidOperationException("A timed sleep-prevention selection has no expiration.");
        var remainingMinutes = Math.Max(0, (int)Math.Ceiling((expiration - DateTimeOffset.UtcNow).TotalMinutes));
        var hours = remainingMinutes / 60;
        var minutes = remainingMinutes % 60;
        if (hours > 0)
        {
            return AppText.Format(
                paused ? "sleep.statusPausedRemainingHoursMinutes" : "sleep.statusRemainingHoursMinutes",
                hours,
                minutes);
        }
        return AppText.Format(
            paused ? "sleep.statusPausedRemainingMinutes" : "sleep.statusRemainingMinutes",
            minutes);
    }

    private void HandleStatusAction()
    {
        if (!CanStartTransport(config))
        {
            ShowConfiguration(firstRun: true);
            return;
        }
        RestartTransport();
    }

    private void SetSleepPrevention(SleepPreventionDuration duration)
    {
        DateTimeOffset? expiration;
        try
        {
            expiration = sleepPreventionController.Select(duration);
        }
        catch (Exception ex)
        {
            ShowSleepPreventionError(ex);
            return;
        }
        config.SleepPreventionDuration = duration;
        config.SleepPreventionUntil = expiration;
        ConfigStore.Save(config);
        UpdateMenu();

        // Choosing Time Plan with an empty schedule prevents nothing, so surface the editor rather
        // than leaving the user with a selected mode that silently does nothing.
        if (duration == SleepPreventionDuration.TimePlan
            && SleepTimePlan.FromStorageValue(config.SleepPreventionTimePlan).IsEmpty)
        {
            ShowTimePlan();
        }
    }

    private void ToggleLowBatterySleepPreventionGuard()
    {
        var enabled = !sleepPreventionController.LowBatteryGuardEnabled;
        try
        {
            sleepPreventionController.SetLowBatteryGuardEnabled(enabled);
        }
        catch (Exception ex)
        {
            ShowSleepPreventionError(ex);
            return;
        }
        config.DisableSleepPreventionBelow20PercentOnBattery = enabled;
        ConfigStore.Save(config);
        UpdateMenu();
    }

    private void ShowSleepPreventionError(Exception error)
    {
        System.Diagnostics.Trace.WriteLine($"System sleep prevention failed: {error}");
        MessageBox.Show(
            AppText.Format("sleep.errorMessage", error.Message),
            AppText.Text("sleep.errorTitle"),
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
        UpdateMenu();
    }

    /// One entry per online peer: files go to exactly the device the user picks, never to every
    /// peer at once. The parent item is grayed out while the clipboard holds no sendable files,
    /// and names the copied file otherwise.
    /// 自己这台在别的机器上显示成什么名字。没自定义就退回计算机名。
    private string LocalDeviceName => string.IsNullOrWhiteSpace(config.DeviceName)
        ? Environment.MachineName
        : config.DeviceName.Trim();

    private string EffectiveControlDeviceId => string.IsNullOrWhiteSpace(config.ControlDeviceId)
        ? config.DeviceId
        : config.ControlDeviceId!;

    private InputDeviceMenuDevice LocalInputDevice => new()
    {
        Id = config.DeviceId,
        Name = LocalDeviceName,
        Address = NetworkAddress.LocalLanIPv4Address(),
        Role = config.Mode == SyncMode.Server ? "server" : "client",
        InputEnabled = config.InputSharingEnabled,
        LastSeen = DateTimeOffset.UtcNow
    };

    private string? controlDeviceSignature;

    private void RefreshControlDeviceMenu()
    {
        var selectedId = EffectiveControlDeviceId;
        var devices = new List<InputDeviceMenuDevice> { LocalInputDevice };
        devices.AddRange(inputDevices.Values
            .Where(item => item.Id != config.DeviceId)
            .OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase));

        if (!devices.Any(item => item.Id == selectedId))
        {
            devices.Add(new InputDeviceMenuDevice
            {
                Id = selectedId,
                Name = AppText.Text("device.unknown"),
                InputEnabled = null,
                LastSeen = DateTimeOffset.MinValue
            });
        }

        var signature = selectedId + "#" + config.ControlDeviceAuto + "#"
            + string.Join("|", devices.Select(device => device.Id + ":" + device.Title));
        if (signature == controlDeviceSignature)
        {
            return;
        }
        controlDeviceSignature = signature;
        controlDeviceItem.DropDownItems.Clear();

        var selectedTitle = devices.FirstOrDefault(item => item.Id == selectedId)?.Title ?? AppText.Text("device.unknown");
        var autoTitle = AppText.Format("menu.controlDeviceAuto", selectedTitle);
        controlDeviceItem.Text = AppText.Format(
            "menu.controlDeviceWithTitle",
            config.ControlDeviceAuto ? autoTitle : selectedTitle);

        var autoItem = new ToolStripMenuItem(autoTitle)
        {
            Checked = config.ControlDeviceAuto
        };
        autoItem.Click += (_, _) => SetAutoControlDevice();
        controlDeviceItem.DropDownItems.Add(autoItem);
        controlDeviceItem.DropDownItems.Add(new ToolStripSeparator());

        foreach (var device in devices)
        {
            var item = new ToolStripMenuItem(device.Title)
            {
                Checked = !config.ControlDeviceAuto && device.Id == selectedId,
                Tag = device.Id
            };
            item.Click += (_, _) => SetControlDevice(device.Id);
            controlDeviceItem.DropDownItems.Add(item);
        }
    }

    private void RememberInputDevice(InputMessage message)
    {
        if (message.Origin == config.DeviceId)
        {
            return;
        }

        // Whether this device was offline a moment ago - its first message back (of any kind, not
        // necessarily one carrying Screens) is what should flip its layout rect from "disconnected"
        // back to normal, even when Merge below finds nothing to actually change.
        var wasOffline = !inputDevices.TryGetValue(message.Origin, out var existing);
        var newInputEnabled = message.Enabled ?? existing?.InputEnabled;
        var inputEnabledChanged = newInputEnabled != existing?.InputEnabled;
        var newName = message.DeviceName ?? existing?.Name;
        var newAddress = message.DeviceAddress ?? existing?.Address;
        // The name/address can resolve on a later message (e.g. a nameless message arrives first,
        // then a hello): the Port Forward dialog needs to swap "Offline Device" for the real name.
        var identityChanged = newName != existing?.Name || newAddress != existing?.Address;
        inputDevices[message.Origin] = new InputDeviceMenuDevice
        {
            Id = message.Origin,
            Name = newName,
            Address = newAddress,
            Role = message.Role ?? existing?.Role,
            InputEnabled = newInputEnabled,
            LastSeen = DateTimeOffset.UtcNow
        };

        var layoutChanged = message.Screens is { } screens && screenLayoutStore.Merge(message.Origin, screens);
        if (layoutChanged && config.Mode == SyncMode.Server)
        {
            BroadcastLayout();
        }
        if (layoutChanged || wasOffline || inputEnabledChanged || identityChanged)
        {
            RefreshScreenLayoutFormIfVisible();
            // The coordinator only sees peers through the enabled/name snapshots passed via
            // Update(). Without this, a peer that restarts (dropped from inputDevices, then
            // hellos back in) never re-enters those snapshots and the controller sits in
            // "waiting for peer screen" until some unrelated event refreshes the coordinator.
            // UpdateInputCoordinator() also runs the signature-gated Port Forward dialog refresh.
            UpdateInputCoordinator();
        }

        UpdateMenu();
    }

    /// Devices currently known to be connected - the local machine plus every peer we're actively
    /// hearing from. Anything in the shared screen layout that isn't in this set is a remembered
    /// device that's offline right now (quit, restarted, or just dropped), not one we've forgotten.
    private HashSet<string> OnlineDeviceIds()
    {
        var ids = new HashSet<string>(inputDevices.Keys) { config.DeviceId };
        return ids;
    }

    private Dictionary<string, bool> DeviceEnabledMap()
    {
        var map = new Dictionary<string, bool> { [config.DeviceId] = config.InputSharingEnabled };
        foreach (var device in inputDevices.Values)
        {
            if (device.InputEnabled is { } enabled)
            {
                map[device.Id] = enabled;
            }
        }
        return map;
    }

    private Dictionary<string, string> DeviceDisplayNames()
    {
        var names = new Dictionary<string, string> { [config.DeviceId] = LocalDeviceName };
        foreach (var device in inputDevices.Values)
        {
            names[device.Id] = device.BaseTitle;
        }
        return names;
    }

    private void RegisterLocalScreen()
    {
        if (screenLayoutStore.Merge(config.DeviceId, InputSharingCoordinator.CurrentScreens()))
        {
            RefreshScreenLayoutFormIfVisible();
            if (config.Mode == SyncMode.Server)
            {
                BroadcastLayout();
            }
        }
    }

    private void ShowScreenLayout()
    {
        RegisterLocalScreen();
        var form = EnsureScreenLayoutForm();
        form.UpdateLayout(screenLayoutStore.Snapshot(), config.DeviceId, DeviceDisplayNames(), OnlineDeviceIds(), DeviceEnabledMap());
        if (!form.Visible)
        {
            form.Show();
        }
        form.Activate();

        isLocalLayoutWindowOpen = true;
        BroadcastLayoutWatch(enabled: true);
        UpdateCursorReporting();
    }

    private ScreenLayoutForm EnsureScreenLayoutForm()
    {
        if (screenLayoutForm is null || screenLayoutForm.IsDisposed)
        {
            screenLayoutForm = new ScreenLayoutForm();
            screenLayoutForm.LayoutChanged += entries => ApplyLocalLayoutChange(entries);
            screenLayoutForm.FormClosed += (_, _) => HandleScreenLayoutFormClosed();
            screenLayoutForm.ForgetDevice += id => ForgetDevice(id);
        }
        return screenLayoutForm;
    }

    private bool exiting;

    /// <summary>
    /// 只收起界面：进程、组网与同步都在后台继续跑。
    /// 与「完全退出」分开，是因为绝大多数时候人要的是"别挡着我"，不是"停掉同步"。
    /// </summary>
    private void HideDockTab()
    {
        if (exiting)
        {
            return;
        }

        // 先关菜单：它可能正挂在悬浮条上，宿主藏起来会留下一个不响应的弹出窗。
        if (trayMenu.Visible)
        {
            trayMenu.Close();
        }

        if (dockTab is { Visible: true })
        {
            dockTab.Visible = false;
        }

        // 关掉就要记住"关掉了"，否则菜单里勾着的还是「显示悬浮条」，再点一次反而变成收起。
        config.HideDockTab = true;
        ConfigStore.Save(config);

        status = AppText.Text("status.uiClosed");
        UpdateMenu();
    }

    /// <summary>
    /// 完整退出：先把还在进行的工作收干净，再断开连接、停掉内核，最后才交给消息循环结束。
    /// 顺序反了会留下"图标没了但内核还在"的状态。
    /// </summary>
    private void RequestExit()
    {
        if (exiting)
        {
            return;
        }

        exiting = true;
        status = AppText.Text("status.exiting");
        UpdateMenu();

        try
        {
            if (trayMenu.Visible)
            {
                trayMenu.Close();
            }

            // 投送走到一半就退出，对端会一直等一个不会到的块，先整体取消。
            fileTransferCoordinator.CancelAll();
            portForwardCoordinator.Stop();
        }
        catch (Exception ex)
        {
            Diag.Write($"exit cancel failed: {ex}");
        }

        // 断开连接，对端立即看到本机下线，不用等 presence 超时。
        StopTransport();

        // 内置形态：退出要把内核一起关掉，否则托盘没了、虚拟网卡和 8788 还在。
        try
        {
            easyTier.Stop();
        }
        catch (Exception ex)
        {
            Diag.Write($"exit easytier stop failed: {ex}");
        }

        notifyIcon.Visible = false;
        ExitThread();
    }

    /// <summary>清空：本机剪贴板、历史文本、正在进行与待接收的传输，一次收干净。</summary>
    private void ClearEverything()
    {
        try
        {
            // 先撤传输再清列表：撤销回调里还会往字典写行，顺序反了会留下孤儿行。
            fileTransferCoordinator.ClearAllTransfers();
            pendingOffers.Clear();
            history.Clear();
            PruneHistoryThumbnails();
            clipboardMonitor.ClearClipboard();
            deliveredPaths = [];
            receivePercent = -1;
        }
        catch (Exception ex)
        {
            Diag.Write($"clear failed: {ex}");
        }

        RefreshDockSignal();
        status = AppText.Text("status.cleared");
        UpdateMenu();
        shellForm?.RefreshView();
    }

    /// <summary>
    /// 待接收/进行中的传输：只列最近五条。发送出去的那条不归本机控制，只显示它还在等对端。
    /// </summary>
    private void RefreshTransfersMenu()
    {
        var rows = pendingOffers
            .OrderByDescending(pair => pair.Value.CreatedAt)
            .Take(5)
            .ToList();

        var signature = string.Join("|", rows.Select(pair =>
            $"{pair.Key}:{pair.Value.Title}:{pair.Value.Detail}:{pair.Value.Started}:{pair.Value.Paused}:{pair.Value.Completed}:{pair.Value.Percent}"));
        transfersItem.Text = AppText.Format("menu.transfersCount", rows.Count);
        transfersItem.Visible = rows.Count > 0;
        if (signature == transfersSignature)
        {
            return;
        }
        transfersSignature = signature;

        transfersItem.DropDownItems.Clear();
        foreach (var pair in rows)
        {
            var id = pair.Key;
            var row = pair.Value;
            var label = string.IsNullOrWhiteSpace(row.Detail) ? row.Title : $"{row.Title}    {row.Detail}";
            var item = new ToolStripMenuItem(label) { Tag = id, ToolTipText = row.Title };
            if (id.StartsWith("out-", StringComparison.Ordinal))
            {
                item.DropDownItems.Add(new ToolStripMenuItem(AppText.Text("menu.transferSent")) { Enabled = false });
            }
            else
            {
                item.DropDownItems.Add(new ToolStripMenuItem(
                    PrimaryTransferText(row), null, (_, _) => PrimaryTransferAction(id)));
                item.DropDownItems.Add(new ToolStripMenuItem(
                    AppText.Text("menu.transferCancel"), null, (_, _) => CancelTransferFromMenu(id)));
            }
            transfersItem.DropDownItems.Add(item);
        }
    }

    private string transfersSignature = "";

    private static string PrimaryTransferText(PendingRowState row)
    {
        if (row.Completed)
        {
            return AppText.Text("menu.transferDone");
        }
        if (!row.Started)
        {
            return AppText.Text("menu.transferAccept");
        }
        return AppText.Text(row.Paused ? "menu.transferResume" : "menu.transferPause");
    }

    private void PrimaryTransferAction(string transferId)
    {
        if (transferId.StartsWith("out-", StringComparison.Ordinal))
        {
            return;
        }
        if (!pendingOffers.TryGetValue(transferId, out var row) || row.Completed)
        {
            return;
        }

        if (!row.Started)
        {
            row.Started = true;
            row.Paused = false;
            row.Percent = 1;
            row.Detail = AppText.Text("transfer.receiving");
            fileTransferCoordinator.AcceptOffer(transferId);
        }
        else
        {
            row.Paused = !row.Paused;
            if (row.Paused)
            {
                fileTransferCoordinator.PauseIncoming(transferId);
                row.Detail = AppText.Text("transfer.paused");
            }
            else
            {
                fileTransferCoordinator.ResumeIncoming(transferId);
                row.Detail = AppText.Text("transfer.receiving");
            }
        }

        UpdateMenu();
        shellForm?.RefreshView();
    }

    private void CancelTransferFromMenu(string transferId)
    {
        fileTransferCoordinator.CancelIncoming(transferId);
        pendingOffers.Remove(transferId);
        UpdateMenu();
        shellForm?.RefreshView();
    }

    /// <summary>
    /// 手动自检：把"能不能通"拆成几个可分别证伪的环节，一次全测一遍。
    /// 顺序按故障概率排——内核没起来、网卡没地址、端口连不上、应用层没连上。
    /// </summary>
    private async Task RunNetSelfCheckAsync()
    {
        status = AppText.Text("net.checking");
        UpdateMenu();

        var lines = new List<string>();
        var isServer = config.Mode == SyncMode.Server;

        // 1. 内核 RPC：本机 15888 有没有人听。没有就说明内核没跑起来，后面都不用看了。
        var rpcOk = await NetProbe.ProbeAsync("127.0.0.1", 15888).ConfigureAwait(true);
        lines.Add($"{(rpcOk ? "✓" : "✗")} EasyTier 内核 RPC（127.0.0.1:15888）：{(rpcOk ? "在" : "不通")}");

        // 2. 虚拟网卡：本机有没有拿到 10.x 的 overlay 地址。
        var selfIp = easyTier.SelfIp;
        var hasIp = !string.IsNullOrWhiteSpace(selfIp);
        lines.Add($"{(hasIp ? "✓" : "✗")} 本机虚拟 IP：{(hasIp ? selfIp : "未分配")}");

        // 3. 对端端口。服务端探自己绑没绑上，客户端探服务器地址通不通。
        if (isServer)
        {
            var listenOk = await NetProbe.ProbeAsync("127.0.0.1", config.Port).ConfigureAwait(true);
            lines.Add($"{(listenOk ? "✓" : "✗")} 本机 {config.Port} 监听：{(listenOk ? "正常" : "没有监听")}");
            lines.Add($"  其他设备应填：{(hasIp ? $"{selfIp}:{config.Port}" : "（等虚拟 IP 分配后再看）")}");
        }
        else
        {
            var host = NetworkAddress.NormalizeHost(config.Host);
            var target = $"{host}:{config.Port}";
            if (string.IsNullOrWhiteSpace(host))
            {
                lines.Add("✗ 服务器地址：未填写");
            }
            else
            {
                var reachable = await NetProbe.ProbeWithRetryAsync(host, config.Port, 3, TimeSpan.FromSeconds(1)).ConfigureAwait(true);
                lines.Add($"{(reachable ? "✓" : "✗")} 服务器 {target}：{(reachable ? "端口可达" : "连不上")}");
            }
        }

        // 4. 应用层：TCP 通了不代表会话建起来了。
        var transportUp = transport is not null && peerCount > 0;
        lines.Add($"{(transportUp ? "✓" : "✗")} 应用层会话：{status}");
        lines.Add($"  在线设备：{peerCount}");

        // 5. 现状摘要，方便直接复制给别人看。
        lines.Add("");
        lines.Add($"组网方式：{easyTier.EffectiveMode switch
        {
            NetworkMode.Builtin => "内置 EasyTier",
            NetworkMode.External => "复用系统已有组网",
            _ => "自动判断"
        }}");
        lines.Add($"网络名：{(string.IsNullOrWhiteSpace(easyTier.Config.NetworkName) ? "（未配置）" : easyTier.Config.NetworkName)}");
        lines.Add($"程序版本：{AppVersion()}　内核版本：{easyTier.CoreVersion}");

        status = AppText.Text("net.done");
        UpdateMenu();

        var body = string.Join(Environment.NewLine, lines);
        Diag.Write("self-check" + Environment.NewLine + body);
        MessageBox.Show(body, AppText.Text("menu.netSelfCheck"), MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>最近几条文本：点一下就重新进剪贴板，不用去面板里翻历史列表。</summary>
    private void RefreshTextsMenu()
    {
        var rows = history
            .Where(entry => entry.Content.Kind == "text")
            .Take(5)
            .ToList();
        var signature = string.Join("|", rows.Select(entry => entry.Id.ToString()));
        textsItem.Visible = rows.Count > 0;
        clearAllItem.Visible = rows.Count > 0 || pendingOffers.Count > 0;
        if (signature == textsSignature)
        {
            return;
        }
        textsSignature = signature;

        textsItem.DropDownItems.Clear();
        foreach (var entry in rows)
        {
            var item = new ToolStripMenuItem(
                $"{entry.CreatedAt.ToLocalTime():HH:mm}    {TextPreview(entry.Content.Text)}")
            {
                Tag = entry.Id.ToString(),
                ToolTipText = entry.Content.Text
            };
            item.Click += (_, _) =>
            {
                UseHistoryItem(entry.Id);
                status = AppText.Text("status.textCopied");
                UpdateMenu();
            };
            textsItem.DropDownItems.Add(item);
        }
    }

    private string textsSignature = "";

    private void CloseForUpdate()
    {
        if (SynchronizationContext.Current == uiContext)
        {
            ExitThread();
            return;
        }

        uiContext.Send(_ => ExitThread(), null);
    }

    private void HandleScreenLayoutFormClosed()
    {
        isLocalLayoutWindowOpen = false;
        BroadcastLayoutWatch(enabled: false);
        UpdateCursorReporting();
    }

    private void RefreshScreenLayoutFormIfVisible()
    {
        if (screenLayoutForm is { IsDisposed: false, Visible: true })
        {
            screenLayoutForm.UpdateLayout(screenLayoutStore.Snapshot(), config.DeviceId, DeviceDisplayNames(), OnlineDeviceIds(), DeviceEnabledMap());
        }
    }

    private void ApplyLocalLayoutChange(List<ScreenLayoutEntry> entries)
    {
        // Apply to our own persisted copy immediately, regardless of role - a client shouldn't
        // depend on the server's round-trip broadcast landing before the app might quit to have
        // its own drag survive a restart. The server request below still propagates the change to
        // the server's canonical table and other peers.
        screenLayoutStore.ApplyPositionUpdates(entries);
        if (config.Mode == SyncMode.Server)
        {
            BroadcastLayout();
        }
        else
        {
            SendLayoutRequest(entries);
        }
        UpdateInputCoordinator();
    }

    private void BroadcastLayout()
    {
        if (transport is null)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "layout",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            Layout = screenLayoutStore.Snapshot(),
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void SendLayoutRequest(List<ScreenLayoutEntry> entries)
    {
        if (transport is null)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "layout",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            Layout = entries,
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    /// Asks the server (the canonical layout owner) to drop a device's screens. Only meaningful
    /// when we're a client - the server applies it locally and rebroadcasts the resulting layout.
    private void SendLayoutForgetRequest(string forgottenId)
    {
        if (transport is null)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Target = forgottenId,
            Kind = "layoutForget",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void HandleLayoutForgetMessage(InputMessage message)
    {
        if (config.Mode != SyncMode.Server || message.Target is not { } target)
        {
            return;
        }
        inputDevices.Remove(target);
        layoutWatchers.Remove(target);
        if (screenLayoutStore.Remove(target))
        {
            BroadcastLayout();
        }
        UpdateMenu();
        RefreshScreenLayoutFormIfVisible();
    }

    /// The device choices offered by the Port Forward dialog: this machine first, then every
    /// online peer, then any offline device still referenced by an existing rule (so its rows
    /// stay editable instead of silently losing their selection).
    private List<PortForwardForm.DeviceOption> PortForwardDeviceOptions()
    {
        var options = new List<PortForwardForm.DeviceOption>
        {
            new(config.DeviceId, LocalInputDevice.BaseTitle)
        };
        options.AddRange(inputDevices.Values
            .Where(device => device.Id != config.DeviceId)
            .OrderBy(device => device.BaseTitle, StringComparer.CurrentCultureIgnoreCase)
            .Select(device => new PortForwardForm.DeviceOption(device.Id, device.BaseTitle)));

        var knownIds = options.Select(option => option.Id).ToHashSet();
        foreach (var rule in portForwardStore.Snapshot())
        {
            foreach (var referencedId in new[] { rule.InDeviceId, rule.OutDeviceId })
            {
                if (!string.IsNullOrEmpty(referencedId) && knownIds.Add(referencedId))
                {
                    var shortId = referencedId.Length > 8 ? referencedId[..8] : referencedId;
                    options.Add(new PortForwardForm.DeviceOption(referencedId, $"{AppText.Text("forward.offlineDevice")} ({shortId})"));
                }
            }
        }
        return options;
    }

    private static string PortForwardDeviceSignature(List<PortForwardForm.DeviceOption> options)
    {
        return string.Join("|", options.Select(option => $"{option.Id}:{option.Title}"));
    }

    private void ShowPortForward()
    {
        // Modeless (like the screen layout window) so live status can be pushed while it stays open;
        // rebuilt each open so its rows reflect the current rule table and device list.
        portForwardForm?.Dispose();
        var options = PortForwardDeviceOptions();
        portForwardFormDeviceSignature = PortForwardDeviceSignature(options);
        portForwardForm = new PortForwardForm(portForwardStore.Snapshot(), options);
        portForwardForm.RulesApplied += ApplyPortForwardRules;
        portForwardForm.FormClosed += (_, _) => portForwardForm = null;
        portForwardForm.UpdateStatuses(PortForwardDisplayStatuses());
        portForwardForm.Show();
        portForwardForm.Activate();
    }

    private void ApplyPortForwardRules(List<PortForwardRule> rules)
    {
        // Apply locally right away (mirroring layout edits), then let the server's canonical copy
        // propagate: a server broadcasts the accepted table, a client sends a change request.
        portForwardStore.ApplySnapshot(rules);
        PruneForwardStatuses();
        SendForwards();
        UpdatePortForwardCoordinator();
        RefreshPortForwardFormIfVisible();
    }

    private void HandleLocalForwardStatuses(List<PortForwardStatus> statuses)
    {
        localForwardStatuses.Clear();
        foreach (var s in statuses)
        {
            localForwardStatuses[s.Id] = s;
        }
        SendForwardStatuses();
        RefreshPortForwardFormIfVisible();
    }

    /// Broadcasts this device's own listen state so peers can show accurate status lights for rules
    /// that listen here. Only this device's local statuses are sent; each device reports its own.
    private void SendForwardStatuses()
    {
        if (transport is null || peerCount == 0)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "forwardStatus",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            ForwardStatuses = localForwardStatuses.Values.ToList(),
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void HandleForwardStatusMessage(InputMessage message)
    {
        if (message.ForwardStatuses is not { } statuses)
        {
            return;
        }
        foreach (var s in statuses)
        {
            remoteForwardStatuses[s.Id] = s;
        }
        RefreshPortForwardFormIfVisible();
    }

    /// Drops status entries for rules no longer in the table, keeping the two status maps bounded.
    private void PruneForwardStatuses()
    {
        var liveIds = portForwardStore.Snapshot().Select(rule => rule.Id).ToHashSet();
        foreach (var id in localForwardStatuses.Keys.Where(id => !liveIds.Contains(id)).ToList())
        {
            localForwardStatuses.Remove(id);
        }
        foreach (var id in remoteForwardStatuses.Keys.Where(id => !liveIds.Contains(id)).ToList())
        {
            remoteForwardStatuses.Remove(id);
        }
    }

    /// Computes the status light + hover tooltip for every rule, merging this device's own listen
    /// state with peer reports and gating by the rule's enabled flag and its In device's presence.
    private Dictionary<string, PortForwardForm.RuleStatus> PortForwardDisplayStatuses()
    {
        var online = OnlineDeviceIds();
        var result = new Dictionary<string, PortForwardForm.RuleStatus>();
        foreach (var rule in portForwardStore.Snapshot())
        {
            result[rule.Id] = DisplayStatus(rule, online);
        }
        return result;
    }

    private PortForwardForm.RuleStatus DisplayStatus(PortForwardRule rule, HashSet<string> online)
    {
        if (!rule.Enabled)
        {
            return new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Gray, AppText.Text("forward.statusDisabled"));
        }
        // A forward only works when both ends are reachable: the In device has to be up to listen,
        // and the Out device has to be up to receive. A peer (not us) is offline when it isn't in
        // the online set. Gray out either way so a quit/offline peer stops reading as healthy.
        if (rule.InDeviceId != config.DeviceId && !online.Contains(rule.InDeviceId))
        {
            return new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Gray, AppText.Text("forward.statusOffline"));
        }
        if (rule.OutDeviceId != config.DeviceId && !online.Contains(rule.OutDeviceId))
        {
            return new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Gray, AppText.Text("forward.statusOutOffline"));
        }
        var status = rule.InDeviceId == config.DeviceId
            ? localForwardStatuses.GetValueOrDefault(rule.Id)
            : remoteForwardStatuses.GetValueOrDefault(rule.Id);
        if (status is null)
        {
            return new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Gray, AppText.Text("forward.statusStarting"));
        }
        return status.Ok
            ? new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Green, AppText.Format("forward.statusListening", rule.InPort))
            : new PortForwardForm.RuleStatus(PortForwardForm.StatusLight.Red, AppText.Format("forward.statusFailed", status.Reason ?? ""));
    }

    /// Refreshes the open dialog after a presence or status change: rebuilds the rows only when the
    /// device options changed (a peer went offline/online, or its name resolved), otherwise just
    /// recolors the status lights so in-progress edits survive.
    private void RefreshPortForwardFormIfVisible()
    {
        if (portForwardForm is not { IsDisposed: false, Visible: true })
        {
            return;
        }
        var options = PortForwardDeviceOptions();
        var signature = PortForwardDeviceSignature(options);
        if (signature != portForwardFormDeviceSignature)
        {
            portForwardFormDeviceSignature = signature;
            portForwardForm.SetRules(portForwardStore.Snapshot(), options, PortForwardDisplayStatuses());
        }
        else
        {
            portForwardForm.UpdateStatuses(PortForwardDisplayStatuses());
        }
    }

    private void SendForwards()
    {
        if (transport is null)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "forwards",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            Forwards = portForwardStore.Snapshot(),
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void HandleForwardsMessage(InputMessage message)
    {
        if (message.Forwards is not { } forwards)
        {
            return;
        }
        if (config.Mode == SyncMode.Server)
        {
            if (message.Role != "client")
            {
                return;
            }
            portForwardStore.ApplySnapshot(forwards);
            SendForwards();
        }
        else
        {
            if (message.Role != "server")
            {
                return;
            }
            portForwardStore.ApplySnapshot(forwards);
        }
        PruneForwardStatuses();
        UpdatePortForwardCoordinator();
        // A peer changed the shared table - rebuild the dialog's rows (a new/removed rule), not just
        // the status lights.
        RefreshPortForwardFormRowsIfVisible();
    }

    /// Forces a full rows rebuild from the current (possibly peer-updated) rule table, if the dialog
    /// is open - used when the rule set itself changed rather than just presence.
    private void RefreshPortForwardFormRowsIfVisible()
    {
        if (portForwardForm is { IsDisposed: false, Visible: true })
        {
            var options = PortForwardDeviceOptions();
            portForwardFormDeviceSignature = PortForwardDeviceSignature(options);
            portForwardForm.SetRules(portForwardStore.Snapshot(), options, PortForwardDisplayStatuses());
        }
    }

    private void UpdatePortForwardCoordinator()
    {
        portForwardCoordinator.Update(
            config.DeviceId,
            portForwardStore.Snapshot(),
            transport is not null,
            new HashSet<string>(inputDevices.Keys));
        // Presence and transport changes flow through here; refresh the dialog's lights so remote
        // rules flip to "offline"/back live.
        RefreshPortForwardFormIfVisible();
    }

    private void PublishTunnel(TunnelMessage message)
    {
        _ = SendEncrypted(message, realtime: true, routedTo: message.Target);
    }

    /// Puts one forwarded TCP chunk on the wire as a binary TunnelFrame - no base64, no JSON and
    /// no UTF-8 round trip, unlike the envelope path every other message takes.
    private async Task PublishTunnelDataAsync(string connectionId, string target, byte[] payload)
    {
        byte[] frame;
        try
        {
            frame = TunnelFrame.Encode(connectionId, config.DeviceId, target, payload, config.Password, config.EncryptTransport);
        }
        catch
        {
            OnUi(() =>
            {
                status = AppText.Text("status.encryptionFailed");
                UpdateMenu();
            });
            return;
        }

        if (frame.Length > ClipboardLimits.MaxWebSocketMessageBytes)
        {
            OnUi(() =>
            {
                status = AppText.Text("status.clipboardPayloadTooLarge");
                UpdateMenu();
            });
            return;
        }

        var active = transport;
        if (active is not null)
        {
            // Awaited, not fire-and-forget: completing only once the frame reaches the transport
            // is what paces the tunnel's reader.
            await active.SendBinaryAsync(frame, target).ConfigureAwait(false);
        }
    }

    /// A binary frame is always a port-forward "data" chunk. Awaited by the transport's receive
    /// loop, so blocking on a full tunnel queue back-pressures the connection.
    private async Task HandleBinaryFrameAsync(byte[] frame)
    {
        // A binary frame is either a port-forward "data" chunk (TunnelFrame) or a large
        // clipboard/file payload (BulkFrame); the first wire byte says which.
        if (BulkFrame.IsBulkFrame(frame))
        {
            HandleBulkFrame(frame);
            return;
        }

        TunnelFrame.Decoded decoded;
        try
        {
            decoded = TunnelFrame.Decode(frame, config.Password);
        }
        catch
        {
            // Wrong password, tampering, or a malformed frame: drop it silently, exactly as the
            // envelope path does for a payload it cannot authenticate.
            return;
        }

        if (decoded.Origin == config.DeviceId || decoded.Target != config.DeviceId)
        {
            return;
        }
        await portForwardCoordinator.HandleDataAsync(decoded.ConnectionId, decoded.Payload).ConfigureAwait(false);
    }

    private void HandleBulkFrame(byte[] frame)
    {
        BulkFrame.Decoded decoded;
        try
        {
            decoded = BulkFrame.Decode(frame, config.Password);
        }
        catch
        {
            return;
        }
        // A clipboard image is a broadcast (empty target); a file chunk is addressed to us.
        if (decoded.Origin == config.DeviceId
            || (decoded.Target.Length != 0 && decoded.Target != config.DeviceId))
        {
            return;
        }

        switch (decoded.Kind)
        {
            case BulkFrame.Kind.ClipboardImage:
            {
                if (decoded.Target.Length != 0)
                {
                    return;
                }
                SyncMessage? meta;
                try
                {
                    meta = JsonSerializer.Deserialize<SyncMessage>(decoded.Meta, MessageJsonOptions);
                }
                catch
                {
                    return;
                }
                if (meta?.Image is not { } metaImage)
                {
                    return;
                }
                // Rebuild the payload the existing clipboard path expects: the metadata's image
                // with its emptied DataBase64 refilled from the raw frame bytes.
                metaImage.DataBase64 = Convert.ToBase64String(decoded.Payload);
                OnUi(() =>
                {
                    var content = ClipboardContent.FromMessage(meta);
                    if (content is not null && clipboardMonitor.ApplyContent(content))
                    {
                        AddHistory(content);
                    }
                });
                break;
            }
            case BulkFrame.Kind.FileChunk:
            {
                FileTransferMessage? meta;
                try
                {
                    meta = JsonSerializer.Deserialize<FileTransferMessage>(decoded.Meta, MessageJsonOptions);
                }
                catch
                {
                    return;
                }
                if (meta is not null)
                {
                    fileTransferCoordinator.HandleChunk(meta, decoded.Payload);
                }
                break;
            }
        }
    }

    private void HandleTunnelMessage(byte[] plaintext)
    {
        TunnelMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<TunnelMessage>(plaintext, MessageJsonOptions);
        }
        catch
        {
            return;
        }

        if (message?.Type != "tunnel" || message.Origin == config.DeviceId || message.Target != config.DeviceId)
        {
            return;
        }
        portForwardCoordinator.Handle(message);
    }

    private void HandleFileMessage(byte[] plaintext)
    {
        FileTransferMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<FileTransferMessage>(plaintext, MessageJsonOptions);
        }
        catch
        {
            return;
        }

        if (message?.Type != "file" || message.Origin == config.DeviceId)
        {
            Diag.Write($"file drop: type/origin filter origin={message?.Origin} self={config.DeviceId}");
            return;
        }

        // 文件 offer 走广播（Target 为空）；accept/chunk/ack 才是点对点，必须核对自己是不是目标。
        if (!string.IsNullOrEmpty(message.Target) && message.Target != config.DeviceId)
        {
            Diag.Write($"file drop: target mismatch target={message.Target} self={config.DeviceId} kind={message.Kind}");
            return;
        }
        Diag.Write($"file rx kind={message.Kind} origin={message.Origin} target='{message.Target}' transfer={message.TransferId} files={message.Files?.Count ?? 0}");
        fileTransferCoordinator.Handle(message);
    }

    /// Lets every peer know whether this device is (or isn't) watching the shared layout, so peers
    /// with their own window closed still start reporting their live cursor position - otherwise
    /// only whichever device already has its window open would ever show up moving.
    private void BroadcastLayoutWatch(bool enabled)
    {
        if (transport is null || peerCount == 0)
        {
            return;
        }
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "layoutWatch",
            Enabled = enabled,
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void HandleLayoutWatchMessage(InputMessage message)
    {
        if (message.Enabled == true)
        {
            layoutWatchers.Add(message.Origin);
        }
        else
        {
            layoutWatchers.Remove(message.Origin);
        }
        UpdateCursorReporting();
    }

    /// Starts or stops the periodic local-cursor report: active whenever this device's own layout
    /// window is open, or at least one peer has told us (via `layoutWatch`) that theirs is.
    private void UpdateCursorReporting()
    {
        var shouldReport = isLocalLayoutWindowOpen || layoutWatchers.Count > 0;
        if (!shouldReport)
        {
            cursorReportTimer?.Stop();
            cursorReportTimer?.Dispose();
            cursorReportTimer = null;
            return;
        }

        if (cursorReportTimer is not null)
        {
            return;
        }
        cursorReportTimer = new System.Windows.Forms.Timer { Interval = CursorReportIntervalMs };
        cursorReportTimer.Tick += (_, _) => ReportLocalCursor();
        cursorReportTimer.Start();
        ReportLocalCursor();
    }

    private void ReportLocalCursor()
    {
        var report = InputSharingCoordinator.CurrentLocalCursorReport(config.DeviceId, screenLayoutStore.Snapshot());
        if (isLocalLayoutWindowOpen && screenLayoutForm is { IsDisposed: false } form)
        {
            form.SetLocalCursor(report?.ScreenId, report?.NormalizedX, report?.NormalizedY);
        }
        if (report is { } value)
        {
            BroadcastCursorPosition(value.ScreenId, value.NormalizedX, value.NormalizedY);
        }
    }

    private void BroadcastCursorPosition(string screenId, double normalizedX, double normalizedY)
    {
        if (transport is null || peerCount == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var movedEnough =
            lastCursorBroadcastScreenId != screenId ||
            Math.Abs(normalizedX - lastCursorBroadcastX) >= CursorBroadcastMinDelta ||
            Math.Abs(normalizedY - lastCursorBroadcastY) >= CursorBroadcastMinDelta;

        if (!movedEnough || now - lastCursorBroadcastAt < CursorBroadcastInterval)
        {
            return;
        }

        lastCursorBroadcastAt = now;
        lastCursorBroadcastScreenId = screenId;
        lastCursorBroadcastX = normalizedX;
        lastCursorBroadcastY = normalizedY;

        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "cursor",
            Cursor = new InputCursorPayload { ScreenId = screenId, NormalizedX = normalizedX, NormalizedY = normalizedY },
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void HandleCursorMessage(InputMessage message)
    {
        if (message.Cursor is not { } cursor || screenLayoutForm is not { IsDisposed: false, Visible: true } form)
        {
            return;
        }
        form.UpdateRemoteCursor(message.Origin, cursor.ScreenId, cursor.NormalizedX, cursor.NormalizedY);
    }

    private void HandleLayoutMessage(InputMessage message)
    {
        if (message.Layout is not { } layout)
        {
            return;
        }

        if (config.Mode == SyncMode.Server)
        {
            if (message.Role != "client")
            {
                return;
            }
            screenLayoutStore.ApplyPositionUpdates(layout);
            BroadcastLayout();
        }
        else
        {
            if (message.Role != "server")
            {
                return;
            }
            screenLayoutStore.ApplySnapshot(layout);
        }

        RefreshScreenLayoutFormIfVisible();
        UpdateInputCoordinator();
    }

    /// <summary>Session-only debug toggle: the HUD shows every keystroke, so it never survives a relaunch.</summary>
    private void ToggleKeyEventHud()
    {
        if (keyEventHud is not null)
        {
            inputCoordinator.KeyEvent -= OnKeyEventForHud;
            keyEventHud.Close();
            keyEventHud.Dispose();
            keyEventHud = null;
            keyEventHudItem.Checked = false;
            System.Diagnostics.Trace.WriteLine("Key event HUD disabled");
            return;
        }
        keyEventHud = new KeyEventHudForm();
        keyEventHud.Show();
        inputCoordinator.KeyEvent += OnKeyEventForHud;
        keyEventHudItem.Checked = true;
        System.Diagnostics.Trace.WriteLine("Key event HUD enabled");
    }

    private void OnKeyEventForHud(KeyHudDirection direction, string detail) =>
        OnUi(() => keyEventHud?.Record(direction, detail));

    private void ToggleInputSharing()
    {
        config.InputSharingEnabled = !config.InputSharingEnabled;
        ConfigStore.Save(config);
        UpdateInputCoordinator(sendHello: true);
        RefreshScreenLayoutFormIfVisible();
    }

    private void SetControlDevice(string controlDeviceId)
    {
        config.ControlDeviceAuto = false;
        config.ControlDeviceId = controlDeviceId;
        ConfigStore.Save(config);
        System.Diagnostics.Trace.WriteLine($"Control device set manually: {controlDeviceId[..Math.Min(8, controlDeviceId.Length)]}");
        UpdateInputCoordinator();
        SyncInputConfig();
    }

    private void SetAutoControlDevice()
    {
        // Selecting Auto from this device is an explicit local interaction. Make it the first
        // election rather than requiring another physical mouse event after the tray click.
        config.ControlDeviceAuto = true;
        config.ControlDeviceId = config.DeviceId;
        ConfigStore.Save(config);
        System.Diagnostics.Trace.WriteLine("Control device set to Auto; local mouse is the initial controller.");
        UpdateInputCoordinator();
        SyncInputConfig();
    }

    /// <summary>服务端一键复制：通道地址 + EasyTier 组网参数，粘到另一台机器即可。</summary>
    private void ShareConnection()
    {
        // 外部组网时本机没有自己的网络身份，连接信息只带通道参数：
        // 传 null 既跳过 net/sec 的拼接，也跳过 IsUsable 检查。
        var code = ConnectionCode.Encode(
            NetworkAddress.HostAddress(), config.Port, config.Password,
            easyTier.EffectiveMode == NetworkMode.External ? null : easyTier.Config);
        if (code.Length == 0)
        {
            // 空串代表组网参数不全，或此刻拿不到本机地址。
            // 静默返回会让人以为已经复制成功，粘出来却是空的。
            notifyIcon.ShowBalloonTip(5000, AppText.Text("app.name"),
                AppText.Text("share.unavailable"), ToolTipIcon.Warning);
            return;
        }

        try
        {
            Clipboard.SetText(code);
        }
        catch
        {
            return;
        }

        lastShareAt = DateTime.UtcNow;
        UpdateMenu();
    }

    /// <summary>客户端一键导入：从剪贴板或手粘的串里取出主机、端口、密码并立刻重连。</summary>
    private void ImportConnection()
    {
        string? clipboardText = null;
        try
        {
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText();
                if (ConnectionCode.TryParse(text, out _, out _, out var pastedPassword) && pastedPassword.Length > 0)
                {
                    clipboardText = text;
                }
            }
        }
        catch
        {
        }

        using var form = new ImportForm(clipboardText, easyTier.EffectiveMode == NetworkMode.External);
        if (form.ShowDialog() != DialogResult.OK)
        {
            return;
        }

        var nextConfig = config.Clone();
        nextConfig.Mode = SyncMode.Client;
        nextConfig.Host = form.Host;
        nextConfig.Port = form.Port;
        nextConfig.Password = form.Password;
        nextConfig.Normalize();

        config = nextConfig;
        ConfigStore.Save(config);

        // 连接码里的组网参数落到 EasyTier。注意：本机地址不能照抄服务端的，
        // 否则两台设备会抢同一个虚拟 IP，组网直接失败。
        if (form.Info is { HasNetwork: true } info)
        {
            var et = easyTier.Config.Clone();
            var sameNetwork = et.IsUsable &&
                              string.Equals(et.NetworkName, info.NetworkName, StringComparison.Ordinal);

            et.NetworkName = info.NetworkName;
            et.NetworkSecret = info.NetworkSecret;

            if (info.Subnet.Length > 0)
            {
                et.Subnet = info.Subnet;
            }

            if (info.Peers.Count > 0)
            {
                et.Peers.Clear();
                et.Peers.AddRange(info.Peers);
            }

            if (!sameNetwork || !IsOverlayAddress(et.Ipv4))
            {
                var next = NextIpv4(info.LocalIpv4);
                if (next.Length > 0)
                {
                    et.Ipv4 = next;
                }
            }

            et.NoTun = info.NoTun;
            easyTier.ApplyConfig(et);
        }
        else
        {
            // 连接信息里没有组网参数，说明对端认为通道已经能通。
            // 本机这时若还自己起内核，会建出第二个网、拿一个对端根本到不了的地址，
            // 所以明确切到"复用系统已有组网"。
            var et = easyTier.Config.Clone();
            if (et.Mode != NetworkMode.External)
            {
                et.Mode = NetworkMode.External;
                easyTier.ApplyConfig(et);
            }
        }

        ApplyStorageSettings();
        pendingInputConfigSync = true;
        RestartTransport();
        UpdateMenu();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return $"{bytes / 1024d / 1024d / 1024d:0.#} GB";
        }
        if (bytes >= 1024L * 1024)
        {
            return $"{bytes / 1024d / 1024d:0.#} MB";
        }
        if (bytes >= 1024L)
        {
            return $"{bytes / 1024d:0.#} KB";
        }
        return $"{bytes} B";
    }

    private void ApplyStorageSettings()
    {
        clipboardMonitor.ReceiveRoot = config.ReceiveRoot;
        // 投送模式：文件不再落到用户配置的接收目录，统一进内部缓存。
        // 单槽位——新任务进来顶掉旧的，所以这块目录永远只有一条。
        fileTransferCoordinator.SetReceiveRoot(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TierHatch", "cache"));
        fileTransferCoordinator.AutoAccept = true;
    }

    /// 缓存里已落地、还没被领走的那一条。领取后清空，灯回静默。
    private string[]? deliveredPaths;
    private int sendPercent = -1;
    private int receivePercent = -1;

    /// 一颗灯承载三种状态：发送进度 > 接收进度 > 待领取 > 静默。发送优先，因为那是主动动作。
    private void RefreshDockSignal()
    {
        if (sendPercent >= 0)
        {
            dockTab.SetSignal(DockTabForm.Signal.Landing, sendPercent / 100f);
        }
        else if (receivePercent >= 0)
        {
            dockTab.SetSignal(DockTabForm.Signal.Landing, receivePercent / 100f);
        }
        else if (deliveredPaths is { Length: > 0 })
        {
            dockTab.SetSignal(DockTabForm.Signal.Pending);
        }
        else
        {
            dockTab.SetSignal(DockTabForm.Signal.Silent);
        }
    }

    /// <summary>拖到悬浮条之后：列出这台能投送的目标，点哪台就发哪台。</summary>
    private void ShowTransferTargets(string[] files)
    {
        var menu = new ContextMenuStrip { Renderer = new PeerRowRenderer() };
        var candidates = inputDevices.Values
            .Where(item => item.Id != config.DeviceId)
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (candidates.Count == 0)
        {
            menu.Items.Add(new ToolStripMenuItem(AppText.Text("menu.noOnlineDevice")) { Enabled = false });
        }
        foreach (var device in candidates)
        {
            var name = string.IsNullOrWhiteSpace(device.Name) ? AppText.Text("device.unknown") : device.Name;
            var item = new ToolStripMenuItem($"●  {name}")
            {
                ForeColor = PeerOnlineColor,
                Tag = device.Id
            };
            // 点击时菜单正在关闭，直接在回调里干活会撞上已被释放的菜单；先排队再做。
            var targetId = device.Id;
            var targetName = name;
            item.Click += (_, _) => dockTab.BeginInvoke(new Action(() => SendToDevice(files, targetId, targetName)));
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) =>
        {
            dockTab.SetMenuOpen(false);
            // 关闭回调里立刻 Dispose 会让菜单自身的收尾代码访问到已释放对象，延后一拍再扔。
            var closing = menu;
            dockTab.BeginInvoke(new Action(() => closing.Dispose()));
        };
        dockTab.SetMenuOpen(true);
        menu.Show(Cursor.Position);
    }

    private void PickAndSend(string target, string targetName)
    {
        using var dialog = new OpenFileDialog
        {
            Multiselect = true,
            Title = AppText.Text("menu.pickFiles"),
            CheckFileExists = true
        };
        if (dialog.ShowDialog() != DialogResult.OK || dialog.FileNames.Length == 0)
        {
            return;
        }
        SendToDevice(dialog.FileNames, target, targetName);
    }

    private void SendToDevice(string[] files, string target, string targetName)
    {
        if (transport is null)
        {
            RestartTransport();
        }
        if (transport is null)
        {
            status = AppText.Format("status.fileTransferFailed", "-");
            UpdateMenu();
            return;
        }
        var sentId = fileTransferCoordinator.SendFiles(files.ToList(), target, targetName);
        if (sentId is not null)
        {
            sendPercent = 0;
            RefreshDockSignal();
            TrackOutgoingFiles(files, sentId);
        }
    }

    /// <summary>悬浮条左键：把待领取的那一项放进剪贴板，用户随后在目标目录直接粘。</summary>
    private void ClaimDelivered()
    {
        var paths = deliveredPaths;
        if (paths is null || paths.Length == 0)
        {
            return;
        }
        try
        {
            var list = new StringCollection();
            foreach (var path in paths)
            {
                if (File.Exists(path) || Directory.Exists(path))
                {
                    list.Add(path);
                }
            }
            if (list.Count == 0)
            {
                deliveredPaths = null;
                dockTab.SetSignal(DockTabForm.Signal.Silent);
                return;
            }
            Clipboard.SetFileDropList(list);
            deliveredPaths = null;
            dockTab.SetSignal(DockTabForm.Signal.Silent);
            Diag.Write($"dock claim items={list.Count}");
        }
        catch (Exception ex)
        {
            Diag.Write($"dock claim failed: {ex.Message}");
        }
    }

    private void ChooseReceiveDirectory()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = AppText.Text("settings.receiveDirHint"),
            SelectedPath = Directory.Exists(config.ReceiveRoot) ? config.ReceiveRoot : ""
        };
        if (dialog.ShowDialog() != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            return;
        }
        config.ReceiveDirectory = dialog.SelectedPath;
        ConfigStore.Save(config);
        ApplyStorageSettings();
        UpdateMenu();
    }

    private void ShowConfiguration(bool firstRun = false)
    {
        using var form = new ConfigForm(config, firstRun);
        if (form.ShowDialog() != DialogResult.OK)
        {
            return;
        }

        var previousConfig = config.Clone();
        var nextConfig = form.Config;
        nextConfig.DeviceId = config.DeviceId;
        nextConfig.Normalize();

        var shouldRestartTransport = RequiresTransportRestart(previousConfig, nextConfig);
        var shouldSendHello = previousConfig.InputSharingEnabled != nextConfig.InputSharingEnabled;
        var shouldSyncInputConfig = previousConfig.ControlDeviceId != nextConfig.ControlDeviceId ||
            previousConfig.ControlDeviceAuto != nextConfig.ControlDeviceAuto;

        config = nextConfig;
        ConfigStore.Save(config);
        if (shouldRestartTransport)
        {
            pendingInputConfigSync = true;
            RestartTransport();
            return;
        }

        UpdateInputCoordinator(sendHello: shouldSendHello);
        if (shouldSyncInputConfig)
        {
            SyncInputConfig();
        }
        if (shouldSendHello)
        {
            RefreshScreenLayoutFormIfVisible();
        }
    }

    private bool RequiresTransportRestart(AppConfig previous, AppConfig next)
    {
        if (transport is null && CanStartTransport(next))
        {
            return true;
        }
        if (CanStartTransport(previous) != CanStartTransport(next))
        {
            return true;
        }
        if (previous.Mode != next.Mode || previous.Port != next.Port)
        {
            return true;
        }
        if ((previous.Mode == SyncMode.Client || next.Mode == SyncMode.Client) &&
            previous.Host != next.Host)
        {
            return true;
        }
        return false;
    }

    private static bool CanStartTransport(AppConfig item)
    {
        // The password is always required: it authenticates every message even
        // when transport encryption is turned off.
        if (string.IsNullOrEmpty(item.Password))
        {
            return false;
        }
        if (item.Mode == SyncMode.Client)
        {
            return !string.IsNullOrWhiteSpace(item.Host) && !NetworkAddress.IsLoopbackHost(item.Host);
        }
        return true;
    }

    private void RestartTransport()
    {
        Diag.Write($"restart transport: mode={config.Mode} host={config.Host} port={config.Port} pwd={!string.IsNullOrEmpty(config.Password)}");
        transport?.Dispose();
        peerCount = 0;
        fileTransferCoordinator.CancelAll();
        layoutWatchers.Clear();
        UpdateCursorReporting();
        UpdateInputCoordinator();

        // 传输层没有密码就不启动。旧配置可能把这一项留空，此时不能停下等用户去设置页填，
        // 否则装完只会看到「请设置同步密码」，连分享按钮给出的地址都没人接。
        if (string.IsNullOrEmpty(config.Password))
        {
            config.Password = Guid.NewGuid().ToString("N")[..12];
            ConfigStore.Save(config);
        }

        // 自愈：Mode 是 Client 却没有对端地址，说明这台机器还没连过任何设备，
        // 它本来就该当服务端被动等连入。早先版本默认 Client，升级上来的配置会卡在下一支，
        // 表现就是「分享出去的地址没人接」。这里直接纠正并落盘。
        if (config.Mode == SyncMode.Client && string.IsNullOrWhiteSpace(config.Host))
        {
            config.Mode = SyncMode.Server;
            ConfigStore.Save(config);
        }

        if (config.Mode == SyncMode.Client && string.IsNullOrWhiteSpace(config.Host))
        {
            Diag.Write("restart transport: abort, host empty");
            transport = null;
            status = AppText.Text("status.setServerLanIp");
            UpdateMenu();
            return;
        }

        if (config.Mode == SyncMode.Client && NetworkAddress.IsLoopbackHost(config.Host))
        {
            Diag.Write("restart transport: abort, loopback host");
            transport = null;
            status = AppText.Text("status.useLanIp");
            UpdateMenu();
            return;
        }

        transport = config.Mode == SyncMode.Server
            ? new ServerTransport(config.Port) { LocalDeviceId = config.DeviceId }
            : (ISyncTransport)new ClientTransport(config.Host, config.Port);

        transport.StatusChanged += text => OnUi(() =>
        {
            status = text;
            UpdateMenu();
        });
        // Each connection reads on its own task, so input frames arriving on the dedicated
        // channel are decrypted in parallel with (never behind) bulk clipboard/file frames.
        transport.MessageReceived += (payload, _) => HandleMessage(payload);
        transport.BinaryReceived += HandleBinaryFrameAsync;
        transport.PeerCountChanged += count => OnUi(() =>
        {
            var previousCount = peerCount;
            peerCount = count;
            UpdateInputCoordinator(sendHello: true);
            if (config.Mode == SyncMode.Server || pendingInputConfigSync)
            {
                SendInputConfig();
                pendingInputConfigSync = false;
            }
            if (isLocalLayoutWindowOpen)
            {
                BroadcastLayoutWatch(enabled: true);
            }
            // The server's rule table is canonical; push it whenever peers change so a newly
            // connected device starts (or an offline editor catches up) with the shared rules.
            if (config.Mode == SyncMode.Server && count > 0)
            {
                SendForwards();
            }
            // Re-announce our own listen state so a newly connected peer's status lights are
            // accurate without waiting for the next local change.
            if (count > 0)
            {
                SendForwardStatuses();
            }
            if (count == 0 && previousCount > 0)
            {
                ClearAllKnownPeers();
            }
        });
        Diag.Write($"restart transport: starting {(transport is ServerTransport ? "server" : "client")}");
        transport.Start();
        Diag.Write("restart transport: started");
        UpdateMenu();
    }

    private void StopTransport()
    {
        transport?.Dispose();
        transport = null;
        peerCount = 0;
        fileTransferCoordinator.CancelAll();
        layoutWatchers.Clear();
        UpdateCursorReporting();
        UpdateInputCoordinator();
        status = AppText.Text("status.stopped");
        UpdateMenu();
    }

    private const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunRegistryValueName = "TierHatch";
    private const string LegacyRunRegistryValueName = "ClipboardSync";

    /// An existing launch-at-login entry keeps working across updates only while the executable
    /// path is stable; the rename from ClipboardSyncWin.exe to ClipboardSync.exe broke that once,
    /// so rewrite a stale entry to wherever this process actually runs from.
    private static void RepairLaunchAtLoginPath()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: true);
            // 旧版以 ClipboardSync 为值名登记开机启动，改名后这个值会指向已不存在的 exe。
            key?.DeleteValue(LegacyRunRegistryValueName, throwOnMissingValue: false);
            if (key?.GetValue(RunRegistryValueName) is string current)
            {
                var expected = $"\"{Application.ExecutablePath}\"";
                if (!string.Equals(current, expected, StringComparison.OrdinalIgnoreCase))
                {
                    key.SetValue(RunRegistryValueName, expected);
                }
            }
        }
        catch
        {
            // Best effort; the menu toggle can still rewrite the entry.
        }
    }

    private static bool IsLaunchAtLoginEnabled()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath);
        return key?.GetValue(RunRegistryValueName) is not null;
    }

    private void ToggleLaunchAtLogin()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath);
            if (key.GetValue(RunRegistryValueName) is null)
            {
                key.SetValue(RunRegistryValueName, $"\"{Application.ExecutablePath}\"");
            }
            else
            {
                key.DeleteValue(RunRegistryValueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            status = ex.Message;
        }
        UpdateMenu();
    }

    private bool Publish(ClipboardContent content, bool recordHistory = true)
    {
        // 文本走 JSON 立即同步；图片和文件已在 ClipboardMonitor 里改走 offer + 分块通道，
        // 只有用户在对端点了那行才真正传输，所以这里只会遇到文本。
        if (!SendEncrypted(content.ToMessage(config.DeviceId)))
        {
            return false;
        }

        if (recordHistory)
        {
            AddHistory(content);
        }

        return true;
    }

    private void PublishClipboardImage(ClipboardImagePayload image, byte[] pixels)
    {
        var meta = new SyncMessage
        {
            Type = "clipboard",
            Origin = config.DeviceId,
            Kind = "image",
            Image = new ClipboardImagePayload
            {
                MimeType = image.MimeType,
                FileName = image.FileName,
                DataBase64 = "",
                Size = image.Size
            },
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        };
        PublishBulk(BulkFrame.Kind.ClipboardImage, meta, target: null, pixels);
    }

    /// Ships a file-transfer chunk as a targeted BulkFrame: metadata JSON with a null DataBase64,
    /// the chunk bytes as the binary payload.
    private void PublishFileChunk(FileTransferMessage message, byte[] data)
    {
        PublishBulk(BulkFrame.Kind.FileChunk, message, message.Target, data);
    }

    private void PublishBulk<T>(BulkFrame.Kind kind, T meta, string? target, byte[] payload)
    {
        byte[] frame;
        try
        {
            var metaBytes = JsonSerializer.SerializeToUtf8Bytes(meta, MessageJsonOptions);
            frame = BulkFrame.Encode(kind, metaBytes, config.DeviceId, target, payload, config.Password, config.EncryptTransport);
        }
        catch
        {
            OnUi(() =>
            {
                status = AppText.Text("status.encryptionFailed");
                UpdateMenu();
            });
            return;
        }

        if (frame.Length > ClipboardLimits.MaxWebSocketMessageBytes)
        {
            OnUi(() =>
            {
                status = AppText.Text("status.clipboardPayloadTooLarge");
                UpdateMenu();
            });
            return;
        }

        _ = transport?.SendBinaryAsync(frame, target);
    }

    private void PublishInput(InputMessage message)
    {
        _ = SendEncrypted(message, realtime: true, routedTo: message.Target, viaInputChannel: true);
    }

    private bool SendEncrypted<T>(T message, bool realtime = false, string? routedTo = null, bool viaInputChannel = false)
    {
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(message, MessageJsonOptions);
        byte[] envelopeBytes;
        try
        {
            // The password always authenticates the message; the setting only
            // chooses between AES-GCM encryption and the cheaper HMAC-signed
            // plaintext envelope for trusted networks.
            if (!config.EncryptTransport)
            {
                var envelope = CryptoBox.Sign(payloadBytes, config.Password);
                envelope.From = config.DeviceId;
                envelope.To = routedTo;
                envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, MessageJsonOptions);
            }
            else
            {
                var envelope = realtime
                    ? CryptoBox.EncryptRealtime(payloadBytes, config.Password)
                    : CryptoBox.Encrypt(payloadBytes, config.Password);
                envelope.From = config.DeviceId;
                envelope.To = routedTo;
                envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, MessageJsonOptions);
            }
        }
        catch
        {
            OnUi(() =>
            {
                status = AppText.Text("status.encryptionFailed");
                UpdateMenu();
            });
            return false;
        }

        if (envelopeBytes.Length > ClipboardLimits.MaxWebSocketMessageBytes)
        {
            OnUi(() =>
            {
                status = AppText.Text(realtime ? "status.inputPayloadTooLarge" : "status.clipboardPayloadTooLarge");
                UpdateMenu();
            });
            return false;
        }

        var payload = System.Text.Encoding.UTF8.GetString(envelopeBytes);
        _ = transport?.SendAsync(payload, routedTo, viaInputChannel);
        return true;
    }

    private void HandleMessage(string payload)
    {
        try
        {
            byte[] plaintext;
            MessageHeader? header;
            var envelope = JsonSerializer.Deserialize<EncryptedEnvelope>(payload, MessageJsonOptions);
            if (envelope is null)
            {
                return;
            }
            // Both envelope kinds prove knowledge of the sync password, so
            // either is accepted regardless of this device's own transport
            // setting; anything else is unauthenticated and dropped.
            if (envelope.Type == "encrypted")
            {
                plaintext = CryptoBox.Decrypt(envelope, config.Password);
            }
            else if (envelope.Type == "signed")
            {
                var signedEnvelope = JsonSerializer.Deserialize<SignedEnvelope>(payload, MessageJsonOptions);
                if (signedEnvelope is null)
                {
                    return;
                }
                plaintext = CryptoBox.Verify(signedEnvelope, config.Password);
            }
            else
            {
                return;
            }
            header = JsonSerializer.Deserialize<MessageHeader>(plaintext, MessageJsonOptions);

            switch (header?.Type)
            {
                case "clipboard":
                    OnUi(() => HandleClipboardMessage(plaintext));
                    break;
                case "input":
                    if (header.Kind == "cursor" && screenLayoutForm is not { IsDisposed: false, Visible: true })
                    {
                        return;
                    }
                    HandleInputMessage(plaintext);
                    break;
                case "tunnel":
                    HandleTunnelMessage(plaintext);
                    break;
                case "file":
                    HandleFileMessage(plaintext);
                    break;
            }
        }
        catch
        {
            return;
        }
    }

    private void HandleClipboardMessage(byte[] plaintext)
    {
        SyncMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<SyncMessage>(plaintext, MessageJsonOptions);
        }
        catch
        {
            return;
        }

        if (message?.Type != "clipboard" || message.Origin == config.DeviceId)
        {
            return;
        }

        var content = ClipboardContent.FromMessage(message);
        if (content is null)
        {
            return;
        }

        // 这里是网络接收线程，未必是 STA。剪贴板只能在 STA 线程上写，
        // 直接写会被运行时拒掉（异常还被吞了），表现就是"对端发了，本机粘贴是空的，历史里却有一条"。
        OnUi(() =>
        {
            if (!clipboardMonitor.ApplyContent(content))
            {
                return;
            }
            AddHistory(content);
            if (content.Kind == "files")
            {
                status = AppText.Text("status.filesReceived");
                UpdateMenu();
                notifyIcon.ShowBalloonTip(5000, AppText.Text("app.name"), AppText.Text("status.filesReceivedPasteHint"), ToolTipIcon.Info);
            }
        });
    }

    private void HandleInputMessage(byte[] plaintext)
    {
        InputMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<InputMessage>(plaintext, MessageJsonOptions);
        }
        catch
        {
            return;
        }

        if (message?.Type != "input" || message.Origin == config.DeviceId)
        {
            return;
        }

        if (IsRealtimeInputMessage(message))
        {
            HandleRealtimeInputMessage(message);
            return;
        }

        OnUi(() => HandleInputControlMessage(message));
    }

    private static bool IsRealtimeInputMessage(InputMessage message)
    {
        return message.Kind is "capture" or "mouseMove" or "mouseButton" or "mouseWheel" or "key";
    }

    private void HandleRealtimeInputMessage(InputMessage message)
    {
        lock (inputCoordinatorLock)
        {
            inputCoordinator.Handle(message);
        }
    }

    private void HandleInputControlMessage(InputMessage message)
    {
        if (message.Kind == "cursor")
        {
            if (ShouldHandleCursorMessage(message))
            {
                HandleCursorMessage(message);
            }
            return;
        }

        RememberInputDevice(message);

        if (message.Kind == "autoControlActivity")
        {
            HandleAutoControlActivity(message);
            return;
        }

        if (message.Kind == "config")
        {
            HandleInputConfig(message);
            return;
        }

        if (message.Kind == "layout")
        {
            HandleLayoutMessage(message);
            return;
        }

        if (message.Kind == "layoutForget")
        {
            HandleLayoutForgetMessage(message);
            return;
        }

        if (message.Kind == "layoutWatch")
        {
            HandleLayoutWatchMessage(message);
            return;
        }

        if (message.Kind == "forwards")
        {
            HandleForwardsMessage(message);
            return;
        }

        if (message.Kind == "forwardStatus")
        {
            HandleForwardStatusMessage(message);
            return;
        }

        if (message.Kind == "hello" && config.Mode == SyncMode.Client && message.Role == "server")
        {
            if (!string.IsNullOrEmpty(message.ControlDeviceId) &&
                (config.ControlDeviceId != message.ControlDeviceId ||
                 config.ControlDeviceAuto != (message.ControlDeviceAuto ?? false)))
            {
                config.ControlDeviceId = message.ControlDeviceId;
                config.ControlDeviceAuto = message.ControlDeviceAuto ?? false;
                ConfigStore.Save(config);
                UpdateInputCoordinator();
            }
        }

        lock (inputCoordinatorLock)
        {
            inputCoordinator.Handle(message);
        }
        if (message.Kind == "hello" && config.Mode == SyncMode.Server)
        {
            SendInputHello();
        }
    }

    private bool ShouldHandleCursorMessage(InputMessage message)
    {
        if (message.Cursor is null || screenLayoutForm is not { IsDisposed: false, Visible: true })
        {
            return false;
        }

        var key = $"{message.Origin}\0{message.Cursor.ScreenId}";
        var now = DateTimeOffset.UtcNow;
        if (lastCursorMessageAt.TryGetValue(key, out var lastSeen) && now - lastSeen < CursorReceiveInterval)
        {
            return false;
        }

        lastCursorMessageAt[key] = now;
        return true;
    }

    private void HandleInputConfig(InputMessage message)
    {
        if (config.Mode == SyncMode.Server)
        {
            if (message.Role != "client")
            {
                return;
            }
            ApplyInputConfig(message);
            SendInputConfig();
            return;
        }

        if (message.Role == "server")
        {
            ApplyInputConfig(message);
        }
    }

    private bool ApplyInputConfig(InputMessage message)
    {
        if (string.IsNullOrEmpty(message.ControlDeviceId))
        {
            return false;
        }
        var controlDeviceAuto = message.ControlDeviceAuto ?? false;
        if (config.ControlDeviceId == message.ControlDeviceId && config.ControlDeviceAuto == controlDeviceAuto)
        {
            return false;
        }
        config.ControlDeviceId = message.ControlDeviceId;
        config.ControlDeviceAuto = controlDeviceAuto;
        ConfigStore.Save(config);
        UpdateInputCoordinator();
        return true;
    }

    /// Auto election stays server-authoritative. A child can report only local physical mouse
    /// activity; the server verifies that the reporting peer has input sharing enabled before
    /// committing and broadcasting the new active controller.
    private void HandleAutoControlActivity(InputMessage message)
    {
        if (config.Mode != SyncMode.Server)
        {
            return;
        }
        if (message.Role != "client" || !config.InputSharingEnabled ||
            !config.ControlDeviceAuto || !inputDevices.TryGetValue(message.Origin, out var device) ||
            device.InputEnabled != true)
        {
            System.Diagnostics.Trace.WriteLine($"Ignoring Auto-control mouse activity from {message.Origin}.");
            return;
        }
        ElectAutoControlDevice(message.Origin);
    }

    private void HandleLocalPhysicalMouseActivity()
    {
        if (!config.ControlDeviceAuto || !config.InputSharingEnabled || peerCount == 0)
        {
            return;
        }
        if (config.Mode == SyncMode.Server)
        {
            ElectAutoControlDevice(config.DeviceId);
            return;
        }
        if (transport is null)
        {
            return;
        }
        System.Diagnostics.Trace.WriteLine("Requesting Auto control election from local physical mouse input.");
        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "autoControlActivity",
            Role = "client",
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void ElectAutoControlDevice(string controlDeviceId)
    {
        if (!config.ControlDeviceAuto || config.ControlDeviceId == controlDeviceId)
        {
            return;
        }
        config.ControlDeviceId = controlDeviceId;
        ConfigStore.Save(config);
        System.Diagnostics.Trace.WriteLine(
            $"Auto control elected {controlDeviceId[..Math.Min(8, controlDeviceId.Length)]} after physical mouse input.");
        UpdateInputCoordinator();
        SendInputConfig();
    }

    private void UpdateInputCoordinator(bool sendHello = false)
    {
        lock (inputCoordinatorLock)
        {
            inputCoordinator.Update(config, config.Mode, peerCount, DeviceEnabledMap(), DeviceDisplayNames());
        }
        // Piggybacks on this catch-all "config/peers changed" hook so forward listeners follow
        // transport state and peer presence without a parallel set of call sites.
        UpdatePortForwardCoordinator();
        UpdateMenu();
        if (sendHello)
        {
            SendInputHello();
        }
    }

    private void SendInputHello()
    {
        if (transport is null)
        {
            return;
        }
        // Resolved before taking the lock: interface enumeration can take hundreds of
        // milliseconds, and the receive thread needs this same lock to inject every remote
        // mouse event — computing it under the lock froze the cursor on each heartbeat.
        var deviceName = LocalDeviceName;
        var deviceAddress = NetworkAddress.LocalLanIPv4Address();
        InputMessage hello;
        lock (inputCoordinatorLock)
        {
            hello = inputCoordinator.MakeHello(deviceName, deviceAddress);
        }
        PublishInput(hello);
    }

    private void SendInputConfig()
    {
        if (transport is null)
        {
            return;
        }

        PublishInput(new InputMessage
        {
            Type = "input",
            Origin = config.DeviceId,
            Kind = "config",
            Role = config.Mode == SyncMode.Server ? "server" : "client",
            DeviceName = LocalDeviceName,
            DeviceAddress = NetworkAddress.LocalLanIPv4Address(),
            ControlDeviceId = EffectiveControlDeviceId,
            ControlDeviceAuto = config.ControlDeviceAuto,
            SentAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0
        });
    }

    private void SyncInputConfig()
    {
        pendingInputConfigSync = true;
        SendInputConfig();
        if (transport is not null)
        {
            pendingInputConfigSync = false;
        }
    }

    private static string TextPreview(string text)
    {
        var line = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        while (line.Contains("  "))
        {
            line = line.Replace("  ", " ");
        }
        return line.Length <= 34 ? line : line[..34] + "…";
    }

    private static string FileRowTitle(List<FileTransferFileInfo> files)
    {
        var names = files
            .Select(file => Path.GetFileName(file.Name))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();
        if (names.Count == 0)
        {
            return AppText.Text("app.name");
        }
        return names.Count == 1 ? names[0]! : $"{names[0]} 等 {names.Count} 个文件";
    }

    /// <summary>「文件」栏只保留最近的十几行，避免无限增长。</summary>
    private void PruneFileRows()
    {
        if (pendingOffers.Count <= 12)
        {
            return;
        }
        foreach (var pair in pendingOffers.OrderBy(pair => pair.Value.CreatedAt).Take(pendingOffers.Count - 12).ToList())
        {
            if (!pair.Value.Completed && pair.Value.Started && pair.Value.Direction == "down")
            {
                continue;
            }
            pendingOffers.Remove(pair.Key);
        }
    }

    /// <summary>本机发出的文件也在「文件」栏留一行，行尾是上箭头。</summary>
    private void TrackOutgoingFiles(IReadOnlyList<string> paths, string transferId)
    {
        long total = 0;
        var names = new List<string>();
        foreach (var path in paths)
        {
            try
            {
                var info = new FileInfo(path);
                total += info.Exists ? info.Length : 0;
                names.Add(info.Name);
            }
            catch (Exception)
            {
                names.Add(Path.GetFileName(path));
            }
        }
        PruneFileRows();
        // 上一条发出的 offer 已经被新的一次覆盖，面板上不再保留它的残留行。
        foreach (var stale in pendingOffers
                     .Where(pair => pair.Key.StartsWith("out-", StringComparison.Ordinal) && !pair.Value.Completed)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            pendingOffers.Remove(stale);
        }
        var id = "out-" + transferId;
        pendingOffers[id] = new PendingRowState
        {
            Title = names.Count == 1 ? names[0] : $"{names[0]} 等 {names.Count} 个文件",
            Detail = $"{FormatBytes(total)} · 已发出，等对端接收",
            Direction = "up",
            Started = false
        };
        shellForm?.RefreshView();
    }

    private void AddHistory(ClipboardContent content)
    {
        var signature = content.Signature;
        history.RemoveAll(item => item.Content.Signature == signature);
        history.Insert(0, new ClipboardHistoryEntry { Content = content });
        if (history.Count > ClipboardLimits.HistoryLimit)
        {
            history.RemoveRange(ClipboardLimits.HistoryLimit, history.Count - ClipboardLimits.HistoryLimit);
        }
        PruneHistoryThumbnails();
        shellForm?.RefreshView();
    }

    /// Disposes thumbnails for dropped entries. Call before the panel reads the list so no menu
    /// item still references a disposed image.
    private void PruneHistoryThumbnails()
    {
        var liveIds = history.Select(entry => entry.Id).ToHashSet();
        foreach (var staleId in historyThumbnails.Keys.Where(id => !liveIds.Contains(id)).ToList())
        {
            historyThumbnails[staleId].Dispose();
            historyThumbnails.Remove(staleId);
        }
    }

    private Image? HistoryThumbnail(ClipboardHistoryEntry entry)
    {
        if (entry.Content.Kind != "image" || entry.Content.Image is null)
        {
            return null;
        }
        if (historyThumbnails.TryGetValue(entry.Id, out var cached))
        {
            return cached;
        }

        try
        {
            var bytes = Convert.FromBase64String(entry.Content.Image.DataBase64);
            using var stream = new MemoryStream(bytes);
            using var source = Image.FromStream(stream);
            const int maxSide = 40;
            var scale = Math.Min(1.0, Math.Min((double)maxSide / source.Width, (double)maxSide / source.Height));
            var width = Math.Max(1, (int)Math.Round(source.Width * scale));
            var height = Math.Max(1, (int)Math.Round(source.Height * scale));
            var thumbnail = new Bitmap(width, height);
            using (var graphics = Graphics.FromImage(thumbnail))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(source, new Rectangle(0, 0, width, height));
            }
            historyThumbnails[entry.Id] = thumbnail;
            return thumbnail;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void UseHistoryItem(Guid id)
    {
        var entry = history.FirstOrDefault(item => item.Id == id);
        if (entry is null)
        {
            return;
        }

        if (!clipboardMonitor.ApplyContent(entry.Content))
        {
            status = AppText.Text("status.restoreHistoryFailed");
            UpdateMenu();
            return;
        }

        AddHistory(entry.Content);
        Publish(entry.Content, recordHistory: false);
    }

    private void OnUi(Action action)
    {
        void Run()
        {
            try
            {
                action();
            }
            catch
            {
                // Ignore stale or malformed network/UI callbacks.
            }
        }

        if (SynchronizationContext.Current == uiContext)
        {
            Run();
        }
        else
        {
            uiContext.Post(_ => Run(), null);
        }
    }
}
