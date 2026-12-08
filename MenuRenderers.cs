using System.Drawing;
using System.Windows.Forms;

namespace TierHatch;

/// <summary>
/// 设备列表里用绿色文字标"这台能用"，可系统默认的选中底色是深蓝，绿字压上去几乎看不见。
/// 只给这些绿字行换淡绿底，其余菜单项一律交回系统绘制。
/// </summary>
internal sealed class PeerRowRenderer : ToolStripProfessionalRenderer
{
    private static readonly Color SelectionBack = Color.FromArgb(232, 246, 238);

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled || e.Item.ForeColor != TrayAppContext.PeerOnlineColor)
        {
            base.OnRenderMenuItemBackground(e);
            return;
        }

        using var brush = new SolidBrush(SelectionBack);
        e.Graphics.FillRectangle(brush, new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2));
    }
}