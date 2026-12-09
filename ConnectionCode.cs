using System;
using System.Collections.Generic;
using System.Text;

namespace TierHatch;

/// <summary>一条连接信息解析后的全部内容：既有通道地址，也带上 EasyTier 组网参数。</summary>
internal sealed class ConnectionInfo
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = ConnectionCode.DefaultPort;
    public string Password { get; set; } = "";

    // ---- EasyTier 组网 ----
    public string NetworkName { get; set; } = "";
    public string NetworkSecret { get; set; } = "";
    public List<string> Peers { get; } = new();
    public string LocalIpv4 { get; set; } = "";
    public string Subnet { get; set; } = "";
    public bool NoTun { get; set; }

    public bool HasNetwork => NetworkName.Length > 0 && NetworkSecret.Length > 0;
}

/// <summary>
/// 「连接信息」分享码。EasyTier 没有账号授权，所以这一串可以同时承载
/// 组网参数（网络名/网络密钥/共享节点）和通道参数（主机/端口/密码），
/// 对端粘一次就完成了组网与配对。
///
/// 形如：
/// tierhatch://10.241.0.1:8788?pwd=xxx&amp;net=team&amp;sec=xxx&amp;sp=tcp%3A%2F%2Fet1.fuis.top%3A11010&amp;ip=10.241.0.2&amp;sub=10.241.0.0%2F24
/// </summary>
internal static class ConnectionCode
{
    public const string Prefix = "tierhatch://";

    /// <summary>兄弟产品 ClipHatch 的前缀。遇到时明确告知，而不是静默失败。</summary>
    public const string LegacyPrefix = "cliphatch://";

    /// <summary>ClipHatch 改名前的旧前缀，可能还有连接码在流通。</summary>
    public const string OlderPrefix = "tailclip://";

    public const int DefaultPort = 8788;

    /// <summary>只带通道参数的老格式，保留给内部调用。</summary>
    public static string Encode(string? host, int port, string? password)
    {
        var clean = (host ?? "").Trim();
        if (clean.Length == 0 || port is <= 0 or > 65535)
        {
            return "";
        }

        return $"{Prefix}{clean}:{port}?pwd={Uri.EscapeDataString(password ?? "")}";
    }

    /// <summary>完整连接码：通道 + 组网一起给。</summary>
    public static string Encode(string? host, int port, string? password, EasyTierConfig? config)
    {
        var clean = (host ?? "").Trim();
        if (clean.Length == 0 || port is <= 0 or > 65535)
        {
            return "";
        }

        // 组网参数不全时宁可返回空串，也不导出半截码。
        // 半截码对方能导入、界面上看不出异常，但根本连不上，排查成本远高于直接失败。
        if (config is not null && !config.IsUsable)
        {
            return "";
        }

        var sb = new StringBuilder();
        sb.Append(Prefix).Append(clean).Append(':').Append(port);
        sb.Append("?pwd=").Append(Uri.EscapeDataString(password ?? ""));

        if (config is not null && config.IsUsable)
        {
            sb.Append("&net=").Append(Uri.EscapeDataString(config.NetworkName));
            sb.Append("&sec=").Append(Uri.EscapeDataString(config.NetworkSecret));

            foreach (var peer in config.Peers)
            {
                if (!string.IsNullOrWhiteSpace(peer))
                {
                    sb.Append("&sp=").Append(Uri.EscapeDataString(peer.Trim()));
                }
            }

            if (!string.IsNullOrWhiteSpace(config.Ipv4))
            {
                sb.Append("&ip=").Append(Uri.EscapeDataString(config.Ipv4));
            }

            if (!string.IsNullOrWhiteSpace(config.Subnet))
            {
                sb.Append("&sub=").Append(Uri.EscapeDataString(config.Subnet));
            }

            if (config.NoTun)
            {
                sb.Append("&nt=1");
            }
        }

        return sb.ToString();
    }

    /// <summary>兼容旧签名：只取通道三元组。</summary>
    public static bool TryParse(string? text, out string host, out int port, out string password)
    {
        var ok = TryParseFull(text, out var info, out _);
        host = info.Host;
        port = info.Port;
        password = info.Password;
        return ok;
    }

    /// <summary>
    /// 容错解析：分享码、裸 "主机:端口 密码"、多行粘贴都认。
    /// legacy 为 true 表示这串是 ClipHatch 生成的，调用方应提示换用对应程序。
    /// </summary>
    public static bool TryParseFull(string? text, out ConnectionInfo info, out bool legacy)
    {
        info = new ConnectionInfo();
        legacy = false;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var raw = text.Replace("\r", " ").Replace("\n", " ").Trim();

        var scheme = raw.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase);
        if (scheme >= 0)
        {
            raw = raw[(scheme + Prefix.Length)..].Trim();
        }
        else
        {
            // 兄弟产品改过一次名，两个前缀都得认，否则老连接码会解析失败。
            foreach (var prefix in new[] { LegacyPrefix, OlderPrefix })
            {
                var old = raw.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
                if (old >= 0)
                {
                    legacy = true;
                    raw = raw[(old + prefix.Length)..].Trim();
                    break;
                }
            }
        }

        var query = "";
        var questionMark = raw.IndexOf('?');
        if (questionMark >= 0)
        {
            query = raw[(questionMark + 1)..];
            raw = raw[..questionMark];
        }

        raw = raw.Trim().TrimEnd('。', '.', ',', '，', ';', '；');
        if (raw.Length == 0)
        {
            return false;
        }

        var parts = raw.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var address = parts[0];
        if (parts.Length > 1)
        {
            info.Password = parts[1];
        }

        if (!TrySplitAddress(address, out var host, out var port))
        {
            return false;
        }

        info.Host = NetworkAddress.NormalizeHost(host);
        info.Port = port;

        if (query.Length > 0)
        {
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                if (separator <= 0)
                {
                    continue;
                }

                var key = pair[..separator].Trim().ToLowerInvariant();
                var value = Uri.UnescapeDataString(pair[(separator + 1)..]);

                switch (key)
                {
                    case "pwd":
                    case "password":
                    case "pass":
                    case "key":
                        info.Password = value;
                        break;
                    case "net":
                    case "network":
                        info.NetworkName = value;
                        break;
                    case "sec":
                    case "secret":
                        info.NetworkSecret = value;
                        break;
                    case "sp":
                    case "peer":
                        if (value.Trim().Length > 0)
                        {
                            info.Peers.Add(value.Trim());
                        }

                        break;
                    case "ip":
                        info.LocalIpv4 = value;
                        break;
                    case "sub":
                    case "subnet":
                        info.Subnet = value;
                        break;
                    case "nt":
                        info.NoTun = value is "1" or "true";
                        break;
                }
            }
        }

        return info.Host.Length > 0;
    }

    private static bool TrySplitAddress(string address, out string host, out int port)
    {
        host = "";
        port = DefaultPort;
        address = address.Trim().Trim('/', ',');

        if (address.StartsWith('['))
        {
            var close = address.IndexOf(']');
            if (close > 0)
            {
                host = address[1..close];
                var rest = address[(close + 1)..].TrimStart(':');
                if (int.TryParse(rest, out var parsedV6))
                {
                    port = parsedV6;
                }

                return host.Length > 0;
            }

            return false;
        }

        var colon = address.LastIndexOf(':');
        if (colon > 0 && int.TryParse(address[(colon + 1)..], out var parsedPort))
        {
            host = address[..colon].Trim();
            port = parsedPort is > 0 and <= 65535 ? parsedPort : DefaultPort;
            return host.Length > 0;
        }

        host = address;
        return host.Length > 0;
    }
}