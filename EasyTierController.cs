using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace TierHatch;

/// <summary>组网方式。决定 TierHatch 要不要自己拉起 easytier-core。</summary>
internal enum NetworkMode
{
    /// <summary>自动：本机已经有别的 EasyTier 在跑就复用它，否则自己启动。</summary>
    Auto = 0,

    /// <summary>总是启动内置 EasyTier。适合所有设备都没组过网的场景。</summary>
    Builtin = 1,

    /// <summary>
    /// 不启动任何 EasyTier，直接使用系统已有的路由。
    /// 适用：家里路由器已经代理了本网段、本机还有官方 GUI 管着一套网络、
    /// 或者公司网关已经把虚拟网打进内网——这些情况下再起一个内核
    /// 只会抢路由表和 RPC 端口，没有收益。
    /// </summary>
    External = 2,
}

/// <summary>EasyTier 组网参数。与 Tailscale 的差别在于：没有账号，只有网络名 + 网络密钥。</summary>
internal sealed class EasyTierConfig
{
    /// <summary>组网方式。默认自动判断。</summary>
    public NetworkMode Mode { get; set; } = NetworkMode.Auto;

    public string NetworkName { get; set; } = "";
    public string NetworkSecret { get; set; } = "";

    /// <summary>共享/中转节点，例如 tcp://et1.fuis.top:11010。</summary>
    public List<string> Peers { get; set; } = new(EasyTierConfig.DefaultPeers);

    /// <summary>本机虚拟 IPv4，必须落在 <see cref="Subnet"/> 内，且全网唯一。</summary>
    public string Ipv4 { get; set; } = "";

    public string Hostname { get; set; } = "";

    /// <summary>虚拟网段。刻意避开 10.0/10.1 这些企业网常见段。</summary>
    public string Subnet { get; set; } = "10.241.0.0/24";

    /// <summary>免 TUN 模式：不建虚拟网卡，也就不需要管理员权限。</summary>
    public bool NoTun { get; set; }

    /// <summary>
    /// 默认共享节点。官方的 public.easytier.cn 已不再解析（公共 DNS 全部返回 NXDOMAIN，
    /// 2026-12 实测），沿用会让新装机永远连不上任何节点，界面却显示"正在启动"。
    /// 这里配三个社区节点：单点掉线时仍能发现对端，而且它们都允许中转。
    /// </summary>
    public static readonly string[] DefaultPeers =
    {
        "tcp://easytier.weiai.org.cn:11010",
        "tcp://et1.fuis.top:11010",
        "tcp://183.230.36.171:11010",
    };

    public const string DefaultPeer = "tcp://easytier.weiai.org.cn:11010";

    public bool IsUsable =>
        NetworkName.Trim().Length > 0 && NetworkSecret.Trim().Length > 0;

    public EasyTierConfig Clone() => new()
    {
        Mode = Mode,
        NetworkName = NetworkName,
        NetworkSecret = NetworkSecret,
        Peers = new List<string>(Peers),
        Ipv4 = Ipv4,
        Hostname = Hostname,
        Subnet = Subnet,
        NoTun = NoTun
    };
}

internal sealed class EtPeer
{
    public string Host = "";
    public string Ip = "";
    public string Cost = "";
    public string NatType = "";
    public bool Online;
    public bool IsSelf;
}

internal sealed class EtStatus
{
    public bool Running;

    /// <summary>本机没有自己管的节点，走的是系统已有路由。此时 Running 恒为 false，
    /// 但界面不该显示"已停止"——它没停，只是不归本程序驱动。</summary>
    public bool External;

    public string Ips = "";
    public string Host = "";
    public string NatType = "";
    public List<EtPeer> Peers = new();
}

/// <summary>
/// EasyTier 菜单组：启动、停止、状态、设备列表。
/// 与 Tailscale 版本的结构对齐，方便主程序无感替换；差异集中在三点：
/// 1) 不再有登录流程，组网参数就是 network-name / network-secret；
/// 2) 没有系统服务，easytier-core.exe 作为子进程由本程序托管；
/// 3) 状态来源是 easytier-cli 的表格输出，本机 IP 优先从虚拟网卡读取。
/// </summary>
internal sealed class EasyTierController
{
    private const int RpcPort = 15888;

    private static readonly Regex TableRowRegex = new(@"^\|(.+)\|\s*$", RegexOptions.Compiled);

    private readonly string etDir;
    private readonly ToolStripMenuItem rootItem = new("EasyTier");
    private readonly ToolStripMenuItem stateItem = new("状态：读取中") { Enabled = false };
    private readonly ToolStripMenuItem selfItem = new("本设备：—") { Enabled = false };
    private readonly ToolStripMenuItem devicesItem = new("网络设备");
    private readonly ToolStripMenuItem nodeItem = new("共享节点");
    private readonly ToolStripMenuItem identityItem = new("组网信息");
    private readonly ToolStripMenuItem modeItem = new("组网方式");
    private readonly ToolStripMenuItem modeAuto = new("自动判断");
    private readonly ToolStripMenuItem modeBuiltin = new("使用内置 EasyTier");
    private readonly ToolStripMenuItem modeExternal = new("复用系统已有组网");
    private readonly ToolStripMenuItem connectItem = new("启动 EasyTier");
    private readonly ToolStripMenuItem disconnectItem = new("停止 EasyTier");

    private bool refreshing;
    private bool running;
    private string selfIps = "";
    private string selfHost = "";
    private string natType = "";
    private string deviceSignature = "";
    private string nodeSignature = "";
    private int onlinePeers;
    private EtStatus snapshot = new();
    private Process? coreProcess;

    /// <summary>自己曾经成功拉起过内核。一旦为真，这个内核就永远归本程序管：
    /// 它崩了要重启，不能因为残留的虚拟网卡把它误判成"别人建好的网"而放手不管。</summary>
    private bool coreOwnedOnce;

    /// <summary>防重入：watchdog、开机自启、菜单点击可能同时想启动内核。</summary>
    private int starting;

    private System.Threading.Timer? watchdog;
    private int watchdogBusy;
    private DateTime lastAutoRestart = DateTime.MinValue;
    private int autoRestartFails;

    public string SelfIp => selfIps;

    /// <summary>内嵌的 easytier-core 版本，读取失败时报未知。</summary>
    public string CoreVersion
    {
        get
        {
            try
            {
                var path = Exe("easytier-core.exe");
                if (!File.Exists(path))
                {
                    return "未安装";
                }

                var info = FileVersionInfo.GetVersionInfo(path);
                var text = info.FileVersion ?? info.ProductVersion;
                return string.IsNullOrWhiteSpace(text) ? "未知" : text.Trim();
            }
            catch
            {
                return "未知";
            }
        }
    }

    /// <summary>把后台查询结果送回 UI 线程；由主程序在窗体创建后设置。</summary>
    public Control? Anchor { get; set; }

    public event Action? StateChanged;

    public EasyTierConfig Config { get; private set; } = new();

    /// <summary>解析后的实际组网方式。<see cref="NetworkMode.Auto"/> 会在加载与启动时落定。</summary>
    public NetworkMode EffectiveMode { get; private set; } = NetworkMode.Auto;

    /// <summary>
    /// 判定这次到底要不要自己起内核。只做本地可判定的事，不去探测 RPC 端口——
    /// 那个探测有超时，放进 UI 刷新路径会卡界面。
    /// </summary>
    private NetworkMode ResolveMode()
    {
        if (Config.Mode != NetworkMode.Auto)
        {
            return Config.Mode;
        }

        // 自己拉起过的内核，哪怕已经挂了，也还归自己管。
        // 它崩溃时虚拟网卡常常残留几秒到几分钟，按"网卡在就是别人的网"判断会直接放手，
        // 于是节点永久掉线而程序毫不知情——ANZHE 那天就是这么掉了一整天。
        if (coreOwnedOnce)
        {
            return NetworkMode.Builtin;
        }

        // 自己拉起的核心还活着，显然走内置。
        if (coreProcess is { HasExited: false })
        {
            return NetworkMode.Builtin;
        }

        // 本机已经存在 EasyTier 虚拟网卡，说明有别的实例把网建好了
        // （官方 GUI、系统服务，或者上次没退干净）。再起一个会抢路由表。
        if (NetworkAddress.OverlayIPv4Address() is not null)
        {
            return NetworkMode.External;
        }

        return NetworkMode.Builtin;
    }

    public EasyTierController()
    {
        etDir = ResolveEasyTierDir();
        LoadConfig();
        connectItem.Click += (_, _) => BeginConnect();
        disconnectItem.Click += (_, _) => Stop();

        modeAuto.Click += (_, _) => SetMode(NetworkMode.Auto);
        modeBuiltin.Click += (_, _) => SetMode(NetworkMode.Builtin);
        modeExternal.Click += (_, _) => SetMode(NetworkMode.External);
        modeItem.DropDownItems.Add(modeAuto);
        modeItem.DropDownItems.Add(modeBuiltin);
        modeItem.DropDownItems.Add(modeExternal);

        rootItem.DropDownItems.Add(stateItem);
        rootItem.DropDownItems.Add(selfItem);
        rootItem.DropDownItems.Add(devicesItem);
        rootItem.DropDownItems.Add(nodeItem);
        rootItem.DropDownItems.Add(new ToolStripSeparator());
        rootItem.DropDownItems.Add(modeItem);
        identityItem.Click += (_, _) => ShowIdentity();
        rootItem.DropDownItems.Add(identityItem);
        rootItem.DropDownItems.Add(new ToolStripSeparator());
        rootItem.DropDownItems.Add(connectItem);
        rootItem.DropDownItems.Add(disconnectItem);
        ApplyLabels();
        EnsureWatchdog();
    }

    public ToolStripMenuItem Menu => rootItem;

    // ---------- 配置 ----------

    private static string ConfigPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TierHatch", "easytier.json");

    private void LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var loaded = JsonSerializer.Deserialize<EasyTierConfig>(File.ReadAllText(ConfigPath));
                if (loaded is not null)
                {
                    Config = loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Trace("config load failed: " + ex.Message);
        }

        // 首次启动会在这里生成组网身份，必须立刻落盘。
        // 否则每次启动都换一套密钥，之前发出去的连接码全部失效。
        // 先落定组网方式：Normalize 要靠它决定该不该生成本机身份。
        EffectiveMode = ResolveMode();

        if (Normalize())
        {
            SaveConfig();
        }

        ApplyLabels();
    }

    /// <summary>把反序列化可能留下的空值补齐；ipv4 依赖 subnet，所以要按顺序来。</summary>
    /// <returns>补齐过程中是否改动了配置，调用方据此决定要不要回写。</returns>
    private bool Normalize()
    {
        var changed = false;
        Config.NetworkName ??= "";
        Config.NetworkSecret ??= "";
        Config.Hostname = string.IsNullOrWhiteSpace(Config.Hostname)
            ? SanitizeHostname(Environment.MachineName)
            : SanitizeHostname(Config.Hostname);

        Config.Subnet = string.IsNullOrWhiteSpace(Config.Subnet) ? "10.241.0.0/24" : Config.Subnet.Trim();

        Config.Peers ??= new List<string>();
        Config.Peers.RemoveAll(p => string.IsNullOrWhiteSpace(p));
        if (Config.Peers.Count == 0)
        {
            Config.Peers.AddRange(EasyTierConfig.DefaultPeers);
        }

        if (string.IsNullOrWhiteSpace(Config.Ipv4))
        {
            Config.Ipv4 = SuggestIpv4();
            changed = true;
        }

        // 告诉地址发现层本网用哪个网段：wintun 适配器的描述名里不含 easytier，
        // 只按名字找会漏掉自己刚建的那块网卡。
        NetworkAddress.SetOverlaySubnet(Config.Subnet);

        // 外部组网不需要本机身份——网是别人建的，这套网络名和密钥在本地不生效。
        // 生成了反而会让人看到一套假的凭据。
        if (EffectiveMode == NetworkMode.External)
        {
            return changed;
        }

        // EasyTier 没有账号体系，组网身份就是「网络名 + 密钥」这两个字符串。
        // 为空时必须给一套随机值，否则点「分享连接信息」只会导出一条缺 net/sec 的半截码：
        // 对方导入后看着成功、实际连不上，还查不出原因。
        if (string.IsNullOrWhiteSpace(Config.NetworkName))
        {
            Config.NetworkName = "th-" + RandomToken(6);
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(Config.NetworkSecret))
        {
            Config.NetworkSecret = RandomToken(16);
            changed = true;
        }

        return changed;
    }

    /// <summary>从加密随机源取小写十六进制串，用于网络名后缀与网络密钥。</summary>
    private static string RandomToken(int bytes)
    {
        var buf = new byte[bytes];
        RandomNumberGenerator.Fill(buf);
        return Convert.ToHexString(buf).ToLowerInvariant();
    }

    public void SaveConfig()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            File.WriteAllText(ConfigPath,
                JsonSerializer.Serialize(Config, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            Trace("config save failed: " + ex.Message);
        }
    }

    /// <summary>导入连接码后整体替换组网参数；正在跑的话先停再起。</summary>
    public void ApplyConfig(EasyTierConfig config, bool restart = true)
    {
        var wasRunning = running;
        Config = config;
        EffectiveMode = ResolveMode();
        Normalize();
        SaveConfig();
        ApplyLabels();

        if (restart && wasRunning)
        {
            Stop();
            Start();
        }
    }

    private static string SanitizeHostname(string name)
    {
        var clean = new string((name ?? "").Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
        return clean.Length == 0 ? "tierhatch" : clean.ToLowerInvariant();
    }

    /// <summary>在配置网段里挑一个随机主机位，避免所有设备都落在 .1。</summary>
    private string SuggestIpv4()
    {
        try
        {
            var parts = Config.Subnet.Split('/')[0].Split('.');
            if (parts.Length >= 3)
            {
                var prefix = $"{parts[0]}.{parts[1]}.{parts[2]}.";
                return prefix + Random.Shared.Next(2, 250);
            }
        }
        catch
        {
        }

        return "10.241.0.2";
    }

    private static string ResolveEasyTierDir()
    {
        var candidates = new List<string>();
        try
        {
            var parent = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
            if (parent is not null)
            {
                candidates.Add(Path.Combine(parent.FullName, "EasyTier"));
            }
        }
        catch
        {
        }

        candidates.Add(Path.Combine(AppContext.BaseDirectory, "EasyTier"));
        candidates.Add(AppContext.BaseDirectory);
        foreach (var dir in candidates)
        {
            if (File.Exists(Path.Combine(dir, "easytier-core.exe")))
            {
                return dir;
            }
        }

        return candidates[0];
    }

    private string Exe(string name) => Path.Combine(etDir, name);

    // ---------- 进程 ----------

    public void EnsureBackend() => EnsureBackend(false);

    public void EnsureBackendNow() => EnsureBackend(true);

    private DateTime lastKick = DateTime.MinValue;

    private void EnsureBackend(bool force)
    {
        if (!force && (DateTime.UtcNow - lastKick).TotalSeconds < 20)
        {
            return;
        }

        lastKick = DateTime.UtcNow;
        if (RpcAlive())
        {
            // 端口通了，但可能是上一次运行留下的内核：句柄不在自己手里，看门狗也不会管它。
            // 收回来重开一个，否则整台机器只是"看起来在组网"，出了问题没人负责。
            if (coreProcess is { HasExited: false } || !TryReclaimOrphanCore())
            {
                return;
            }

            Trace("backend: orphan core reclaimed");
        }

        if (!Config.IsUsable)
        {
            Trace("backend skipped: network name/secret empty");
            return;
        }

        Start();
    }

    /// <summary>菜单里的"启动"入口。外部模式下点击，表示"我要自己组网"，把模式钉死为内置。</summary>
    private void BeginConnect()
    {
        if (EffectiveMode == NetworkMode.External)
        {
            Config.Mode = NetworkMode.Builtin;
            SaveConfig();
            EffectiveMode = ResolveMode();
        }

        Start();
    }

    /// <summary>切换组网方式：先把旧模式收干净，再按新方式重新开始。</summary>
    private void SetMode(NetworkMode mode)
    {
        if (Config.Mode == mode)
        {
            return;
        }

        var wasActive = running || EffectiveMode == NetworkMode.External;
        if (running)
        {
            Stop();
        }

        Config.Mode = mode;
        SaveConfig();
        EffectiveMode = ResolveMode();
        ApplyLabels();
        Refresh();

        // Stop 是后台杀进程，立刻 Start 会撞上还没退干净的旧内核（RPC 端口仍被占）。
        // 留一点时间给它收尾。
        if (wasActive && EffectiveMode != NetworkMode.External)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(1500).ConfigureAwait(false);
                RunOnUi(Start);
            });
        }
    }

    private static string ModeLabel(NetworkMode mode) => mode switch
    {
        NetworkMode.External => "复用系统组网",
        NetworkMode.Builtin => "内置 EasyTier",
        _ => "自动"
    };

    public void Start()
    {
        if (Interlocked.CompareExchange(ref starting, 1, 0) != 0)
        {
            Trace("start skipped: already starting");
            return;
        }

        try
        {
            StartCore();
        }
        catch (Exception ex)
        {
            Volatile.Write(ref starting, 0);
            Trace("start failed: " + ex.Message);
        }
    }

    private void StartCore()
    {
        // 上一次运行可能留下孤儿内核：本程序退出了，easytier-core 还在跑，TUN 网卡也还在。
        // 它占着 15888 与网卡，会让下面的 ResolveMode 把自己判成"复用系统已有组网"而彻底放手。
        // 所以在落定组网方式之前，先把属于自己的那个回收掉。
        if (RpcAlive() && coreProcess is not { HasExited: false } && TryReclaimOrphanCore())
        {
            Trace("start: orphan core reclaimed before mode resolve");
        }

        EffectiveMode = ResolveMode();

        if (EffectiveMode == NetworkMode.External)
        {
            // 外部组网：本机不建 TUN、不起内核。能不能通由系统路由决定，
            // 这里既不该假装在管它，也不该伪造"已连接"。
            Trace("start skipped: external network mode");
            ApplyLabels();
            return;
        }

        if (RpcAlive())
        {
            // RPC 活着不等于"这是我们的节点"：别的 EasyTier 实例也可能占着 15888。
            // 自己的进程不在、端口却通，说明撞上了别人的内核，
            // 这时盲目复用会读到完全另一个网络的状态。
            if (coreProcess is not { HasExited: false })
            {
                Trace("start aborted: rpc port held by another instance");
                return;
            }

            Trace("start skipped: rpc already alive");
            return;
        }

        if (!Config.IsUsable)
        {
            Trace("start aborted: config not usable");
            return;
        }

        if (!File.Exists(Exe("easytier-core.exe")))
        {
            Trace("start aborted: easytier-core.exe missing in " + etDir);
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var info = new ProcessStartInfo(Exe("easytier-core.exe"))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = etDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                info.ArgumentList.Add("--network-name");
                info.ArgumentList.Add(Config.NetworkName);
                info.ArgumentList.Add("--network-secret");
                info.ArgumentList.Add(Config.NetworkSecret);
                info.ArgumentList.Add("--hostname");
                info.ArgumentList.Add(Config.Hostname);
                info.ArgumentList.Add("-i");
                info.ArgumentList.Add(Config.Ipv4);
                info.ArgumentList.Add("--rpc-portal");
                info.ArgumentList.Add($"127.0.0.1:{RpcPort}");

                foreach (var peer in Config.Peers.Where(p => !string.IsNullOrWhiteSpace(p)))
                {
                    info.ArgumentList.Add("-p");
                    info.ArgumentList.Add(peer.Trim());
                }

                if (Config.NoTun)
                {
                    info.ArgumentList.Add("--no-tun");
                }

                var process = Process.Start(info);
                if (process is null)
                {
                    return;
                }

                coreProcess = process;
                coreOwnedOnce = true;
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) =>
                {
                    // 崩溃必须留痕。不留的话，下一次只能靠「就是连不上」这种体感去发现。
                    var code = -1;
                    try
                    {
                        code = process.ExitCode;
                    }
                    catch
                    {
                    }

                    Trace($"core exited pid={process.Id} code={code}");
                };
                // 把 core 的日志接进自己的日志，排障时只翻一个文件。
                process.OutputDataReceived += (_, e) => { if (e.Data is not null) Trace("core> " + e.Data); };
                process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Trace("core! " + e.Data); };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                Trace($"core started pid={process.Id} net={Config.NetworkName} ip={Config.Ipv4}");

                Thread.Sleep(1500);
                Refresh();
            }
            catch (Exception ex)
            {
                Trace("start failed: " + ex.Message);
            }
            finally
            {
                Volatile.Write(ref starting, 0);
            }
        });
    }

    // ---------- 自愈 ----------

    /// <summary>
    /// 回收孤儿内核：占着 RPC 端口、但进程句柄不在本程序手里的 easytier-core。
    /// 只在可执行文件路径与本安装目录一致时才动手——本机若装了官方 EasyTier，
    /// 那是别人的网，杀了等于替别人断网。
    /// </summary>
    private bool TryReclaimOrphanCore()
    {
        try
        {
            var pid = RpcOwnerPid();
            if (pid <= 0)
            {
                return false;
            }

            using var proc = Process.GetProcessById(pid);
            var path = proc.MainModule?.FileName;
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            var expected = Exe("easytier-core.exe");
            if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            Trace($"reclaim: killing orphan core pid={pid}");
            proc.Kill(entireProcessTree: true);
            proc.WaitForExit(5000);
            coreProcess = null;

            // 这颗内核本来就是本程序拉起来的，接下来归自己管。
            // 不设这个标记，下面 ResolveMode 会被它残留的虚拟网卡骗成 External 而直接放手。
            coreOwnedOnce = true;
            return true;
        }
        catch (Exception ex)
        {
            Trace("reclaim failed: " + ex.Message);
            return false;
        }
    }

    /// <summary>找出监听 RPC 端口的进程号。0 表示没找到。</summary>
    private int RpcOwnerPid()
    {
        try
        {
            var info = new ProcessStartInfo("netstat", "-ano -p TCP")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var proc = Process.Start(info);
            if (proc is null)
            {
                return 0;
            }

            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(4000);

            var needle = ":" + RpcPort;
            foreach (var line in output.Split('\n'))
            {
                var text = line.Trim();
                if (!text.Contains("LISTENING", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var parts = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5)
                {
                    continue;
                }

                if (!parts[1].EndsWith(needle, StringComparison.Ordinal))
                {
                    continue;
                }

                if (int.TryParse(parts[^1], out var pid))
                {
                    return pid;
                }
            }
        }
        catch (Exception ex)
        {
            Trace("rpc owner lookup failed: " + ex.Message);
        }

        return 0;
    }

    /// <summary>
    /// 内核保活。easytier-core 是普通子进程，会被内存压力、系统更新、休眠唤醒杀掉，
    /// 而它一死整机就永久脱离组网——用户不会知道，只会觉得"这台机器连不上"。
    /// 每 5 秒看一眼，没了就按退避拉起来。
    /// </summary>
    private void EnsureWatchdog()
    {
        watchdog ??= new System.Threading.Timer(_ => WatchdogTick(), null, 5000, 5000);
    }

    private void WatchdogTick()
    {
        if (Interlocked.CompareExchange(ref watchdogBusy, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (coreProcess is { HasExited: false })
            {
                autoRestartFails = 0;
                return;
            }

            // 内核不在，重新落定一次组网方式：可能用户刚在这台机器上装了官方 EasyTier。
            EffectiveMode = ResolveMode();
            if (EffectiveMode == NetworkMode.External)
            {
                return;
            }

            if (!Config.IsUsable)
            {
                return;
            }

            // 端口被别人的 EasyTier 占着，那不是我们的节点，不该抢；
// 但如果占着的是本目录里的孤儿内核，就收回来继续往下重启。
            if (RpcAlive() && !TryReclaimOrphanCore())
            {
                return;
            }

            var waitSeconds = autoRestartFails switch
            {
                0 => 5,
                < 3 => 20,
                _ => 60
            };

            if ((DateTime.UtcNow - lastAutoRestart).TotalSeconds < waitSeconds)
            {
                return;
            }

            lastAutoRestart = DateTime.UtcNow;
            autoRestartFails++;
            Trace($"watchdog: core down, restart attempt={autoRestartFails}");
            Start();
        }
        catch (Exception ex)
        {
            Trace("watchdog failed: " + ex.Message);
        }
        finally
        {
            Volatile.Write(ref watchdogBusy, 0);
        }
    }

    public void Stop()
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (coreProcess is { HasExited: false })
                {
                    coreProcess.Kill(entireProcessTree: true);
                    coreProcess.WaitForExit(5000);
                }

                // 刻意不按进程名批量结束 easytier-core：本机可能还有官方 GUI
                // 或系统服务管着另一个内核，那些不属于本程序，杀掉等于替别人断网。
                // 只收自己拉起的那一个。
            }
            catch (Exception ex)
            {
                Trace("stop failed: " + ex.Message);
            }

            coreProcess = null;
            Refresh();
        });
    }

    private bool RpcAlive()
    {
        try
        {
            using var client = new TcpClient();
            var task = client.ConnectAsync(IPAddress.Loopback, RpcPort);
            return task.Wait(400) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    // ---------- 状态 ----------

    private void RunOnUi(Action action)
    {
        var anchor = Anchor;
        if (anchor is not null && anchor.IsHandleCreated)
        {
            try
            {
                anchor.BeginInvoke(action);
                return;
            }
            catch
            {
            }
        }

        action();
    }

    public void Refresh()
    {
        if (refreshing)
        {
            return;
        }

        refreshing = true;
        _ = Task.Run(() =>
        {
            var status = QueryStatus();
            RunOnUi(() =>
            {
                snapshot = status;
                running = status.Running;
                selfIps = status.Ips;
                selfHost = status.Host;
                natType = status.NatType;
                onlinePeers = status.Peers.Count(p => p.Online && !p.IsSelf);
                refreshing = false;
                ApplyLabels();
            });
        });
    }

    private EtStatus QueryStatus()
    {
        if (EffectiveMode == NetworkMode.External)
        {
            // 外部组网：节点不归本程序管，没有 RPC 可查。
            // 地址仍要报出去，否则连接信息会是空的。
            return new EtStatus
            {
                Running = false,
                External = true,
                Ips = NetworkAddress.HostAddress(),
                Host = Config.Hostname
            };
        }

        var status = new EtStatus();
        status.Running = RpcAlive();

        if (!status.Running)
        {
            // 进程没起来时仍然把配置里的 IP 报出去，连接码才不会为空。
            status.Ips = Config.Ipv4;
            status.Host = Config.Hostname;
            return status;
        }

        var peerText = RunCli("peer");
        ParsePeerTable(peerText, status);

        var nodeText = RunCli("node");
        ParseNodeTable(nodeText, status);

        if (string.IsNullOrEmpty(status.Ips))
        {
            status.Ips = ReadVirtualInterfaceIp();
        }

        if (string.IsNullOrEmpty(status.Ips))
        {
            status.Ips = Config.Ipv4;
        }

        if (string.IsNullOrEmpty(status.Host))
        {
            status.Host = Config.Hostname;
        }

        return status;
    }

    private string RunCli(string verb)
    {
        var cli = Exe("easytier-cli.exe");
        if (!File.Exists(cli))
        {
            return "";
        }

        try
        {
            var info = new ProcessStartInfo(cli)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = etDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            info.ArgumentList.Add("-p");
            info.ArgumentList.Add($"127.0.0.1:{RpcPort}");
            info.ArgumentList.Add(verb);

            using var process = Process.Start(info);
            if (process is null)
            {
                return "";
            }

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(8000);
            return output;
        }
        catch (Exception ex)
        {
            Trace("cli " + verb + " failed: " + ex.Message);
            return "";
        }
    }

    /// <summary>
    /// easytier-cli 的输出是 markdown 表格。这里不假设固定列序，
    /// 先用表头定位 ipv4 / hostname / cost / nat_type 的下标，再逐行取值。
    /// </summary>
    private static void ParsePeerTable(string text, EtStatus status)
    {
        var rows = SplitTable(text, out var header);
        if (header.Count == 0)
        {
            return;
        }

        int idxIp = IndexOf(header, "ipv4");
        int idxHost = IndexOf(header, "hostname");
        int idxCost = IndexOf(header, "cost");
        // 实测 EasyTier 2.6.4 的表头是 NAT，早期版本写的是 nat_type。
        // IndexOf 走前缀匹配，取短名即可同时命中两者。
        int idxNat = IndexOf(header, "nat");
        if (idxIp < 0 || idxHost < 0)
        {
            return;
        }

        foreach (var row in rows)
        {
            if (row.Count <= Math.Max(idxIp, idxHost))
            {
                continue;
            }

            var ip = row[idxIp].Trim();
            var host = row[idxHost].Trim();
            if (ip.Length == 0 && host.Length == 0)
            {
                continue;
            }

            var cost = idxCost >= 0 && row.Count > idxCost ? row[idxCost].Trim() : "";
            var nat = idxNat >= 0 && row.Count > idxNat ? row[idxNat].Trim() : "";
            var isSelf = cost.Equals("Local", StringComparison.OrdinalIgnoreCase);

            var peer = new EtPeer
            {
                Ip = ip,
                Host = host,
                Cost = cost,
                NatType = nat,
                Online = true,
                IsSelf = isSelf
            };

            if (isSelf)
            {
                if (ip.Length > 0)
                {
                    status.Ips = ip;
                }

                if (host.Length > 0)
                {
                    status.Host = host;
                }

                if (nat.Length > 0)
                {
                    status.NatType = nat;
                }
            }
            else
            {
                status.Peers.Add(peer);
            }
        }
    }

    private static void ParseNodeTable(string text, EtStatus status)
    {
        var rows = SplitTable(text, out var header);
        if (header.Count == 0 || rows.Count == 0)
        {
            return;
        }

        // node 的输出是两列键值表（| Virtual IP | 10.241.0.244/24 |），
        // 不是多列表头结构，这段前缀匹配只对早期版本有效。
        // 本机 IP、hostname、NAT 实际上由 peer 表提供，不依赖这里。
        int idxIp = IndexOf(header, "ipv4");
        int idxHost = IndexOf(header, "hostname");
        int idxNat = IndexOf(header, "nat");
        if (idxIp < 0)
        {
            return;
        }

        var row = rows[0];
        if (row.Count > idxIp && string.IsNullOrEmpty(status.Ips))
        {
            status.Ips = row[idxIp].Trim();
        }

        if (idxHost >= 0 && row.Count > idxHost && string.IsNullOrEmpty(status.Host))
        {
            status.Host = row[idxHost].Trim();
        }

        if (idxNat >= 0 && row.Count > idxNat && string.IsNullOrEmpty(status.NatType))
        {
            status.NatType = row[idxNat].Trim();
        }
    }

    private static List<List<string>> SplitTable(string text, out List<string> header)
    {
        header = new List<string>();
        var rows = new List<List<string>>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return rows;
        }

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var match = TableRowRegex.Match(line);
            if (!match.Success)
            {
                continue;
            }

            var cells = match.Groups[1].Value
                .Split('|')
                .Select(c => c.Trim())
                .ToList();

            if (cells.All(c => c.Length == 0 || c.All(ch => ch is '-' or ':')))
            {
                continue;   // 分隔行
            }

            if (header.Count == 0)
            {
                header = cells;
                continue;
            }

            rows.Add(cells);
        }

        return rows;
    }

    private static int IndexOf(List<string> header, string name)
    {
        for (var i = 0; i < header.Count; i++)
        {
            var h = header[i].Trim().ToLowerInvariant();
            if (h == name || h.StartsWith(name))
            {
                return i;
            }
        }

        return -1;
    }

    private string ReadVirtualInterfaceIp()
    {
        try
        {
            var prefix = Config.Subnet.Split('/')[0];
            var wanted = prefix[..(prefix.LastIndexOf('.') + 1)];

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    var ip = addr.Address.ToString();
                    if (desc.Contains("easytier") || (wanted.Length > 0 && ip.StartsWith(wanted)))
                    {
                        return ip;
                    }
                }
            }
        }
        catch
        {
        }

        return "";
    }

    private void ApplyLabels()
    {
        var isExternal = EffectiveMode == NetworkMode.External;
        var stateText = isExternal ? "外部路由" : running ? "已连接" : "已停止";

        rootItem.Text = $"EasyTier：{stateText}";
        stateItem.Text = string.IsNullOrEmpty(selfIps)
            ? $"状态：{stateText}"
            : $"状态：{stateText}　{selfIps}";

        var selfLine = string.IsNullOrEmpty(selfHost) ? "本设备：读取中…" : $"本设备：{selfHost}";
        if (!string.IsNullOrEmpty(natType) && !natType.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
        {
            selfLine += $"　NAT {natType}";
        }

        selfItem.Text = selfLine;
        devicesItem.Text = snapshot.Peers.Count == 0
            ? "网络设备：暂无"
            : $"网络设备：{onlinePeers} 台在线 / 共 {snapshot.Peers.Count} 台";
        nodeItem.Text = Config.Peers.Count == 0
            ? "共享节点：未配置"
            : $"共享节点：{Config.Peers.Count} 个";

        if (!isExternal && !Config.IsUsable)
        {
            stateItem.Text = "状态：未配置网络";
        }

        RebuildDeviceList();
        RebuildNodeList();

        connectItem.Text = isExternal
            ? "改为自己组网（启动内置 EasyTier）"
            : running ? "重启 EasyTier" : "启动 EasyTier";
        disconnectItem.Enabled = running;
        identityItem.Text = string.IsNullOrWhiteSpace(Config.NetworkName)
            ? "组网信息"
            : $"组网信息：{Config.NetworkName}";

        modeAuto.Checked = Config.Mode == NetworkMode.Auto;
        modeBuiltin.Checked = Config.Mode == NetworkMode.Builtin;
        modeExternal.Checked = Config.Mode == NetworkMode.External;
        modeItem.Text = $"组网方式：{ModeLabel(EffectiveMode)}"
            + (Config.Mode == NetworkMode.Auto ? "（自动判断）" : "");

        StateChanged?.Invoke();
    }

    /// <summary>
    /// 把组网凭据摊开给用户看。EasyTier 没有账号体系，
    /// 这几个字符串就是全部身份，用户有权知道自己的密钥是什么。
    /// </summary>
    private void ShowIdentity()
    {
        var peers = Config.Peers.Count == 0
            ? "（未配置）"
            : string.Join(Environment.NewLine + "    ", Config.Peers);

        var body =
            $"网络名：{Config.NetworkName}{Environment.NewLine}" +
            $"网络密钥：{Config.NetworkSecret}{Environment.NewLine}" +
            $"本机虚拟 IP：{Config.Ipv4}{Environment.NewLine}" +
            $"网段：{Config.Subnet}{Environment.NewLine}" +
            $"共享节点：{Environment.NewLine}    {peers}{Environment.NewLine}{Environment.NewLine}" +
            "这五项合起来就是进网凭据。正常使用不必手抄：" + Environment.NewLine +
            "右键托盘「复制连接信息」会把组网参数和通道密码一并复制，另一台设备粘一次就完成组网。";

        MessageBox.Show(body, "TierHatch 组网信息", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void RebuildDeviceList()
    {
        var signature = string.Join("|", snapshot.Peers.Select(p => $"{p.Host}:{p.Ip}:{p.Online}"));
        if (signature == deviceSignature && devicesItem.DropDownItems.Count > 0)
        {
            return;
        }

        deviceSignature = signature;
        devicesItem.DropDownItems.Clear();
        if (snapshot.Peers.Count == 0)
        {
            devicesItem.DropDownItems.Add(new ToolStripMenuItem("暂无其他设备") { Enabled = false });
            return;
        }

        foreach (var peer in snapshot.Peers.OrderBy(p => p.Host))
        {
            var label = $"{peer.Host}　{peer.Ip}";
            if (!string.IsNullOrEmpty(peer.Cost))
            {
                label += $"　{peer.Cost}";
            }

            devicesItem.DropDownItems.Add(new ToolStripMenuItem(label) { Enabled = false });
        }
    }

    private void RebuildNodeList()
    {
        var signature = string.Join("|", Config.Peers);
        if (signature == nodeSignature && nodeItem.DropDownItems.Count > 0)
        {
            return;
        }

        nodeSignature = signature;
        nodeItem.DropDownItems.Clear();
        if (Config.Peers.Count == 0)
        {
            nodeItem.DropDownItems.Add(new ToolStripMenuItem("未配置共享节点") { Enabled = false });
            return;
        }

        foreach (var peer in Config.Peers)
        {
            nodeItem.DropDownItems.Add(new ToolStripMenuItem(peer) { Enabled = false });
        }
    }

    private static void Trace(string message)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "tierhatch-easytier.log");
            File.AppendAllText(path, DateTime.Now.ToString("s") + " " + message + Environment.NewLine);
        }
        catch
        {
        }
    }
}