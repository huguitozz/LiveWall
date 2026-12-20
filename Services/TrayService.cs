using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace LiveWall.Services;

/// <summary>Estado del fondo para la insignia del icono de la bandeja.</summary>
public enum PlayState { None, Playing, Paused }

/// <summary>Icono en la bandeja del sistema con menú contextual.</summary>
public sealed class TrayService : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ContextMenuStrip _menu;
    private readonly Forms.ToolStripMenuItem _pauseItem;
    private readonly Func<bool> _isPaused;
    private Icon _currentIcon;
    private PlayState _state = PlayState.None;

    public TrayService(Icon icon, Action open, Action togglePause, Func<bool> isPaused, Action stop, Action exit)
    {
        _isPaused = isPaused;
        _currentIcon = icon;

        var menu = new Forms.ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            ShowImageMargin = false,
            Font = new Font("Segoe UI", 9.5f),
            Padding = new Forms.Padding(4)
        };
        _menu = menu;
        ApplyTheme();
        var openItem = new Forms.ToolStripMenuItem(Loc.T("Abrir LiveWall", "Open LiveWall"), null, (_, _) => open());
        menu.Items.Add(openItem);
        menu.Items.Add(new Forms.ToolStripSeparator());

        _pauseItem = new Forms.ToolStripMenuItem(Loc.T("Pausar", "Pause"));
        _pauseItem.Click += (_, _) => togglePause();
        menu.Items.Add(_pauseItem);

        var stopItem = new Forms.ToolStripMenuItem(Loc.T("Detener fondo animado", "Stop live wallpaper"), null, (_, _) => stop());
        menu.Items.Add(stopItem);
        var rustyHelp = new Forms.ToolStripMenuItem("Rusty Files…");
        rustyHelp.Click += (_, _) => Forms.MessageBox.Show(Loc.T(
            "En Rusty Files, abre Ajustes → Escritorio y activa «Live wallpaper apps». En Dock, desactiva «Flat background» y baja la opacidad. Solo los menús translúcidos dejan ver el vídeo.",
            "In Rusty Files, go to Settings → Desktop and enable Live wallpaper apps. Under Dock, turn off Flat background and lower the opacity. Only translucent menus show the video."),
            "LiveWall · Rusty Files", Forms.MessageBoxButtons.OK, Forms.MessageBoxIcon.Information);
        menu.Items.Add(rustyHelp);
        menu.Items.Add(new Forms.ToolStripSeparator());
        var exitItem = new Forms.ToolStripMenuItem(Loc.T("Salir", "Exit"), null, (_, _) => exit());
        menu.Items.Add(exitItem);
        menu.Opening += (_, _) =>
        {
            rustyHelp.Visible = RustyFiles.IsRunning();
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

    /// <summary>Repinta el menú con los colores del tema actual y regenera el icono de la bandeja.</summary>
    public void ApplyTheme()
    {
        var t = ThemeService.Current;
        _menu.BackColor = ThemeService.D(t.Panel);
        _menu.ForeColor = ThemeService.D(t.Fg);
        _menu.Invalidate();
    }

    /// <summary>Cambia el icono de la bandeja y libera el anterior (NotifyIcon no lo hace).</summary>
    /// <summary>Actualiza la insignia del icono (▶ verde reproduciendo, ⏸ ámbar en pausa, nada sin fondo).</summary>
    public void SetState(PlayState state)
    {
        if (state == _state) return;
        _state = state;
        SetIcon(CreateIcon(state));
    }

    /// <summary>Icono actual con la insignia de estado (tras cambiar de tema).</summary>
    public void RefreshIcon() => SetIcon(CreateIcon(_state));

    public void SetIcon(Icon icon)
    {
        var old = _currentIcon;
        _icon.Icon = icon;
        _currentIcon = icon;
        if (!ReferenceEquals(old, icon)) old.Dispose();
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
    public static Icon CreateIcon(PlayState state = PlayState.None)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var theme = ThemeService.Current;
            using var bg = new LinearGradientBrush(new Rectangle(0, 0, 32, 32),
                ThemeService.D(theme.Grad1), ThemeService.D(theme.Grad2), 45f);
            g.FillEllipse(bg, 1, 1, 30, 30);
            using var white = new SolidBrush(Color.White);
            // El triángulo va siempre centrado en el círculo (su centro de gravedad queda en 16,16).
            g.FillPolygon(white, new[] { new Point(12, 9), new Point(12, 23), new Point(24, 16) });

            if (state != PlayState.None)
            {
                // Insignia pequeña abajo a la derecha, sin tocar el triángulo: aro oscuro + círculo de color + símbolo.
                using var ring = new SolidBrush(Color.FromArgb(11, 13, 20));
                g.FillEllipse(ring, 18, 18, 14, 14);
                bool paused = state == PlayState.Paused;
                using var fill = new SolidBrush(paused ? Color.FromArgb(255, 176, 32) : Color.FromArgb(61, 220, 132));
                g.FillEllipse(fill, 19.5f, 19.5f, 11, 11);
                using var glyph = new SolidBrush(Color.FromArgb(11, 13, 20));
                if (paused)
                {
                    g.FillRectangle(glyph, 22.4f, 22f, 2f, 6f);
                    g.FillRectangle(glyph, 26.1f, 22f, 2f, 6f);
                }
                else
                {
                    g.FillPolygon(glyph, new[] { new PointF(23.2f, 21.8f), new PointF(23.2f, 28.2f), new PointF(28.6f, 25f) });
                }
            }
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
            e.TextColor = ThemeService.D(ThemeService.Current.Fg);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            var rect = new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2);
            if (e.Item.Selected)
            {
                var t = ThemeService.Current;
                using var bg = new SolidBrush(ThemeService.D(ThemeService.Mix(t.Panel, t.Accent, 0.22)));
                using var pen = new Pen(ThemeService.D(t.Accent));
                e.Graphics.FillRectangle(bg, rect);
                e.Graphics.DrawRectangle(pen, rect);
            }
            else
            {
                using var bg = new SolidBrush(ThemeService.D(ThemeService.Current.Panel));
                e.Graphics.FillRectangle(bg, rect);
            }
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(ThemeService.D(ThemeService.Current.Line));
            e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }
    }

    private sealed class DarkColorTable : Forms.ProfessionalColorTable
    {
        private static Color Bg => ThemeService.D(ThemeService.Current.Panel);
        private static Color Border => ThemeService.D(ThemeService.Current.Line);
        public override Color ToolStripDropDownBackground => Bg;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => ThemeService.D(ThemeService.Current.Accent);
        public override Color MenuItemSelected => ThemeService.D(ThemeService.Mix(ThemeService.Current.Panel, ThemeService.Current.Accent, 0.22));
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
    }
}
