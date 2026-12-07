using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Replaces the named palettes available to a theme in one undoable edit.</summary>
    public static EditResult SetThemeColorSchemes(WorksSession session, Guid themeId, ImmutableArray<SlideThemeColorScheme> schemes,
        long? expectedRevision = null)
    {
        var (snapshot, design, theme) = ReadColorSchemeTheme(session, themeId, expectedRevision);
        var revised = design with { Themes = design.Themes.Replace(theme, theme with { ColorSchemes = schemes }) };
        return ApplyDesignEdit(session, new SetPresentationDesign(revised), snapshot.Revision);
    }

    /// <summary>Applies a saved palette and, optionally, its role mapping to masters that use the theme.</summary>
    public static EditResult ApplyThemeColorScheme(WorksSession session, Guid themeId, int schemeIndex, bool applyColorMap = false,
        long? expectedRevision = null)
    {
        var (snapshot, design, theme) = ReadColorSchemeTheme(session, themeId, expectedRevision);
        if ((uint)schemeIndex >= (uint)theme.ColorSchemes.Length)
            throw new ArgumentOutOfRangeException(nameof(schemeIndex));
        var revised = ApplyColorScheme(design, theme, theme.ColorSchemes[schemeIndex], applyColorMap);
        return ApplyDesignEdit(session, new SetPresentationDesign(revised), snapshot.Revision);
    }

    private static (DocumentSnapshot Snapshot, PresentationDesign Design, SlideThemeDesign Theme) ReadColorSchemeTheme(
        WorksSession session, Guid themeId, long? revision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not PresentationDocument { Design: { } design } ||
            design.Themes.FirstOrDefault(theme => theme.Id == themeId) is not { } theme)
            throw new ArgumentException("找不到演示文稿主题。", nameof(themeId));
        return (snapshot, design, theme);
    }

    internal static bool HasColorScheme(SlideThemeDesign theme, SlideThemeColorScheme scheme) =>
        theme.CurrentColorSchemeName == scheme.Name && SlideThemeColorScheme.SameValues(theme.Colors, scheme.Colors);

    internal static bool NeedsColorMap(PresentationDesign design, Guid themeId, SlideThemeColorScheme scheme) =>
        scheme.ColorMap is { } map && design.Masters.Any(master => master.ThemeId == themeId &&
            !SlideThemeColorScheme.SameValues(master.ColorMap ?? SlideDesignProjection.DefaultColorMap, map));

    internal static PresentationDesign ApplyColorScheme(PresentationDesign design, SlideThemeDesign theme, SlideThemeColorScheme scheme,
        bool applyColorMap)
    {
        bool changePalette = !HasColorScheme(theme, scheme);
        bool changeMap = applyColorMap && NeedsColorMap(design, theme.Id, scheme);
        if (!changePalette && !changeMap) return design;

        var previousMap = design.Masters.FirstOrDefault(master => master.ThemeId == theme.Id)?.ColorMap ?? SlideDesignProjection.DefaultColorMap;
        bool oneMap = design.Masters.Where(master => master.ThemeId == theme.Id).All(master =>
            SlideThemeColorScheme.SameValues(master.ColorMap ?? SlideDesignProjection.DefaultColorMap, previousMap));
        var previous = new SlideThemeColorScheme(theme.CurrentColorSchemeName, theme.Colors, oneMap ? previousMap : null);
        var schemes = theme.ColorSchemes;
        bool saved = schemes.Any(savedScheme => changeMap ? savedScheme.SameAs(previous) : HasColorScheme(theme, savedScheme));
        if (!saved && schemes.Length < SlideThemeColorScheme.MaximumCount)
            schemes = schemes.Add(previous);
        var updated = theme with
        {
            ColorSchemeName = scheme.Name == theme.Name ? null : scheme.Name,
            Colors = changePalette ? scheme.Colors : theme.Colors,
            ColorSchemes = schemes
        };
        return design with
        {
            Themes = design.Themes.Replace(theme, updated),
            Masters = changeMap ? design.Masters.Select(master => master.ThemeId == theme.Id
                ? master with { ColorMap = scheme.ColorMap } : master).ToImmutableArray() : design.Masters
        };
    }
}
