using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using DColor = System.Drawing.Color;

namespace LiveWall.Services;

/// <summary>Paleta de colores completa de un tema (todo en hexadecimal #RRGGBB).</summary>
public sealed record Theme(
    string Id, string NameEs, string NameEn,
    string Bg, string Side, string Panel, string PanelHover, string Inset,
    string Accent, string AccentSoft, string Fg, string FgDim,
    string Line, string Track, string Chip, string Dash,
    string Grad1, string Grad2, string Glow2);

/// <summary>
/// Temas de color. Al aplicar uno se sustituyen los pinceles/efectos del diccionario de la aplicación; toda la
/// interfaz los usa con DynamicResource, así que cambia al instante. La bandeja del sistema (WinForms) escucha
/// <see cref="Changed"/> para repintar su menú y su icono.
/// </summary>
public static class ThemeService
{
    public static readonly Theme[] All =
    {
        new("violet", "Violeta", "Violet",
            "#0B0D14", "#0F121B", "#141824", "#1C2132", "#0D1018",
            "#8576FF", "#A99FFF", "#ECEEF6", "#8A91A8",
            "#222839", "#2A3045", "#1B2036", "#303753",
            "#6F7DFF", "#B06BFF", "#FF6BC6"),
        new("ocean", "Océano", "Ocean",
            "#07111A", "#0A1722", "#0F1E2B", "#162B3C", "#09151F",
            "#2DB7E8", "#85D6F3", "#E8F3F8", "#86A3B3",
            "#1B3142", "#263F52", "#12293A", "#26455A",
            "#22B8F0", "#3B82F6", "#2DD4BF"),
        new("forest", "Bosque", "Forest",
            "#0A110D", "#0E1711", "#131E17", "#1B2A20", "#0C140F",
            "#3FCF8E", "#8BE6BC", "#E9F3EC", "#8AA394",
            "#1F3026", "#2A4033", "#17281E", "#2E4A3A",
            "#34D399", "#65C73A", "#A3E635"),
        new("sunset", "Atardecer", "Sunset",
            "#140B10", "#1A0F15", "#22141B", "#2E1B25", "#170D12",
            "#FF6B8B", "#FFA3B8", "#F7EAEE", "#AE8E99",
            "#38202B", "#4A2D3A", "#2E1A24", "#52303F",
            "#FF7A59", "#FF4D8D", "#FFB84D"),
        new("midnight", "Medianoche", "Midnight",
            "#000000", "#07070A", "#0F0F14", "#18181F", "#08080B",
            "#5B8CFF", "#9DB8FF", "#F0F2F7", "#8B90A0",
            "#1E1E26", "#2B2B36", "#15151C", "#2C2C38",
            "#4F8BFF", "#7C5CFF", "#7C5CFF"),
    };

    public static Theme Current { get; private set; } = All[0];

    /// <summary>Se lanza tras aplicar un tema (en el hilo de la interfaz).</summary>
    public static event Action? Changed;

    public static Theme Find(string? id) =>
        All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];

    /// <summary>Elige el tema sin tocar WPF (lo usa el proceso de fondo para pintar la bandeja).</summary>
    public static void Select(string? id) => Current = Find(id);

    /// <summary>Elige el tema y repinta toda la interfaz WPF (solo en el proceso de la ventana).</summary>
    public static void Apply(string? id)
    {
        Select(id);
        var t = Current;

        var app = Application.Current;
        if (app != null)
        {
            var r = app.Resources;
            r["Bg"] = Brush(t.Bg);
            r["Side"] = Brush(t.Side);
            r["Panel"] = Brush(t.Panel);
            r["PanelHover"] = Brush(t.PanelHover);
            r["Inset"] = Brush(t.Inset);
            r["Accent"] = Brush(t.Accent);
            r["AccentSoft"] = Brush(t.AccentSoft);
            r["Fg"] = Brush(t.Fg);
            r["FgDim"] = Brush(t.FgDim);
            r["Line"] = Brush(t.Line);
            r["Track"] = Brush(t.Track);
            r["Chip"] = Brush(t.Chip);
            r["Dash"] = Brush(t.Dash);
            r["LineHover"] = Brush(Mix(t.Line, t.Fg, 0.22));
            r["Scroll"] = Brush(Mix(t.Track, t.Fg, 0.08));
            r["ScrollHover"] = Brush(Mix(t.Track, t.Fg, 0.25));

            r["AccentFaint"] = Brush(t.Accent, 0x16);
            r["AccentEdge"] = Brush(t.Accent, 0x2E);

            var grad = Linear(C(t.Grad1), C(t.Grad2), new Point(1, 1));
            grad.Freeze();
            r["AccentGrad"] = grad;

            var tint = Linear(C(t.Accent, 0x30), C(t.Accent, 0x12), new Point(1, 0));
            tint.Freeze();
            r["AccentTint"] = tint;

            r["BlobA"] = Radial(t.Accent, 0x30);
            r["BlobB"] = Radial(t.Glow2, 0x22);

            r["GlowBtn"] = Glow(t.Accent, 16, 0.35);
            r["GlowTile"] = Glow(t.Accent, 20, 0.4);
            r["GlowLogo"] = Glow(t.Accent, 20, 0.55);
            r["GlowBig"] = Glow(t.Accent, 30, 0.6);
        }

        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ Utilidades de color

    // OJO: Rgb, D y Mix no usan tipos de WPF a propósito: el proceso de fondo los llama sin cargar PresentationCore.
    private static (byte R, byte G, byte B) Rgb(string hex)
    {
        hex = hex.TrimStart('#');
        return (Convert.ToByte(hex.Substring(0, 2), 16),
                Convert.ToByte(hex.Substring(2, 2), 16),
                Convert.ToByte(hex.Substring(4, 2), 16));
    }

    public static Color C(string hex, byte alpha = 0xFF)
    {
        var (r, g, b) = Rgb(hex);
        return Color.FromArgb(alpha, r, g, b);
    }

    /// <summary>Mismo color en System.Drawing (bandeja del sistema).</summary>
    public static DColor D(string hex)
    {
        var (r, g, b) = Rgb(hex);
        return DColor.FromArgb(r, g, b);
    }

    /// <summary>Mezcla de dos colores (t = 0 → a, t = 1 → b).</summary>
    public static string Mix(string a, string b, double t)
    {
        var x = Rgb(a);
        var y = Rgb(b);
        byte M(byte p, byte q) => (byte)Math.Round(p + (q - p) * t);
        return $"#{M(x.R, y.R):X2}{M(x.G, y.G):X2}{M(x.B, y.B):X2}";
    }

    private static SolidColorBrush Brush(string hex, byte alpha = 0xFF)
    {
        var b = new SolidColorBrush(C(hex, alpha));
        b.Freeze();
        return b;
    }

    public static LinearGradientBrush Linear(Color from, Color to, Point end)
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = end };
        b.GradientStops.Add(new GradientStop(from, 0));
        b.GradientStops.Add(new GradientStop(to, 1));
        return b;
    }

    private static RadialGradientBrush Radial(string hex, byte alpha)
    {
        var b = new RadialGradientBrush();
        b.GradientStops.Add(new GradientStop(C(hex, alpha), 0));
        b.GradientStops.Add(new GradientStop(C(hex, 0), 1));
        b.Freeze();
        return b;
    }

    private static DropShadowEffect Glow(string hex, double blur, double opacity)
    {
        var e = new DropShadowEffect { Color = C(hex), BlurRadius = blur, ShadowDepth = 0, Opacity = opacity };
        e.Freeze();
        return e;
    }
}
