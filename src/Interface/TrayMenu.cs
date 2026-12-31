using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Windows.Media;

namespace NotiRelay;

/// <summary>Draws the tray icon's menu in the app's colours.</summary>
internal sealed class TrayMenuRenderer : ToolStripRenderer
{
    // Room around the highlight and before the text.
    private const int Inset = 5;
    private const int TextStart = 13;

    public static ContextMenuStrip CreateMenu()
    {
        var menu = new ContextMenuStrip
        {
            Renderer = new TrayMenuRenderer(),
            ShowImageMargin = false,
            Padding = new Padding(0, Inset, 0, Inset)
        };
        menu.HandleCreated += (_, _) => WindowFrame.ApplyColours(menu.Handle);
        menu.Opening += (_, _) => WindowFrame.ApplyColours(menu.IsHandleCreated ? menu.Handle : IntPtr.Zero);
        return menu;
    }

    public static ToolStripMenuItem AddItem(ContextMenuStrip menu, string text, Action click)
    {
        var item = new ToolStripMenuItem(text, null, (_, _) => click()) { Padding = new Padding(8, 4, 8, 4) };
        menu.Items.Add(item);
        return item;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e) =>
        e.Graphics.Clear(Colour("CardBrush"));

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled)
            return;

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var brush = new System.Drawing.SolidBrush(Colour("AccentBrush"));
        using var path = new GraphicsPath();
        path.AddRoundedRectangle(
            new System.Drawing.Rectangle(Inset, 0, e.Item.Width - 2 * Inset - 1, e.Item.Height - 1),
            new System.Drawing.Size(10, 10));
        e.Graphics.FillPath(brush, path);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextRectangle = new System.Drawing.Rectangle(TextStart, 0, e.Item.Width - TextStart, e.Item.Height);
        e.TextFormat = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
        e.TextColor = Colour(e.Item is { Selected: true, Enabled: true } ? "OnAccentBrush" : "InkBrush");
        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        using var pen = new System.Drawing.Pen(Colour("HairlineBrush"));
        int y = e.Item.Height / 2;
        e.Graphics.DrawLine(pen, TextStart, y, e.Item.Width - TextStart, y);
    }

    private static System.Drawing.Color Colour(string key)
    {
        System.Windows.Media.Color c = ((SolidColorBrush)System.Windows.Application.Current.FindResource(key)).Color;
        return System.Drawing.Color.FromArgb(c.R, c.G, c.B);
    }
}
