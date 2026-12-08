using System;
using System.IO;

namespace TierHatch;

/// <summary>
/// 从早期的 %APPDATA%\ClipboardSync 迁移到 %APPDATA%\TierHatch。
/// 搬家用 Move 而不是 Copy：两份 config.json 同时存在时没人说得清哪份在生效。
/// DeviceId 跟着一起搬，两端才不会被当成新设备重新配对。
///
/// 刻意不迁移 %APPDATA%\ClipHatch：TierHatch 与 ClipHatch 是并存安装的两款软件，
/// 那份目录仍归 ClipHatch 所有，搬走等于毁掉它的配置。
/// </summary>
internal static class AppMigration
{
    private const string LegacyFolderName = "ClipboardSync";
    private const string FolderName = "TierHatch";

    public static void RunOnce()
    {
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var legacy = Path.Combine(appData, LegacyFolderName);
            var current = Path.Combine(appData, FolderName);

            // 新目录已存在就不动它：多半是已经迁过了，或者用户手动建过，合并反而危险。
            if (!Directory.Exists(legacy) || Directory.Exists(current))
            {
                return;
            }

            Directory.Move(legacy, current);
            RewriteReceiveRoot(current);
            Diag.Write("appdata migrated from ClipboardSync to TierHatch");
        }
        catch
        {
            // 迁移失败不阻止启动：用户仍可手动在设置里把接收目录指回去。
        }
    }

    /// <summary>config.json 里存的是绝对路径，目录一搬家这个值就指向不存在的旧目录。</summary>
    private static void RewriteReceiveRoot(string current)
    {
        var configPath = Path.Combine(current, "config.json");
        if (!File.Exists(configPath))
        {
            return;
        }

        // JSON 里的分隔符是转义过的双反斜杠，所以只替换带转义的那一段。
        var text = File.ReadAllText(configPath);
        var replaced = text.Replace(LegacyFolderName + "\\\\", FolderName + "\\\\");
        if (!string.Equals(text, replaced, StringComparison.Ordinal))
        {
            File.WriteAllText(configPath, replaced);
        }
    }
}
