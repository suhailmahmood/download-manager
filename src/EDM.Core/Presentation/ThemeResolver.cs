using System.Globalization;

namespace EDM.Presentation;

public readonly record struct Rgb(byte R, byte G, byte B)
{
    /// <summary>#RGB, #RRGGBB or #AARRGGBB (alpha ignored); null when the text is none of these.</summary>
    public static Rgb? ParseHex(string? text)
    {
        var t = (text ?? "").Trim().TrimStart('#');
        if (t.Length == 3) t = string.Concat(t.Select(c => $"{c}{c}"));
        if (t.Length == 8) t = t[2..];
        if (t.Length != 6 || !int.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) return null;
        return new Rgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    /// <summary>Hue in degrees (0 to below 360), saturation and value 0-1.</summary>
    public (double H, double S, double V) ToHsv()
    {
        double r = R / 255.0, g = G / 255.0, b = B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        double s = max == 0 ? 0 : d / max;
        double h = d == 0 ? 0 : max == r ? 60 * (((g - b) / d) % 6) : max == g ? 60 * ((b - r) / d + 2) : 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
        return (h, s, max);
    }

    /// <summary>The color of a hue in degrees (0 to below 360), saturation and value 0-1.</summary>
    public static Rgb FromHsv(double h, double s, double v)
    {
        double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
        (double r, double g, double b) = (int)(h / 60) switch { 0 => (c, x, 0d), 1 => (x, c, 0d), 2 => (0d, c, x), 3 => (0d, x, c), 4 => (x, 0d, c), _ => (c, 0d, x) };
        return new Rgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }
}

/// <summary>Everything the look of the window depends on, as plain values: the UI settings plus what Windows says.</summary>
/// <param name="ForcedDark">true = Dark, false = Light, null = Auto (follows Windows, or the painted color for an opaque window).</param>
/// <param name="OpaqueWindow">The "None" backdrop: the window is painted with one opaque color.</param>
/// <param name="TintHex">#RRGGBB; empty = the Windows accent color.</param>
/// <param name="TintOpacity">Tint strength 0-100: the blend toward the tint for an opaque window, else mapped by <see cref="ThemeResolver.TintAlpha"/>.</param>
public sealed record ThemeInput(bool? ForcedDark, bool OpaqueWindow, string TintHex, int TintOpacity, bool SystemDark, Rgb SystemAccent);

/// <summary>The decisions made for a <see cref="ThemeInput"/>. When <see cref="AccentFromSystem"/> is set the accent shades are the Windows accent's own, not <see cref="Accent"/> and <see cref="AccentHover"/>.</summary>
public sealed record ResolvedTheme(bool Dark, Rgb Tint, byte TintAlpha, Rgb Plain, bool AccentFromSystem, Rgb Accent, Rgb AccentHover);

/// <summary>Settings and system facts in, the resolved light/dark choice, tint, plain window color and accent out. No UI types, so every rule is testable.</summary>
public static class ThemeResolver
{
    public static readonly Rgb DefaultTint = new(0x1B, 0x1F, 0x2A);
    public static readonly Rgb PlainDark = new(0x20, 0x20, 0x20), PlainLight = new(0xF3, 0xF3, 0xF3);
    /// <summary>Luminance below this counts as a dark color.</summary>
    public const double DarkLuminance = 140;
    /// <summary>A tint with less saturation than this has no hue to build an accent from.</summary>
    public const double MinAccentSaturation = 0.15;
    /// <summary>The derived accent's saturation is kept in this range: muted enough to sit with the tint, still clearly colored.</summary>
    public const double AccentMinSaturation = 0.35, AccentMaxSaturation = 0.55;
    /// <summary>Relative luminance (WCAG) of the derived accent and its hover shade. The accent carries white text, so it stays mid-dark
    /// in both themes; on a dark UI it is a little lighter so it still reads as a highlight against the dark window.</summary>
    public const double AccentLumDark = 0.20, AccentHoverLumDark = 0.26, AccentLumLight = 0.14, AccentHoverLumLight = 0.10;
    /// <summary>Tint opacity at 100% strength over a see-through material: the rest of the material always shows through.</summary>
    public const double MaxTintAlpha = 0.5;
    /// <summary>Up to this strength the tint opacity equals the strength (20% = the Files app's #32 alpha); above it rises linearly to <see cref="MaxTintAlpha"/> at 100%.</summary>
    public const double TintKnee = 0.2;

    public static ResolvedTheme Resolve(ThemeInput i)
    {
        bool wantDark = i.ForcedDark ?? i.SystemDark;
        bool custom = !string.IsNullOrWhiteSpace(i.TintHex);
        var tint = custom ? Rgb.ParseHex(i.TintHex) ?? DefaultTint : i.SystemAccent;
        double k = Math.Clamp(i.TintOpacity, 0, 100) / 100.0;

        var plainBase = wantDark ? PlainDark : PlainLight;
        byte L(byte a, byte b) => (byte)Math.Round(a + (b - a) * k);
        var plain = new Rgb(L(plainBase.R, tint.R), L(plainBase.G, tint.G), L(plainBase.B, tint.B));

        // an opaque window in Auto follows the color it paints (a pale tint flips the text); an explicit Light or Dark is always obeyed
        bool dark = i.OpaqueWindow && i.ForcedDark == null ? IsDark(plain) : wantDark;
        var alpha = (byte)Math.Round(TintAlpha(k) * 255);

        var (h, sat, _) = Hsl(tint);
        if (custom && sat >= MinAccentSaturation)
        {
            // the tint's hue, muted, at a fixed luminance: white text stays readable on it and every hue sits at the same weight
            var s = Math.Clamp(sat, AccentMinSaturation, AccentMaxSaturation);
            return new(dark, tint, alpha, plain, false,
                AtLuminance(h, s, dark ? AccentLumDark : AccentLumLight), AtLuminance(h, s, dark ? AccentHoverLumDark : AccentHoverLumLight));
        }
        return new(dark, tint, alpha, plain, true, default, default);
    }

    /// <summary>Tint opacity (0-1) over a see-through material for a strength of 0-1: the strength itself up to <see cref="TintKnee"/>,
    /// then a gentler straight line that ends at <see cref="MaxTintAlpha"/>, so every step still adds tint.</summary>
    public static double TintAlpha(double strength)
    {
        var k = Math.Clamp(strength, 0, 1);
        return k <= TintKnee ? k : TintKnee + (k - TintKnee) * (MaxTintAlpha - TintKnee) / (1 - TintKnee);
    }

    /// <summary>Text and marks on the accent stay white while white keeps at least this contrast with it (WCAG's minimum for UI parts and bold text).</summary>
    public const double OnAccentMinContrast = 3.0;
    public static readonly Rgb White = new(0xFF, 0xFF, 0xFF), Black = new(0, 0, 0);

    /// <summary>WCAG contrast ratio of two colors, 1 (none) to 21 (black on white).</summary>
    public static double Contrast(Rgb a, Rgb b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>The color of text and marks drawn on the accent: white, or black when the accent or its hover shade is too light for white
    /// (the Windows accent's light shades on a dark UI). Both shades decide, so the text does not flip on hover.</summary>
    public static Rgb OnAccent(Rgb accent, Rgb hover) =>
        Math.Min(Contrast(White, accent), Contrast(White, hover)) >= OnAccentMinContrast ? White : Black;

    public static bool IsDark(Rgb c) => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) < DarkLuminance;

    /// <summary>WCAG relative luminance, 0 (black) to 1 (white).</summary>
    public static double Luminance(Rgb c)
    {
        static double Lin(byte v) { var x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    /// <summary>The color of the given hue and saturation whose relative luminance is closest to the target (luminance rises with HSL lightness).</summary>
    public static Rgb AtLuminance(double h, double s, double target)
    {
        double lo = 0, hi = 1;
        for (int n = 0; n < 30; n++)
        {
            var mid = (lo + hi) / 2;
            if (Luminance(FromHsl(h, s, mid)) < target) lo = mid; else hi = mid;
        }
        return FromHsl(h, s, (lo + hi) / 2);
    }

    /// <summary>Hue in degrees, saturation and lightness 0-1.</summary>
    public static (double H, double S, double L) Hsl(Rgb c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min, l = (max + min) / 2;
        if (d == 0) return (0, 0, l);
        double s = d / (1 - Math.Abs(2 * l - 1));
        double h = max == r ? ((g - b) / d + (g < b ? 6 : 0)) : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        return (h * 60, s, l);
    }

    public static Rgb FromHsl(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
        var (r, g, b) = (int)(h / 60) switch { 0 => (c, x, 0.0), 1 => (x, c, 0.0), 2 => (0.0, c, x), 3 => (0.0, x, c), 4 => (x, 0.0, c), _ => (c, 0.0, x) };
        byte B(double v) => (byte)Math.Round(Math.Clamp(v + m, 0, 1) * 255);
        return new Rgb(B(r), B(g), B(b));
    }
}
