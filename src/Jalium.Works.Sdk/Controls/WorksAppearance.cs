using Jalium.UI;
using Jalium.UI.Media;

namespace Jalium.Works.Sdk.UI;

public enum WorksAppearanceMode { Light, Dark, HighContrast }

/// <summary>Provides shared chrome colors and an inherited motion preference for Works product templates.</summary>
public static class WorksAppearance
{
    public static readonly DependencyProperty ReduceMotionProperty = DependencyProperty.RegisterAttached(
        "ReduceMotion", typeof(bool), typeof(WorksAppearance),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetReduceMotion(DependencyObject element) => (bool)element.GetValue(ReduceMotionProperty)!;

    public static void SetReduceMotion(DependencyObject element, bool value) => element.SetValue(ReduceMotionProperty, value);

    /// <summary>Creates brush overrides to merge after the product themes in a host resource dictionary.</summary>
    public static ResourceDictionary CreatePalette(WorksAppearanceMode mode)
    {
        var resources = new ResourceDictionary();
        if (mode == WorksAppearanceMode.Light)
            return resources;
        if (mode is not (WorksAppearanceMode.Dark or WorksAppearanceMode.HighContrast))
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported Works appearance.");

        bool highContrast = mode == WorksAppearanceMode.HighContrast;
        foreach (var (key, dark, contrast) in Colors)
        {
            uint rgb = highContrast ? contrast : dark;
            resources.Add("Works." + key, new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)));
        }
        return resources;
    }

    private static readonly (string Key, uint Dark, uint HighContrast)[] Colors =
    [
        ("Paper",        0x18241E, 0x000000),
        ("Surface",      0x1F2E27, 0x101010),
        ("Rail",         0x202F27, 0x0A0A0A),
        ("Stage",        0x131E19, 0x050505),
        ("Ink",          0xEDF4EF, 0xFFFFFF),
        ("Secondary",    0xBDCCC3, 0xF3F3F3),
        ("Muted",        0xA1B3A8, 0xD8D8D8),
        ("Line",         0x496156, 0xA5A5A5),
        ("Hover",        0x30453A, 0x383838),
        ("Selection",    0x385347, 0x364458),
        ("Accent",       0x91CCAF, 0xFFEB68),
        ("AccentHover",  0xB1DFC8, 0xFFF29D),
        ("AccentBright", 0xBBD2A8, 0xFFEB68),
        ("OnAccent",     0x10271F, 0x131300),
        ("Focus",        0xDBEEA5, 0xFFEB68),
        ("FocusOnAccent",0x10271F, 0x131300),
        ("TabRail",      0x171922, 0x000000),
        ("TabSurface",   0x242632, 0x101010),
        ("TabInk",       0xE4E3EF, 0xFFFFFF),
        ("TabEdge",      0x49475D, 0xADADAD),
        ("TabHover",     0x343149, 0x383838),
        ("TabActive",    0x795FE8, 0xFFEB68),
        ("TabActiveEdge",0xD3C6FF, 0x131300),
        ("TabActiveInk", 0xFFFFFF, 0x131300),
        ("TabPending",   0xC1ACE9, 0xFFFFFF),
        ("DarkInk",      0x12231B, 0x080808),
        ("DarkText",     0xDBE9E0, 0xFFFFFF),
        ("Warn",         0xFFD0A2, 0xFFDB9D),
        ("WarnTint",     0x432F20, 0x2B200F),
        ("Blue",         0xB1D3FF, 0xA8D7FF),
        ("BlueTint",     0x283B50, 0x102640),
        ("Green",        0xA9DDBB, 0xBCF5AA),
        ("GreenTint",    0x2D4537, 0x17321A),
        ("Orange",       0xFCC3A6, 0xFFD0A6),
        ("OrangeTint",   0x483428, 0x3B210E),
        ("Red",          0xFFC2C6, 0xFFADB9),
        ("RedTint",      0x4A3133, 0x401D28)
    ];
}
