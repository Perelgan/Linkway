using System.Windows;
using System.Windows.Media;

namespace VPNDesktop;

internal enum AppearanceMode { System, Light, Dark }
internal enum MenuPosition { Left, Right, Top, Bottom }

internal sealed record AppearanceOptions
{
    public AppearanceMode Mode { get; init; } = AppearanceMode.System;
    public MenuPosition Menu { get; init; }
    public bool IconsOnly { get; init; }
    public string? Accent { get; init; }
    public bool Glass { get; init; }
    public int PanelOpacity { get; init; } = 85;
    public int BackgroundDim { get; init; }

    public AppearanceOptions Normalize() => this with
    {
        Mode = Enum.IsDefined(Mode) ? Mode : AppearanceMode.System,
        Menu = Enum.IsDefined(Menu) ? Menu : MenuPosition.Left,
        Accent = TryAccent(Accent, out var color) ? $"#{color.R:X2}{color.G:X2}{color.B:X2}" : null,
        PanelOpacity = Math.Clamp(PanelOpacity, 60, 100), BackgroundDim = Math.Clamp(BackgroundDim, 0, 60)
    };

    public static AppearanceOptions FromSettings(ClientSettings settings) =>
        (settings.Appearance ?? new AppearanceOptions { Mode = settings.LightTheme ? AppearanceMode.Light : AppearanceMode.Dark }).Normalize();

    public static bool IsLight(AppearanceMode mode, bool systemLight) => mode == AppearanceMode.Light || mode == AppearanceMode.System && systemLight;

    public static bool TryAccent(string? value, out Color color)
    {
        color = default;
        if (value is not { Length: 7 } || value[0] != '#' || value.AsSpan(1).ContainsAnyExcept("0123456789abcdefABCDEF"))
            return false;
        color = Color.FromRgb(Convert.ToByte(value.Substring(1, 2), 16), Convert.ToByte(value.Substring(3, 2), 16), Convert.ToByte(value.Substring(5, 2), 16));
        return true;
    }
}

internal static class AppearancePalette
{
    public static ResourceDictionary Create(bool light, AppearanceOptions options, bool glass)
    {
        var palette = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/VPNDesktop;component/Theme{(light ? "Light" : "Dark")}.xaml")
        };
        Color Get(string key) => ((SolidColorBrush)palette[key]).Color;
        void Set(string key, Color color) => palette[key] = new SolidColorBrush(color);
        Color surface = Get("Surface"), panel = Get("Panel");
        if (AppearanceOptions.TryAccent(options.Accent, out Color accent))
        {
            // Selected text and button labels keep contrast even for very light/dark custom accents.
            Color selected = Blend(accent, panel, light ? 0.14 : 0.22);
            Set("Accent", Legible(accent, selected));
            Set("PrimaryFill", accent);
            Set("PrimaryInk", Contrast(accent, Colors.White) > Contrast(accent, Colors.Black) ? Colors.White : Colors.Black);
            Set("Selected", selected);
            Set("Hover", Blend(accent, panel, light ? 0.08 : 0.12));
            Set("SelectionLine", Blend(accent, Get("Ink"), 0.65));
            Set("Route", Legible(accent, surface));
        }
        Set("EditorPanel", Get("Panel"));
        if (glass && options.Glass)
        {
            double opacity = options.PanelOpacity / 100d;
            Color worstBackdrop = light ? Colors.Black : Colors.White;
            foreach (string key in new[] { "Surface", "Sidebar", "Panel", "Field" })
            {
                Color color = Get(key);
                if (key == "Surface")
                {
                    color = Blend(Colors.Black, color, options.BackgroundDim / 100d);
                    for (int step = 0; step <= 100; step++)
                    {
                        Color candidate = Blend(light ? Colors.White : Colors.Black, color, step / 100d);
                        if (Contrast(Get("Ink"), Blend(candidate, worstBackdrop, opacity)) >= 4.5)
                        {
                            color = candidate;
                            break;
                        }
                    }
                }
                color.A = (byte)Math.Round(opacity * 255);
                Set(key, color);
            }
            Color background = Blend(Get("Surface"), worstBackdrop, opacity);
            Set("Ink", Legible(Get("Ink"), background));
            Set("Muted", Legible(Get("Muted"), background));
        }
        return palette;
    }

    private static Color Blend(Color first, Color second, double amount) => Color.FromRgb(
        (byte)Math.Round(first.R * amount + second.R * (1 - amount)),
        (byte)Math.Round(first.G * amount + second.G * (1 - amount)),
        (byte)Math.Round(first.B * amount + second.B * (1 - amount)));

    private static Color Legible(Color color, Color background)
    {
        Color destination = Contrast(Colors.White, background) > Contrast(Colors.Black, background) ? Colors.White : Colors.Black;
        for (int step = 0; step <= 100; step++)
        {
            Color candidate = Blend(destination, color, step / 100d);
            if (Contrast(candidate, background) >= 4.5)
                return candidate;
        }
        return destination;
    }

    internal static double Contrast(Color first, Color second)
    {
        static double Luminance(Color color)
        {
            static double Linear(byte channel) => channel / 255d <= 0.04045 ? channel / 255d / 12.92 : Math.Pow((channel / 255d + 0.055) / 1.055, 2.4);
            return 0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);
        }
        double a = Luminance(first), b = Luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }
}
