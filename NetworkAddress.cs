using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TierHatch;

internal static class NetworkAddress
{
    // GetAllNetworkInterfaces + GetIPProperties are slow IP-helper queries (tens to hundreds of
    // milliseconds with VPN/virtual adapters) and the presence heartbeat asks for the address
    // every 5 seconds, so the physical-NIC result is cached until the OS reports a network change.
    private static readonly object CacheGate = new();
    private static string? cachedLanAddress;
    private static bool hasCachedLanAddress;

    static NetworkAddress()
    {
        NetworkChange.NetworkAddressChanged += (_, _) => InvalidateCache();
        NetworkChange.NetworkAvailabilityChanged += (_, _) => InvalidateCache();
    }

    private static void InvalidateCache()
    {
        lock (CacheGate)
        {
            hasCachedLanAddress = false;
            cachedLanAddress = null;
        }
    }

    public static string HostAddress()
    {
        var lan = NormalizeHost(LocalLanIPv4Address());
        return lan.Length > 0 ? lan : Dns.GetHostName();
    }

    /// <summary>
    /// 主机名的规范形：去掉 scheme、CIDR 前缀长度和查询串，只留能直接拼进 URL 的部分。
    /// 连接码里经常混进 <c>10.241.0.244/24</c> 这种写法——EasyTier 那边报地址习惯带前缀，
    /// 直接拼成 <c>ws://10.241.0.244/24:8788/</c> 会被 Uri 解析成"主机 10.241.0.244 + 路径 /24:8788"，
    /// 端口悄悄回落成 80，于是永远连不上、状态永远停在"正在连接"。
    /// </summary>
    public static string NormalizeHost(string? host)
    {
        var text = host?.Trim() ?? "";
        if (text.Length == 0)
        {
            return "";
        }

        foreach (var scheme in new[] { "wss://", "ws://", "https://", "http://", "tcp://", "udp://" })
        {
            if (text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                text = text[scheme.Length..];
                break;
            }
        }

        var slash = text.IndexOf('/');
        if (slash > 0)
        {
            text = text[..slash];
        }

        var query = text.IndexOfAny(['?', '#']);
        if (query > 0)
        {
            text = text[..query];
        }

        return text.Trim();
    }

    public static string ServerAddress(int port)
    {
        return $"{HostAddress()}:{port}";
    }

    public static bool IsLoopbackHost(string? host)
    {
        var normalized = host?.Trim().ToLowerInvariant() ?? "";
        if (normalized is "localhost" or "::1")
        {
            return true;
        }

        return IPAddress.TryParse(normalized, out var address)
            ? IPAddress.IsLoopback(address)
            : normalized.StartsWith("127.", StringComparison.Ordinal);
    }

    private static volatile string? preferredHost;

    /// <summary>
    /// 外部注入的优先地址：核心自报的虚拟 IP 比枚举网卡可靠
    /// （Npcap 等过滤层会干扰网卡枚举）。
    /// </summary>
    public static void SetPreferredHost(string? ip)
    {
        // 这里收到的可能是"10.241.0.244/24"这种带前缀的写法，规范成纯地址再存：
        // 它会一路走到连接码和 Socket 里，带前缀等于连不上。
        var trimmed = NormalizeHost(ip);
        if (string.IsNullOrEmpty(trimmed))
        {
            return;
        }

        preferredHost = trimmed;
    }

    private static volatile string? overlaySubnet;

    /// <summary>
    /// 设置虚拟网段（CIDR）。设了之后，落在该网段内的网卡地址会被优先采用。
    /// 这条判据不可省：wintun 适配器的描述名是 "Wintun Userspace Tunnel"，
    /// 不含 easytier 字样，只按名字找会漏掉自己刚建的那块网卡。
    /// </summary>
    public static void SetOverlaySubnet(string? cidr)
    {
        var trimmed = cidr?.Trim();
        var next = string.IsNullOrEmpty(trimmed) ? null : trimmed;
        if (next == overlaySubnet)
        {
            return;
        }

        overlaySubnet = next;
        InvalidateCache();
    }

    /// <summary>
    /// 本机最合适的对外地址。虚拟地址优先：它在虚拟网内可直达，
    /// 在路由器代理模式下又可能被整个网段转发，比物理地址适用范围大。
    /// </summary>
    public static string? LocalLanIPv4Address()
    {
        var preferred = preferredHost;
        if (preferred is not null)
        {
            return preferred;
        }

        // 虚拟地址不复用缓存：核心刚起来时网卡可能还没挂上 IP，
        // 缓存下来就会一直卡在旧的内网地址上。
        var overlay = OverlayIPv4Address();
        if (overlay is not null)
        {
            return overlay;
        }

        lock (CacheGate)
        {
            if (hasCachedLanAddress)
            {
                return cachedLanAddress;
            }
        }

        var address = LookUpLanIPv4Address();
        lock (CacheGate)
        {
            cachedLanAddress = address;
            hasCachedLanAddress = true;
        }
        return address;
    }

    /// <summary>
    /// 找 EasyTier 虚拟网卡的 IPv4，找不到返回 null。
    /// 两条判据取其一即算：驱动描述里带 easytier，或地址落在配置的虚拟网段内。
    /// 外部组网场景（路由器已代理、本机没有虚拟网卡）下会返回 null，
    /// 调用方自然回落到物理网卡，这正是需要的。
    /// </summary>
    public static string? OverlayIPv4Address()
    {
        var subnet = overlaySubnet;

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            var text = (nic.Description + " " + nic.Name).ToLowerInvariant();

            // Npcap/WFP/QoS 这些过滤层名字里也可能带关键字，取属性会抛异常，先排掉。
            if (text.Contains("npcap") || text.Contains("wfp") || text.Contains("qos"))
            {
                continue;
            }

            var needsSubnetMatch = !text.Contains("easytier");
            if (needsSubnetMatch && subnet is null)
            {
                continue;
            }

            try
            {
                foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    if (IPAddress.IsLoopback(addr.Address))
                    {
                        continue;
                    }

                    if (needsSubnetMatch && !InSubnet(addr.Address, subnet!))
                    {
                        continue;
                    }

                    return addr.Address.ToString();
                }
            }
            catch
            {
                // 单个网卡读不到属性就跳过，不影响其它网卡。
            }
        }

        return null;
    }

    private static bool InSubnet(IPAddress address, string cidr)
    {
        var slash = cidr.IndexOf('/');
        var networkText = slash < 0 ? cidr : cidr[..slash];
        var bits = 32;
        if (slash >= 0 && !int.TryParse(cidr[(slash + 1)..], out bits))
        {
            return false;
        }

        if (bits is < 0 or > 32 || !IPAddress.TryParse(networkText, out var network))
        {
            return false;
        }

        var nb = network.GetAddressBytes();
        var ab = address.GetAddressBytes();
        if (nb.Length != 4 || ab.Length != 4)
        {
            return false;
        }

        var mask = bits == 0 ? 0u : 0xFFFFFFFFu << (32 - bits);
        uint n = (uint)(nb[0] << 24 | nb[1] << 16 | nb[2] << 8 | nb[3]);
        uint a = (uint)(ab[0] << 24 | ab[1] << 16 | ab[2] << 8 | ab[3]);
        return (n & mask) == (a & mask);
    }

    private static string? LookUpLanIPv4Address()
    {
        var interfaces = NetworkInterface.GetAllNetworkInterfaces()
            .Where(item =>
                item.OperationalStatus == OperationalStatus.Up &&
                item.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                item.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
            .ToArray();

        return FindAddress(interfaces, preferPhysical: true) ??
            FindAddress(interfaces, preferPhysical: false);
    }

    private static string? FindAddress(NetworkInterface[] interfaces, bool preferPhysical)
    {
        foreach (var networkInterface in interfaces)
        {
            if (preferPhysical &&
                networkInterface.NetworkInterfaceType is not NetworkInterfaceType.Ethernet and not NetworkInterfaceType.Wireless80211)
            {
                continue;
            }

            var address = networkInterface.GetIPProperties()
                .UnicastAddresses
                .Select(item => item.Address)
                .FirstOrDefault(address =>
                    address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.IsLoopback(address) &&
                    !address.ToString().StartsWith("169.254.", StringComparison.Ordinal));

            if (address is not null)
            {
                return address.ToString();
            }
        }

        return null;
    }
}