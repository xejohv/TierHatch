using System;
using System.IO;

namespace TierHatch;

/// <summary>
/// 轻量诊断日志：只记录文件传输的关键节点，超过 2 MB 自动清空重来。
/// 用于定位"对端面板没有出现待接收"这类跨机问题。
/// </summary>
internal static class Diag
{
    private static readonly object gate = new();
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "TierHatch", "log", "tierhatch.log");

    public static void Write(string text)
    {
        try
        {
            lock (gate)
            {
                var directory = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > 2L * 1024 * 1024)
                {
                    File.Delete(FilePath);
                }
                File.AppendAllText(FilePath, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
            }
        }
        catch
        {
            // 日志失败绝不能影响主流程。
        }
    }
}
