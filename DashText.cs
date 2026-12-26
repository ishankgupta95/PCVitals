namespace PCVitals;

/// <summary>
/// The user's text size and font for the dashboard, hover cards and settings window, and
/// the colours of the first two (Settings → Appearance).
/// The size changes the text alone: tiles, graphs, icons and spacing stay as they are, and a row or
/// column only grows once larger text no longer fits in it. Everything defaults to the theme.
/// </summary>
static class DashText
{
    public static readonly int[] Scales = { 90, 100, 110, 125, 150, 175, 200 };

    /// <summary>Below this contrast with the background a chosen colour is as good as invisible.</summary>
    const double MinContrast = 1.6;

    static Color? _text, _dim;

    public static int ScalePercent { get; private set; } = 100;
    /// <summary>Font family, or null for the app's own (Segoe UI).</summary>
    public static string? Font { get; private set; }

    public static void Apply(AppSettings s)
    {
        ScalePercent = Math.Clamp(s.DashboardTextScale, Scales[0], Scales[^1]);
        Font = string.IsNullOrWhiteSpace(s.DashboardFont) ? null : s.DashboardFont.Trim();
        _text = PanelColor.Parse(s.DashboardTextColor);
        _dim = PanelColor.Parse(s.DashboardDimTextColor);
    }

    /// <summary>The text's fonts on a display with <paramref name="dpi"/>. Only text follows the text size: see <see cref="Fit"/>.</summary>
    public static UiFonts Fonts(int dpi, int? percent = null) => UiFonts.For((int)Math.Round(dpi * (percent ?? ScalePercent) / 100.0), Font);

    /// <summary>For standard controls: <paramref name="points"/> at 100%, in the chosen size and font.</summary>
    public static Font Points(float points, bool strong = false) => UiFonts.Points(Font, points * ScalePercent / 100f, strong);

    /// <summary>
    /// The size, in pixels, of something that holds text: <paramref name="box"/> as designed whatever the text size,
    /// unless larger text (<paramref name="text"/> high or wide at 100%) no longer fits in it.
    /// </summary>
    public static int Fit(float box, float text, int dpi, int? percent = null) =>
        (int)Math.Round(Math.Max(box, text * (percent ?? ScalePercent) / 100f) * dpi / 96f);

    /// <summary>Values and headings.</summary>
    public static Color Text => Readable(_text, Theme.Surface) ?? Theme.Text;
    /// <summary>Labels and sensor names.</summary>
    public static Color TextDim => Readable(_dim, Theme.Surface) ?? Theme.TextDim;
    /// <summary>Captions, column headings, min / avg / max: the secondary colour, a little quieter.</summary>
    public static Color TextFaint => Readable(_dim, Theme.Surface) is { } c ? PanelColor.Mix(c, Theme.Surface, 0.2f) : Theme.TextFaint;

    /// <summary>
    /// <paramref name="chosen"/>, or null when it would vanish into <paramref name="background"/> (white text
    /// picked for the dark theme, after switching to the light one).
    /// </summary>
    internal static Color? Readable(Color? chosen, Color background) =>
        chosen is { } c && Contrast(c, background) >= MinContrast ? Color.FromArgb(255, c) : null;

    /// <summary>WCAG contrast ratio, 1 (same) to 21 (black on white).</summary>
    internal static double Contrast(Color a, Color b)
    {
        static double Channel(byte v)
        {
            double x = v / 255.0;
            return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }
}
