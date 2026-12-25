using System.ComponentModel;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Forms = System.Windows.Forms;
using Wpf = System.Windows;
using WpfMedia = System.Windows.Media;

namespace T3Watcher;

internal sealed class TrayContextMenu : Forms.ContextMenuStrip
{
    private readonly Forms.ToolStripMenuItem openItem = new("显示桌面组件");
    private readonly Forms.ToolStripMenuItem hideItem = new("隐藏桌面组件");
    private readonly Forms.ToolStripMenuItem pinItem = new("保持在其他窗口上方") { CheckOnClick = true };
    private readonly Forms.ToolStripMenuItem connectionItem = new("连接设置");
    private readonly Forms.ToolStripMenuItem updateItem = new("检查更新");
    private readonly Forms.ToolStripMenuItem exitItem = new("完全退出");
    private readonly TrayRenderer menuRenderer = new();
    private MenuPalette? currentPalette;

    public TrayContextMenu(MainWindow panel, Action open, Action connectionSettings, Action checkUpdates, Action exit)
    {
        Renderer = menuRenderer;
        ShowItemToolTips = false;
        DropShadowEnabled = true;
        ShowCheckMargin = false;
        ShowImageMargin = true;
        openItem.Click += (_, _) => open();
        hideItem.Click += (_, _) => panel.Hide();
        pinItem.CheckedChanged += (_, _) =>
        {
            if (panel.DataContext is MonitorViewModel model) model.IsPinned = pinItem.Checked;
            pinItem.Text = pinItem.Checked ? "取消窗口置顶" : "保持在其他窗口上方";
        };
        connectionItem.Click += (_, _) => connectionSettings();
        updateItem.Click += (_, _) => checkUpdates();
        exitItem.Click += (_, _) => exit();
        Items.AddRange([openItem, hideItem, pinItem, new Forms.ToolStripSeparator(),
            connectionItem, updateItem, new Forms.ToolStripSeparator(), exitItem]);
    }

    internal void ShowUpdateStatus(bool checking, string? version, bool canInstall)
    {
        updateItem.Enabled = true;
        updateItem.Text = checking ? "正在检查更新…" : version is null ? "检查更新"
            : canInstall ? $"安装新版 {version}" : $"查看新版 {version}";
    }

    internal void ShowUpdateProgress(string status)
    {
        updateItem.Text = status;
        updateItem.Enabled = false;
    }

    protected override void OnOpening(CancelEventArgs e)
    {
        var palette = MenuPalette.Read();
        var iconSize = LogicalToDeviceUnits(new Size(24, 28));
        if (palette != currentPalette || openItem.Image?.Size != iconSize)
        {
            currentPalette = palette;
            menuRenderer.Palette = palette;
            ImageScalingSize = iconSize;
            Padding = new Forms.Padding(LogicalToDeviceUnits(5));
            UpdateIcon(openItem, DrawIcon(iconSize, palette.Accent, MenuGlyph.Panel));
            UpdateIcon(connectionItem, DrawIcon(iconSize, palette.Accent, MenuGlyph.Connection));
            UpdateIcon(updateItem, DrawIcon(iconSize, palette.Accent, MenuGlyph.Update));
            UpdateIcon(exitItem, DrawIcon(iconSize, palette.Muted, MenuGlyph.Exit));
        }
        base.OnOpening(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            UpdateIcon(openItem, null);
            UpdateIcon(connectionItem, null);
            UpdateIcon(updateItem, null);
            UpdateIcon(exitItem, null);
        }
        base.Dispose(disposing);
    }

    private static void UpdateIcon(Forms.ToolStripMenuItem item, Image? icon)
    {
        var previous = item.Image;
        item.Image = icon;
        previous?.Dispose();
    }

    private static Bitmap DrawIcon(Size size, Color color, MenuGlyph glyph)
    {
        var image = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using var drawing = Graphics.FromImage(image);
        drawing.SmoothingMode = SmoothingMode.AntiAlias;
        drawing.TranslateTransform(size.Width / 2f, size.Height / 2f);
        drawing.ScaleTransform(size.Width / 24f, size.Height / 28f);
        using var ink = new Pen(color, 1.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        switch (glyph)
        {
            case MenuGlyph.Panel:
                drawing.DrawRectangle(ink, -7, -5, 14, 10);
                drawing.DrawLine(ink, -6, -1.8f, 6, -1.8f);
                break;
            case MenuGlyph.Connection:
                drawing.DrawLine(ink, -7, -3.5f, -2, -3.5f);
                drawing.DrawLine(ink, 2, -3.5f, 7, -3.5f);
                drawing.DrawEllipse(ink, -2, -5.5f, 4, 4);
                drawing.DrawLine(ink, -7, 3.5f, 1, 3.5f);
                drawing.DrawLine(ink, 5, 3.5f, 7, 3.5f);
                drawing.DrawEllipse(ink, 1, 1.5f, 4, 4);
                break;
            case MenuGlyph.Update:
                drawing.DrawArc(ink, -6, -6, 12, 12, -54, 300);
                drawing.DrawLines(ink, [new PointF(3.55f, -7), new(3.55f, -4.85f), new(6.5f, -4.85f)]);
                break;
            case MenuGlyph.Exit:
                drawing.DrawLines(ink, [new PointF(0, -6), new(-6, -6), new(-6, 6), new(0, 6)]);
                drawing.DrawLine(ink, -1, 0, 7, 0);
                drawing.DrawLines(ink, [new PointF(3.5f, -3.5f), new(7, 0), new(3.5f, 3.5f)]);
                break;
        }
        return image;
    }

    private enum MenuGlyph { Panel, Connection, Update, Exit }

    private readonly record struct MenuPalette(
        Color Surface, Color Text, Color Muted, Color Border, Color Hover, Color HoverText, Color Accent)
    {
        public static MenuPalette Read()
        {
            if (Forms.SystemInformation.HighContrast)
            {
                return new MenuPalette(SystemColors.Menu, SystemColors.MenuText, SystemColors.MenuText,
                    SystemColors.WindowFrame, SystemColors.Highlight, SystemColors.HighlightText, SystemColors.MenuText);
            }
            var canvas = ReadBrush("CanvasBrush", SystemColors.Menu);
            var surface = ReadBrush("PanelBrush", canvas);
            var text = ReadBrush("TextBrush", SystemColors.MenuText);
            return new MenuPalette(surface, text, ReadBrush("MutedBrush", text),
                ReadBrush("BorderBrush", SystemColors.WindowFrame), ReadBrush("ControlBrush", surface),
                text, ReadBrush("AccentBrush", text));
        }

        private static Color ReadBrush(string key, Color fallback)
        {
            if (Wpf.Application.Current?.TryFindResource(key) is not WpfMedia.SolidColorBrush brush)
                return fallback;

            var color = brush.Color;
            return Color.FromArgb(color.R, color.G, color.B);
        }
    }

    private sealed class TrayRenderer : Forms.ToolStripRenderer
    {
        public MenuPalette Palette { get; set; } = MenuPalette.Read();

        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            using var fill = new SolidBrush(Palette.Surface);
            e.Graphics.FillRectangle(fill, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            using var outline = new Pen(Palette.Border);
            e.Graphics.DrawRectangle(outline, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected && !e.Item.Pressed) return;

            int inset = Scale(e.ToolStrip, 2);
            var bounds = new RectangleF(inset, 1, e.Item.Width - 2 * inset, e.Item.Height - 2);
            int radius = Scale(e.ToolStrip, 5);
            using var rounded = new GraphicsPath();
            rounded.AddRoundedRectangle(bounds, new SizeF(radius, radius));
            using var fill = new SolidBrush(Palette.Hover);
            var previous = e.Graphics.SmoothingMode;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.FillPath(fill, rounded);
            e.Graphics.SmoothingMode = previous;
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? Palette.HoverText : Palette.Text;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            using var line = new Pen(Palette.Border);
            int inset = Scale(e.ToolStrip, 8);
            int y = e.Item.Height / 2;
            e.Graphics.DrawLine(line, inset, y, e.Item.Width - inset - 1, y);
        }

        private static int Scale(Forms.ToolStrip? strip, int logical) => strip?.LogicalToDeviceUnits(logical) ?? logical;
    }
}
