using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace PowerBay.App;

/// <summary>Temas y acentos: reemplaza los pinceles <c>PowerBay*</c> de los recursos de la aplicación (la UI los usa con DynamicResource).</summary>
public static class ThemeService
{
    private sealed record Palette(
        bool Light,
        string Bg, string Panel, string Bar, string Border, string BorderSubtle,
        string Raised, string Raised2,
        string Text, string Text2, string Text3, string Muted,
        string TitleBarBg, string PlayerBg, string PlayerSurface, string PlayerSurfaceHover, string PlayerBorder,
        string ScrimTop, string ScrimBottom, string CoverFallback, string CoverGlyph,
        string WaveTodo, string WaveHover, string Overlay);

    private static readonly Color DefaultDarkAccent = Color.Parse("#FFFFFF");
    private static readonly Color DefaultLightAccent = Color.Parse("#18181B");

    private static readonly Dictionary<string, Palette> Themes = new()
    {
        ["Oscuro"] = new(
            false,
            "#0B0B0B", "#151517", "#1B1B1E", "#323238", "#17FFFFFF",
            "#232327", "#2F2F35",
            "#F5F5F7", "#A6A8B1", "#727580", "#9A9CA6",
            "#0F0F11", "#121214", "#14FFFFFF", "#26FFFFFF", "#1FFFFFFF",
            "#380C0C0E", "#EB0C0C0E", "#242428", "#44FFFFFF",
            "#42FFFFFF", "#8FFFFFFF", "#CC000000"),
        ["AMOLED"] = new(
            false,
            "#000000", "#0B0B0D", "#121214", "#2B2B32", "#14FFFFFF",
            "#19191D", "#25252B",
            "#FFFFFF", "#A8A8B2", "#70707A", "#9898A2",
            "#000000", "#050506", "#14FFFFFF", "#28FFFFFF", "#1FFFFFFF",
            "#40000000", "#F2000000", "#161618", "#44FFFFFF",
            "#3DFFFFFF", "#8AFFFFFF", "#D8000000"),
        ["Claro"] = new(
            true,
            "#F4F5F7", "#FFFFFF", "#EAECEF", "#CFD5DF", "#17111827",
            "#E3E6EC", "#D4D9E2",
            "#111827", "#4B5563", "#6B7280", "#5B6472",
            "#E7E9EE", "#ECEEF2", "#0F111827", "#1E111827", "#1C111827",
            "#61F4F5F7", "#F0ECEEF2", "#DCE0E8", "#55111827",
            "#33111827", "#73111827", "#B8F4F5F7"),
    };

    public static IReadOnlyList<string> ThemeNames { get; } = [.. Themes.Keys];

    /// <summary>Se dispara tras aplicar un tema, para que los controles que dibujan a mano repinten.</summary>
    public static event Action? Changed;

    public static Color Accent { get; private set; } = DefaultDarkAccent;
    public static bool IsLight { get; private set; }

    public static void Apply(string theme)
    {
        if (Application.Current is not { } app) return;
        var p = Themes.GetValueOrDefault(theme) ?? Themes["Oscuro"];
        var a = p.Light ? DefaultLightAccent : DefaultDarkAccent;
        Accent = a; IsLight = p.Light;
        app.RequestedThemeVariant = p.Light ? ThemeVariant.Light : ThemeVariant.Dark;

        void Set(string key, Color c) => app.Resources[key] = new SolidColorBrush(c);
        void SetHex(string key, string hex) => Set(key, Color.Parse(hex));

        SetHex("PowerBayBg", p.Bg);
        SetHex("PowerBayPanel", p.Panel);
        SetHex("PowerBayBar", p.Bar);
        SetHex("PowerBayBorder", p.Border);
        SetHex("PowerBayBorderSubtle", p.BorderSubtle);
        SetHex("PowerBayRaised", p.Raised);
        SetHex("PowerBayRaised2", p.Raised2);
        SetHex("PowerBayText", p.Text);
        SetHex("PowerBayText2", p.Text2);
        SetHex("PowerBayText3", p.Text3);
        SetHex("PowerBayMuted", p.Muted);
        SetHex("PowerBayTitleBarBg", p.TitleBarBg);
        SetHex("PowerBayPlayerBg", p.PlayerBg);
        SetHex("PowerBayPlayerSurface", p.PlayerSurface);
        SetHex("PowerBayPlayerSurfaceHover", p.PlayerSurfaceHover);
        SetHex("PowerBayPlayerBorder", p.PlayerBorder);
        SetHex("PowerBayScrimTop", p.ScrimTop);
        SetHex("PowerBayScrimBottom", p.ScrimBottom);
        app.Resources["PowerBayPlayerScrim"] = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.Parse(p.ScrimTop), 0),
                new GradientStop(Color.Parse(p.ScrimBottom), 1),
            ],
        };
        SetHex("PowerBayCoverFallback", p.CoverFallback);
        SetHex("PowerBayCoverGlyph", p.CoverGlyph);
        SetHex("PowerBayWaveTodo", p.WaveTodo);
        SetHex("PowerBayWaveHover", p.WaveHover);
        SetHex("PowerBayOverlay", p.Overlay);

        // Estados semánticos
        SetHex("PowerBaySuccess", p.Light ? "#15803D" : "#22C55E");
        SetHex("PowerBayWarning", p.Light ? "#B45309" : "#E5A00D");
        SetHex("PowerBayDanger", p.Light ? "#DC2626" : "#EF4444");
        SetHex("PowerBayLike", p.Light ? "#C83246" : "#FF8A95");
        Set("PowerBayLikeSoft", Color.FromArgb(p.Light ? (byte)0x22 : (byte)0x38, 0xE0, 0x70, 0x7A));
        Set("PowerBayLikeBorder", Color.FromArgb(p.Light ? (byte)0x66 : (byte)0x73, 0xE0, 0x70, 0x7A));

        // Tokens derivados del acento elegido
        var lum = 0.2126 * a.R + 0.7152 * a.G + 0.0722 * a.B;
        var accentFg = lum > 155 ? Color.Parse("#0B0B0B") : Color.Parse("#FFFFFF");
        Set("PowerBayAccent", a);
        Set("PowerBayAccentHover", p.Light ? Mix(a, Colors.Black, 0.14) : Mix(a, Colors.White, 0.18));
        Set("PowerBayAccentText", p.Light ? Mix(a, Colors.Black, 0.12) : Mix(a, Colors.White, 0.22));
        Set("PowerBayAccentFg", accentFg);
        Set("PowerBayAccentSoft", Color.FromArgb(p.Light ? (byte)0x24 : (byte)0x2E, a.R, a.G, a.B));
        Set("PowerBayAccentBorder", Color.FromArgb(p.Light ? (byte)0x6B : (byte)0x78, a.R, a.G, a.B));

        Changed?.Invoke();
    }

    /// <summary>Pincel actual de un recurso PowerBay*; transparente si aún no existe.</summary>
    public static IBrush Brush(string key) =>
        Application.Current?.TryGetResource(key, null, out var r) == true && r is IBrush b ? b : Brushes.Transparent;

    private static Color Mix(Color a, Color b, double t) =>
        Color.FromRgb((byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
}
