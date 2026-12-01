using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace LiveWall.Services;

/// <summary>Icono en la bandeja del sistema con menú contextual.</summary>
public sealed class TrayService : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripMenuItem _pauseItem;
    private readonly Func<bool> _isPaused;

    public TrayService(Icon icon, Action open, Action togglePause, Func<bool> isPaused, Action stop, Action exit)
    {
        _isPaused = isPaused;

        var menu = new Forms.ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            ShowImageMargin = false,
            Font = new Font("Segoe UI", 9.5f),
            BackColor = Color.FromArgb(18, 21, 33),
            ForeColor = Color.FromArgb(236, 238, 245),
            Padding = new Forms.Padding(4)
        };
        var openItem = new Forms.ToolStripMenuItem(Loc.T("Abrir LiveWall", "Open LiveWall"), null, (_, _) => open());
        menu.Items.Add(openItem);
        menu.Items.Add(new Forms.ToolStripSeparator());

        _pauseItem = new Forms.ToolStripMenuItem(Loc.T("Pausar", "Pause"));
        _pauseItem.Click += (_, _) => togglePause();
        menu.Items.Add(_pauseItem);

        var stopItem = new Forms.ToolStripMenuItem(Loc.T("Detener fondo animado", "Stop live wallpaper"), null, (_, _) => stop());
        menu.Items.Add(stopItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        var exitItem = new Forms.ToolStripMenuItem(Loc.T("Salir", "Exit"), null, (_, _) => exit());
        menu.Items.Add(exitItem);
        menu.Opening += (_, _) =>
        {
            openItem.Text = Loc.T("Abrir LiveWall", "Open LiveWall");
            _pauseItem.Text = _isPaused() ? Loc.T("Reanudar", "Resume") : Loc.T("Pausar", "Pause");
            stopItem.Text = Loc.T("Detener fondo animado", "Stop live wallpaper");
            exitItem.Text = Loc.T("Salir", "Exit");
        };

        _icon = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = "LiveWall",
            ContextMenuStrip = menu,
            Visible = true
        };
        _icon.DoubleClick += (_, _) => open();
    }

    public void SetTooltip(string text)
    {
        // NotifyIcon.Text admite como máximo 63 caracteres.
        _icon.Text = text.Length > 63 ? text.Substring(0, 63) : text;
    }

    public void Balloon(string title, string message)
    {
        _icon.ShowBalloonTip(4000, title, message, Forms.ToolTipIcon.Warning);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }

    /// <summary>Dibuja el icono de la app en tiempo de ejecución (no hace falta ningún .ico).</summary>
    public static Icon CreateIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var bg = new LinearGradientBrush(new Rectangle(0, 0, 32, 32),
                Color.FromArgb(108, 140, 255), Color.FromArgb(166, 98, 255), 45f);
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var white = new SolidBrush(Color.White);
            g.FillPolygon(white, new[] { new Point(12, 9), new Point(12, 23), new Point(24, 16) });
        }

        IntPtr handle = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(handle);
        }
    }

    private sealed class DarkMenuRenderer : Forms.ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = Color.FromArgb(236, 238, 245);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            var rect = new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2);
            if (e.Item.Selected)
            {
                using var bg = new SolidBrush(Color.FromArgb(42, 48, 74));
                using var pen = new Pen(Color.FromArgb(133, 118, 255));
                e.Graphics.FillRectangle(bg, rect);
                e.Graphics.DrawRectangle(pen, rect);
            }
            else
            {
                using var bg = new SolidBrush(Color.FromArgb(18, 21, 33));
                e.Graphics.FillRectangle(bg, rect);
            }
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(Color.FromArgb(36, 42, 62));
            e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }
    }

    private sealed class DarkColorTable : Forms.ProfessionalColorTable
    {
        private static readonly Color Bg = Color.FromArgb(18, 21, 33);
        private static readonly Color Border = Color.FromArgb(36, 42, 62);
        public override Color ToolStripDropDownBackground => Bg;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Color.FromArgb(133, 118, 255);
        public override Color MenuItemSelected => Color.FromArgb(42, 48, 74);
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
    }
}
