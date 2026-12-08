using System;
using System.Drawing;

namespace TierHatch;

/// <summary>
/// 连通状态色只在这里定义一次。
/// 托盘菜单、悬浮条、状态点都读同一组值——以前这三处各写各的，
/// 同一个"在线"在菜单里是深绿、在悬浮条上是亮绿，两处并排看像两个状态。
/// </summary>
internal static class StatusPalette
{
    /// <summary>在线：至少有一个节点连上了。</summary>
    public static readonly Color Online = Color.FromArgb(52, 199, 123);

    /// <summary>断开 / 未就绪 / 连接超时。</summary>
    public static readonly Color Offline = Color.FromArgb(214, 84, 70);

    /// <summary>正在连：过渡色，最多挂十秒就转 <see cref="Offline"/>。</summary>
    public static readonly Color Connecting = Color.FromArgb(255, 120, 30);

    /// <summary>
    /// 同一色相压暗后的版本，给浅底上的文字用。
    /// 只动亮度不动色相，菜单和悬浮条读起来才是同一个状态，而不是两种绿。
    /// </summary>
    public static Color AsText(Color baseColor)
    {
        const float k = 0.62f;
        return Color.FromArgb(
            Math.Clamp((int)(baseColor.R * k), 0, 255),
            Math.Clamp((int)(baseColor.G * k), 0, 255),
            Math.Clamp((int)(baseColor.B * k), 0, 255));
    }
}