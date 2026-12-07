using System.Collections.Immutable;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Drawing;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationColorSchemeTests
{
    private static readonly ImmutableDictionary<string, string> AlternateColors = SlideDesignProjection.DefaultColors
        .SetItem("accent1", "#1E6D8C").SetItem("accent2", "#4F845D").SetItem("accent3", "#A56343").SetItem("lt2", "#EDF4F4");
    private static readonly ImmutableDictionary<string, string> AlternateMap = SlideDesignProjection.DefaultColorMap
        .SetItem("accent1", "accent3").SetItem("bg1", "lt2");
    private static readonly ImmutableDictionary<string, string> SlideMap = SlideDesignProjection.DefaultColorMap.SetItem("accent1", "accent2");

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task SavedSchemesRoundTripAcrossSeparateNativePartsForASharedTheme(WorksFormat format)
    {
        await using var session = await Create();
        var deck = PowerPointSdk.GetDocument(session);
        var theme = Assert.Single(deck.Design!.Themes);
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, format);
        output.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            using var native = Pptx.Open(output, false);
            var parts = native.PresentationPart!.SlideMasterParts.Select(part => part.ThemePart!).ToArray();
            Assert.Equal(2, parts.Select(part => part.Uri).Distinct().Count());
            var errors = new OpenXmlValidator(FileFormatVersions.Office2021).Validate(native).Select(error => error.Description).ToArray();
            Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors));
            foreach (var part in parts)
            {
                Assert.Equal("Works original", part.Theme!.ThemeElements!.ColorScheme!.Name!.Value);
                var alternates = part.Theme.GetFirstChild<ExtraColorSchemeList>()!.Elements<ExtraColorScheme>().ToArray();
                Assert.Equal(2, alternates.Length);
                Assert.Equal("Harbor", alternates[0].GetFirstChild<ColorScheme>()!.Name!.Value);
                Assert.Equal(ColorSchemeIndexValues.Accent3, alternates[0].GetFirstChild<ColorMap>()!.Accent1!.Value);
                Assert.Null(alternates[1].GetFirstChild<ColorMap>());
            }
        }
        output.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(output, new("palettes" + DocumentStore.Extension(format)));
        var restored = PowerPointSdk.GetDocument(reopened).Design!;
        var actual = Assert.Single(restored.Themes);
        Assert.Equal(theme.Id, actual.Id);
        Assert.Equal(theme.CurrentColorSchemeName, actual.CurrentColorSchemeName);
        Assert.Equal(2, actual.ColorSchemes.Length);
        Assert.True(actual.ColorSchemes[0].SameAs(theme.ColorSchemes[0]));
        Assert.True(actual.ColorSchemes[1].SameAs(theme.ColorSchemes[1]));
        Assert.All(restored.Masters, master => Assert.Equal(theme.Id, master.ThemeId));
    }

    [Fact]
    public async Task ApplyingAndUndoingAPaletteRepaintsLinkedColorsAndPreservesLocalMappings()
    {
        await using var session = await Create();
        var theme = Assert.Single(PowerPointSdk.GetDocument(session).Design!.Themes);
        var before = await PagePixels(session);
        await PagePixels(session);
        var stats = PowerPointSdk.GetPageRenderStatistics(session);
        Assert.True(stats.ReusedPages > 0);
        Assert.Equal((SlideDesignProjection.DefaultColors["accent1"], "#778899"), before);

        Assert.True(PowerPointSdk.ApplyThemeColorScheme(session, theme.Id, 0).Changed);
        var switched = PowerPointSdk.GetDocument(session);
        Assert.Equal("Harbor", switched.Design!.Themes[0].CurrentColorSchemeName);
        Assert.Equal("#1E6D8C", switched.Slides[0].Objects[0].Fill);
        Assert.Equal("#4F845D", switched.Slides[1].Objects[0].Fill);
        Assert.Null(switched.Design.Masters[0].ColorMap);
        Assert.Contains(switched.Design.Themes[0].ColorSchemes, variant => variant.Name == "Works original");
        Assert.Equal(("#1E6D8C", "#778899"), await PagePixels(session));
        Assert.Equal(stats.RecordedPages + 1, PowerPointSdk.GetPageRenderStatistics(session).RecordedPages);

        Assert.True(PowerPointSdk.ApplyThemeColorScheme(session, theme.Id, 0, applyColorMap: true).Changed);
        var mapped = PowerPointSdk.GetDocument(session);
        Assert.All(mapped.Design!.Masters, master => Assert.True(SlideThemeColorScheme.SameValues(AlternateMap, master.ColorMap)));
        Assert.Equal("#EDF4F4", mapped.Slides[0].Background);
        Assert.Equal("#A56343", mapped.Slides[0].Objects[0].Fill);
        Assert.Equal("#4F845D", mapped.Slides[1].Objects[0].Fill);
        Assert.Equal(("#A56343", "#778899"), await PagePixels(session));
        Assert.False(PowerPointSdk.ApplyThemeColorScheme(session, theme.Id, 0, applyColorMap: true).Changed);

        Assert.True(session.Undo());
        Assert.Equal(("#1E6D8C", "#778899"), await PagePixels(session));
        Assert.True(session.Undo());
        Assert.Equal(before, await PagePixels(session));
        Assert.True(session.Redo());
        Assert.True(session.Redo());
        Assert.Equal(("#A56343", "#778899"), await PagePixels(session));
    }

    [Fact]
    public async Task EditingTheCatalogKeepsTheActivePaletteUntilItIsExplicitlyApplied()
    {
        await using var session = await Create();
        var theme = Assert.Single(PowerPointSdk.GetDocument(session).Design!.Themes);
        var current = new SlideThemeColorScheme("Backup", theme.Colors);
        PowerPointSdk.SetThemeColorSchemes(session, theme.Id, [current]);
        var revised = Assert.Single(PowerPointSdk.GetDocument(session).Design!.Themes);
        Assert.Equal(current, Assert.Single(revised.ColorSchemes));
        Assert.Equal("Works original", revised.CurrentColorSchemeName);
        Assert.Equal(theme.Colors, revised.Colors);
        Assert.True(session.Undo());
        Assert.Equal(2, PowerPointSdk.GetDocument(session).Design!.Themes[0].ColorSchemes.Length);
    }

    private static async Task<WorksSession> Create()
    {
        await using var seed = PowerPointSdk.Create();
        var catalog = PowerPointSdk.CreateDesign(seed);
        var theme = catalog.Themes[0] with
        {
            ColorSchemeName = "Works original",
            ColorSchemes = [new("Harbor", AlternateColors, AlternateMap), new("Garden", AlternateColors.SetItem("accent1", "#5B714F"))]
        };
        var first = catalog.Masters[0];
        var second = first with { Id = Guid.NewGuid(), Name = "Secondary master" };
        var sourceLayout = catalog.Layouts[0];
        var secondLayout = sourceLayout with { Id = Guid.NewGuid(), MasterId = second.Id };
        catalog = catalog with { Themes = [theme], Masters = [first, second], Layouts = [sourceLayout, secondLayout] };
        var slides = ImmutableArray.Create(Page(sourceLayout, null), Page(secondLayout, SlideMap));
        return PowerPointSdk.FromDocument(new(Guid.NewGuid(), slides, 400, 220) { Design = catalog });

        static Slide Page(SlideLayoutDesign layout, ImmutableDictionary<string, string>? map) =>
            new(Guid.NewGuid(), "#FFFFFF", [
                new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(30, 30, 140, 100), Fill: "#FFFFFF")
                { Design = new(Fill: new("accent1", FromTheme: true)) },
                new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(205, 30, 140, 100), Fill: "#778899")
            ]) { Design = new(layout.Id, ColorMap: map) };
    }

    private static async Task<(string Bound, string Direct)> PagePixels(WorksSession session)
    {
        using var image = new MemoryStream();
        await session.RenderPagePngAsync(image, new(Dpi: 72));
        var raster = RasterAssetDecoder.Decode(RasterAsset.Read(image.ToArray()));
        return (PixelAt(80, 80), PixelAt(255, 80));

        string PixelAt(int x, int y)
        {
            int offset = (y * raster.Width + x) * 4;
            return $"#{raster.Pixels[offset]:X2}{raster.Pixels[offset + 1]:X2}{raster.Pixels[offset + 2]:X2}";
        }
    }
}
