using System.Drawing.Drawing2D;

namespace PCVitals;

/// <summary>Fonts for one DPI and family, shared by the owner-drawn surfaces and created once.</summary>
sealed class UiFonts
{
    const string DefaultFamily = "Segoe UI";
    static readonly Dictionary<(int Dpi, string Family), UiFonts> Cache = new();

    public required Font Title, Sub, Big, Mid, Body, BodyBold, Small, Label, Icon, Heading, IconLarge;

    /// <param name="family">Null, or a family that isn't installed: the app's own font.</param>
    public static UiFonts For(int dpi, string? family = null)
    {
        if (family == null || !Installed(family)) family = DefaultFamily;
        if (Cache.TryGetValue((dpi, family), out var f)) return f;
        Font Px(string name, float px, FontStyle style = FontStyle.Regular) =>
            Create(name, (float)Math.Round(px * dpi / 96f), style);
        // Headings and values use the family's semibold face where it has one, else bold.
        string strong = Installed(family + " Semibold") ? family + " Semibold" : family;
        var strongStyle = strong == family ? FontStyle.Bold : FontStyle.Regular;
        f = new UiFonts
        {
            Title = Px(strong, 16, strongStyle),
            Sub = Px(family, 12),
            Big = Px(strong, 27, strongStyle),
            Mid = Px(strong, 17, strongStyle),
            Body = Px(family, 12.5f),
            BodyBold = Px(strong, 12.5f, strongStyle),
            Small = Px(family, 11.5f),
            Label = Px(family, 10.5f, FontStyle.Bold),
            Icon = Px(IconFamily, 14),
            Heading = Px(strong, 21, strongStyle),
            IconLarge = Px(IconFamily, 18),
        };
        Cache[(dpi, family)] = f;
        return f;
    }

    /// <summary>Windows 11's icon font, or Windows 10's, which has the same icons at the same codes.</summary>
    static string IconFamily => Installed("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

    static readonly Dictionary<string, bool> Families = new(StringComparer.OrdinalIgnoreCase);

    static bool Installed(string family)
    {
        if (Families.TryGetValue(family, out var known)) return known;
        try
        {
            using var f = new FontFamily(family);
            return Families[family] = true;
        }
        catch (ArgumentException)
        {
            return Families[family] = false;
        }
    }

    /// <summary>The font in the style asked for, or the nearest one the family has (some only come in bold or italic).</summary>
    static Font Create(string family, float px, FontStyle style)
    {
        foreach (var s in new[] { style, FontStyle.Regular, FontStyle.Bold, FontStyle.Italic })
            try { return new Font(family, px, s, GraphicsUnit.Pixel); }
            catch (ArgumentException) { }
        return new Font(DefaultFamily, px, style, GraphicsUnit.Pixel);
    }
}

/// <summary>Drawing helpers shared by the owner-drawn surfaces.</summary>
static class Gfx
{
    public const TextFormatFlags BaseFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine |
                                             TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping;

    public static void Text(Graphics g, string s, Font f, Color c, Rectangle r, TextFormatFlags flags = 0) =>
        TextRenderer.DrawText(g, s, f, r, c, BaseFlags | flags);

    public static int TextWidth(Graphics g, string s, Font f) => TextRenderer.MeasureText(g, s, f, Size.Empty, BaseFlags).Width;

    public static void FillRounded(Graphics g, Rectangle r, int radius, Color color)
    {
        using var path = RoundedPath(r, radius);
        using var brush = new SolidBrush(color);
        g.FillPath(brush, path);
    }

    public static GraphicsPath RoundedPath(Rectangle r, int radius, bool roundBottom = true)
    {
        var path = new GraphicsPath();
        int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        if (roundBottom)
        {
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        }
        else
        {
            path.AddLine(r.Right, r.Bottom, r.Left, r.Bottom);
        }
        path.CloseFigure();
        return path;
    }

    /// <summary>Area sparkline, right-aligned so the newest sample sits on the right edge.</summary>
    /// <param name="stretch">Spread the values over the full width instead of right-aligning them on the 90-sample scale.</param>
    /// <param name="slots">Right-align on this many samples instead of 90 (a graph not yet full starts part-way across).</param>
    public static void Sparkline(Graphics g, Rectangle r, float[]? values, float? fixedMax, Color color, float lineWidth, bool stretch = false, int? slots = null)
    {
        if (values == null || values.Length < 2) return;
        float max = fixedMax ?? 0;
        if (max <= 0)
        {
            foreach (var v in values) if (!float.IsNaN(v)) max = Math.Max(max, v);
            max = Math.Max(max * 1.15f, 1);
        }

        int n = stretch ? values.Length : Math.Max(values.Length, slots ?? HardwareService.HistoryLength);
        float step = r.Width / (float)(n - 1);
        int offset = n - values.Length;
        var pts = new PointF[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            float v = float.IsNaN(values[i]) ? 0 : Math.Clamp(values[i] / max, 0, 1);
            pts[i] = new PointF(r.Left + (offset + i) * step, r.Bottom - 2 - v * (r.Height - 4));
        }

        using var path = new GraphicsPath();
        path.AddLines(pts);
        path.AddLine(pts[^1], new PointF(pts[^1].X, r.Bottom));
        path.AddLine(new PointF(pts[^1].X, r.Bottom), new PointF(pts[0].X, r.Bottom));
        path.CloseFigure();
        using (var fill = new LinearGradientBrush(r, Theme.WithAlpha(color, 70), Theme.WithAlpha(color, 4), LinearGradientMode.Vertical))
            g.FillPath(fill, path);
        using (var pen = new Pen(Theme.WithAlpha(color, 220), lineWidth) { LineJoin = LineJoin.Round })
            g.DrawLines(pen, pts);
    }

    /// <summary>Compact history bar graph; draws only the track if there is no data yet.</summary>
    public static void Bars(Graphics g, Rectangle r, float[]? values, float? fixedMax, Color color, Color track, float scale)
    {
        FillRounded(g, r, (int)Math.Round(3 * scale), track);
        if (values == null || values.Length == 0) return;
        float max = fixedMax ?? 0;
        if (max <= 0)
        {
            foreach (var v in values) if (!float.IsNaN(v)) max = Math.Max(max, v);
            max = Math.Max(max * 1.1f, 1);
        }
        int step = Math.Max(2, (int)Math.Round(2 * scale));
        int barW = Math.Max(1, step - 1);
        int inner = r.Height - 2;
        int count = Math.Min(values.Length, (r.Width - 2) / step);
        using var brush = new SolidBrush(color);
        for (int k = 0; k < count; k++)
        {
            float v = values[values.Length - count + k];
            if (float.IsNaN(v)) continue;
            int h = (int)Math.Round(Math.Clamp(v / max, 0, 1) * inner);
            if (h <= 0) h = v > 0 ? 1 : 0;
            if (h == 0) continue;
            int x = r.Right - 1 - (count - k) * step;
            g.FillRectangle(brush, x, r.Bottom - 1 - h, barW, h);
        }
    }
}
