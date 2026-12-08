using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TierHatch;

/// <summary>
/// 高 DPI 适配：界面代码一律按 96 DPI 的设计尺寸书写，运行到 125%/150% 时
/// 由这里换算成物理像素。声明 PerMonitorV2 以后系统不再把整窗位图放大，
/// 文字是原生渲染的，但所有写死的像素尺寸也不会自动变大，必须显式换算。
/// </summary>
internal static class Dpi
{
    /// <summary>当前控件的缩放系数（96 DPI 为 1）。</summary>
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    public static float Factor(Control control)
    {
        // 窗口自己所在那块屏的 DPI 最准：窗口跨屏移动后它立刻跟着变。
        if (control.IsHandleCreated)
        {
            try
            {
                var dpiForWindow = GetDpiForWindow(control.Handle);
                if (dpiForWindow > 0)
                {
                    return dpiForWindow / 96f;
                }
            }
            catch
            {
                // 老系统没有这个 API，退回下面的取值方式。
            }
        }

        // 优先问 GDI：只要句柄已建立，DpiX 就是这块屏真实的 DPI。
        // DeviceDpi 在窗口还没落到具体屏幕上时可能仍报 96，用它会把界面停在 100% 大小。
        try
        {
            if (control.IsHandleCreated)
            {
                using var graphics = control.CreateGraphics();
                if (graphics.DpiX > 0)
                {
                    return graphics.DpiX / 96f;
                }
            }
        }
        catch
        {
            // 拿不到就退回下面两条路。
        }

        var dpi = control.DeviceDpi;
        return dpi <= 0 ? 1f : dpi / 96f;
    }

    /// <summary>把设计尺寸换算成物理像素。</summary>
    public static int Px(Control control, int value) => Px(Factor(control), value);

    public static int Px(float factor, int value) => (int)Math.Round(value * factor);

    /// <summary>
    /// 把一棵控件树里已经排好的绝对坐标整体按比例放大。
    /// 面板内容是每次刷新建好的一批控件，所以这里按“一次成型”处理：
    /// 调用方保证只在刚建好、还没被用户动过的时候调一次。
    /// </summary>
    public static void ScaleTree(Control parent, float factor)
    {
        if (Math.Abs(factor - 1f) < 0.01f)
        {
            return;
        }

        foreach (Control child in parent.Controls)
        {
            var bounds = child.Bounds;
            child.Bounds = new Rectangle(
                Px(factor, bounds.X),
                Px(factor, bounds.Y),
                Px(factor, bounds.Width),
                Px(factor, bounds.Height));
            ScaleTree(child, factor);
        }
    }
}
