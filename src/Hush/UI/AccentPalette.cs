using System.Windows.Media;

namespace Hush;

// Colorful theme options (Settings > Appearance > Main color; owner, November 25, 2026).
// The default is Hush blue (#8DB8F2 Night / #2F6BC2 Light); Hush Cyan, Sea Teal, Soft Indigo, Calm Violet and Slate Silver stay as colorful choices.
// Each swatch drives the whole Evening (Night) & Morning (Light) palette harmoniously: card tint, soft edge, top-center glow, primary button vertical gradient,
// bottom-only underglow, switches and selection bars — while keeping every choice readable and clear of the three risk colors (green Safe, amber Review, the one Clean red).
public sealed record AccentSwatch(
    string Id, string Name,
    string Color, string Hover, string LightColor, string LightHover,
    string DarkGlow, string LightGlow,
    string DarkEdge, string LightTint,
    string DarkPrimaryTop, string DarkPrimaryBottom,
    string LightPrimaryTop, string LightPrimaryBottom,
    string LightUnderglow)
{
    public Color ColorValue => (Color)ColorConverter.ConvertFromString(Color);
    public Color LightColorValue => (Color)ColorConverter.ConvertFromString(LightColor);
    public string For(bool light) => light ? LightColor : Color;
    public string HoverFor(bool light) => light ? LightHover : Hover;
    public string GlowFor(bool light) => light ? LightGlow : DarkGlow;
    public string TintHex(bool light) => (light ? LightTint : Color).TrimStart('#');
    public string EdgeHex(bool light) => (light ? LightTint : DarkEdge).TrimStart('#');
    public string PrimaryTop(bool light) => light ? LightPrimaryTop : DarkPrimaryTop;
    public string PrimaryBottom(bool light) => light ? LightPrimaryBottom : DarkPrimaryBottom;
    public string UnderglowHex(bool light) => (light ? LightUnderglow : Color).TrimStart('#');
}

public static class AccentPalette
{
    public const string DefaultId = "default-blue";
    // The surfaces the Light (Morning) shade must be readable on: the window (#EEF3FA) and soft-tinted cards/raised surfaces.
    internal const string LightWindow = "#EEF3FA", LightRaised = "#E2EBF7";
    internal const double LightContrast = 4.5;

    public static readonly IReadOnlyList<AccentSwatch> All =
    [
        // Exact Evening & Morning reference blue (shepherd-premium-ui Tokens.axaml, 2026-11-25)
        new("default-blue", "Hush blue",
            "#8DB8F2", "#A6C8F5", "#2F6BC2", "#255CAD",
            "#18294A", "#D2E1F5",
            "#A0BEE6", "#2E68BE",
            "#9CC3F5", "#7FA9E6",
            "#5B93E3", "#2F6BC2",
            "#5CA5FF"),
        // Hush's classic icon cyan (kept so existing preferences with "hush-blue" continue seamlessly)
        Make("hush-blue", "Hush cyan", "#3FC3EE", "#8EDDF7", darkGlow: "#0F2C3D", lightGlow: "#CBEBF7", darkEdge: "#7DD4F4", lightUnderglow: "#38C3F2"),
        Make("hush-teal", "Sea teal", "#38CFC8", "#7FE3DD", darkGlow: "#0F2D33", lightGlow: "#CAECEA", darkEdge: "#78E0DA", lightUnderglow: "#30C8C0"),
        Make("indigo", "Soft indigo", "#879BFF", "#AEBDFD", darkGlow: "#1B2248", lightGlow: "#D8DDF8", darkEdge: "#A4B2FF", lightUnderglow: "#7288FF"),
        Make("violet", "Calm violet", "#A78BFA", "#C4B0FD", darkGlow: "#221D42", lightGlow: "#E3DAF8", darkEdge: "#C2AEFC", lightUnderglow: "#9C78FF"),
        Make("orchid", "Soft orchid", "#D58CF0", "#E4B4F7", darkGlow: "#2A1B3F", lightGlow: "#EEDAF6", darkEdge: "#DFB0F5", lightUnderglow: "#C875EB"),
        Make("silver", "Slate silver", "#AEB9C9", "#D0D8E4", darkGlow: "#1A2332", lightGlow: "#DCE3EE", darkEdge: "#BEC8D6", lightUnderglow: "#768EAE"),
    ];

    // An unknown id (also the old id this colour had in the unreleased November 25, 2026 build) falls back to the first colour, which is this one.
    public static AccentSwatch Find(string? id) => All.FirstOrDefault(swatch => swatch.Id == id) ?? All[0];
    public static string Normalize(string? id) => Find(id).Id;

    private static AccentSwatch Make(string id, string name, string dark, string darkHover, string darkGlow, string lightGlow, string darkEdge, string lightUnderglow, string? light = null, string? lightHover = null)
    {
        light ??= DarkenForLight(dark);
        lightHover ??= Shade(light, -0.07);
        string darkTop = Shade(dark, +0.07);
        string darkBot = Shade(dark, -0.04);
        string lightTop = Shade(light, +0.11);
        return new AccentSwatch(id, name, dark, darkHover, light, lightHover, darkGlow, lightGlow, darkEdge, light, darkTop, darkBot, lightTop, light, lightUnderglow);
    }

    // The same hue, darkened in small steps until it reaches LightContrast on the Morning window.
    internal static string DarkenForLight(string dark)
    {
        var (h, s, l) = ToHsl(dark);
        for (int step = 0; step < 70; step++)
        {
            string candidate = FromHsl(h, Math.Min(1, s * (0.85 + 0.003 * step)), l - 0.01 * step);
            if (Contrast(candidate, LightWindow) >= LightContrast) return candidate;
        }
        return FromHsl(h, s, 0.25);
    }

    private static string Shade(string hex, double lightnessChange) { var (h, s, l) = ToHsl(hex); return FromHsl(h, s, Math.Clamp(l + lightnessChange, 0, 1)); }

    internal static double Contrast(string a, string b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static double Luminance(string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        static double Channel(byte value) { double v = value / 255.0; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static (double H, double S, double L) ToHsl(string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0, max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), l = (max + min) / 2, d = max - min;
        if (d == 0) return (0, 0, l);
        double s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        double h = max == r ? (g - b) / d + (g < b ? 6 : 0) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h * 60, s, l);
    }

    private static string FromHsl(double h, double s, double l)
    {
        l = Math.Clamp(l, 0, 1);
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2, r, g, b;
        (r, g, b) = (int)(h / 60) switch { 0 => (c, x, 0.0), 1 => (x, c, 0.0), 2 => (0.0, c, x), 3 => (0.0, x, c), 4 => (x, 0.0, c), _ => (c, 0.0, x) };
        static int B(double v) => (int)Math.Round(Math.Clamp(v, 0, 1) * 255);
        return $"#{B(r + m):X2}{B(g + m):X2}{B(b + m):X2}";
    }
}
