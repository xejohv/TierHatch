using System;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace TierHatch;

/// <summary>
/// 端口可达性探测。只做一件事：在给定超时内能不能和 host:port 完成三次握手。
/// 用来区分"这台机器网络没起来"和"对端根本没在听"——两者的处置完全不同。
/// </summary>
internal static class NetProbe
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(3);

    public static async Task<bool> ProbeAsync(string host, int port)
    {
        if (string.IsNullOrWhiteSpace(host) || port <= 0)
        {
            return false;
        }

        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(AttemptTimeout);
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<bool> ProbeWithRetryAsync(string host, int port, int attempts, TimeSpan gap)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (await ProbeAsync(host, port).ConfigureAwait(false))
            {
                return true;
            }

            if (i < attempts - 1)
            {
                await Task.Delay(gap).ConfigureAwait(false);
            }
        }

        return false;
    }
}