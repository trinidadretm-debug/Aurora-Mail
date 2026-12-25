using AuroraMail.Helpers;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace AuroraMail.Services;

/// <summary>Tema Claro / Oscuro / Sistema y color de acento.</summary>
public static class ThemeService
{
    private static readonly List<Window> Windows = new();

    public static void Register(Window w)
    {
        Windows.Add(w);
        w.Closed += (_, _) => Windows.Remove(w);
        if (w.Content is FrameworkElement fe)
            fe.ActualThemeChanged += (_, _) => UpdateTitleBar(w);
        Apply(w);
    }

    public static ElementTheme Requested => SettingsService.Current.Theme switch
    {
        ThemeMode.Light => ElementTheme.Light,
        ThemeMode.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default // sigue al tema de Windows y cambia solo
    };

    public static void SetTheme(ThemeMode mode)
    {
        SettingsService.Current.Theme = mode;
        SettingsService.Save();
        foreach (var w in Windows.ToList()) Apply(w);
    }

    /// <summary>Botón sol/luna: alterna entre claro y oscuro según lo que se ve ahora.</summary>
    public static void Toggle(FrameworkElement root) =>
        SetTheme(root.ActualTheme == ElementTheme.Dark ? ThemeMode.Light : ThemeMode.Dark);

    public static void Apply(Window w)
    {
        if (w.Content is FrameworkElement fe) fe.RequestedTheme = Requested;
        UpdateTitleBar(w);
    }

    public static bool IsDark(Window w) => w.Content is FrameworkElement fe && fe.ActualTheme == ElementTheme.Dark;

    public static void UpdateTitleBar(Window w)
    {
        try
        {
            var tb = w.AppWindow.TitleBar;
            bool dark = IsDark(w);
            tb.ButtonBackgroundColor = Colors.Transparent;
            tb.ButtonInactiveBackgroundColor = Colors.Transparent;
            tb.ButtonForegroundColor = dark ? Color.FromArgb(255, 232, 234, 240) : Color.FromArgb(255, 21, 24, 33);
            tb.ButtonInactiveForegroundColor = dark ? Color.FromArgb(255, 110, 116, 130) : Color.FromArgb(255, 140, 146, 160);
            tb.ButtonHoverBackgroundColor = dark ? Color.FromArgb(40, 255, 255, 255) : Color.FromArgb(24, 0, 0, 0);
            tb.ButtonHoverForegroundColor = tb.ButtonForegroundColor;
            tb.ButtonPressedBackgroundColor = dark ? Color.FromArgb(60, 255, 255, 255) : Color.FromArgb(40, 0, 0, 0);
        }
        catch { }
    }

    public static Color ToColor(string hex)
    {
        var c = AvatarHelper.ParseColor(hex);
        return Color.FromArgb(c.A, c.R, c.G, c.B);
    }

    /// <summary>Aplica el color de acento a los pinceles propios y a los recursos de acento del sistema.</summary>
    public static void ApplyAccent(string hex)
    {
        var res = Application.Current.Resources;
        var c = ToColor(hex);
        if (res["AuroraAccentBrush"] is SolidColorBrush b) b.Color = c;
        if (res["AuroraAccentSoftBrush"] is SolidColorBrush s) s.Color = Color.FromArgb(0x33, c.R, c.G, c.B);
        // Pinceles de acento definidos en Themes/Theme.xaml (claro y oscuro)
        foreach (var md in res.MergedDictionaries)
            foreach (var (themeKey, td) in md.ThemeDictionaries.Select(kv => (kv.Key as string, kv.Value as ResourceDictionary)))
            {
                if (td == null) continue;
                void Set(string key, byte alpha)
                {
                    if (td.TryGetValue(key, out var v) && v is SolidColorBrush sb) sb.Color = Color.FromArgb(alpha, c.R, c.G, c.B);
                }
                Set("AccentFillColorDefaultBrush", 255);
                Set("AccentFillColorSecondaryBrush", 0xE6);
                Set("AccentFillColorTertiaryBrush", 0xCC);
                if (td.TryGetValue("AuroraOnAccentBrush", out _) && td.TryGetValue("AccentTextFillColorPrimaryBrush", out var tv) && tv is SolidColorBrush tb)
                    tb.Color = themeKey == "Light" ? Shade(c, -0.45) : c;
            }
        res["SystemAccentColor"] = c;
        res["SystemAccentColorLight1"] = Shade(c, 0.15); res["SystemAccentColorLight2"] = Shade(c, 0.3); res["SystemAccentColorLight3"] = Shade(c, 0.45);
        res["SystemAccentColorDark1"] = Shade(c, -0.15); res["SystemAccentColorDark2"] = Shade(c, -0.3); res["SystemAccentColorDark3"] = Shade(c, -0.45);
        // Reaplicar el tema fuerza a los controles a releer los recursos.
        foreach (var w in Windows.ToList())
            if (w.Content is FrameworkElement fe)
            {
                var t = fe.ActualTheme;
                fe.RequestedTheme = t == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
                fe.RequestedTheme = Requested;
            }
    }

    private static Color Shade(Color c, double amount)
    {
        byte F(byte v) => (byte)Math.Clamp(amount >= 0 ? v + (255 - v) * amount : v * (1 + amount), 0, 255);
        return Color.FromArgb(255, F(c.R), F(c.G), F(c.B));
    }

    /// <summary>
    /// Recurso según el tema REAL de la ventana (Application.Resources[key] devolvería el del tema de Windows,
    /// no el elegido en la app). Para controles creados desde código.
    /// </summary>
    public static object Resource(string key)
    {
        var res = Application.Current.Resources;
        bool dark = Windows.FirstOrDefault() is { } w && IsDark(w);
        string theme = dark ? "Dark" : "Light";
        foreach (var md in res.MergedDictionaries)
            if (md.ThemeDictionaries.TryGetValue(theme, out var td) && td is ResourceDictionary rd && rd.TryGetValue(key, out var v))
                return v;
        return res[key];
    }

    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new();
    public static SolidColorBrush Brush(string hex)
    {
        if (!BrushCache.TryGetValue(hex, out var b)) BrushCache[hex] = b = new SolidColorBrush(ToColor(hex));
        return b;
    }
}
