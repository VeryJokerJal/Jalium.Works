using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;

namespace Jalium.Works.Tests;

public sealed class PresentationDesignTests
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";

    [Theory]
    [InlineData(Engine.DocumentFormat.Pptx)]
    [InlineData(Engine.DocumentFormat.Works)]
    public async Task LinkedMasterChangesRoundTripWithoutOverwritingLocalFormatting(Engine.DocumentFormat format)
    {
        await using var seed = PowerPointSdk.Create();
        var design = BuildDesign(seed);
        using var native = await WriteFixtureAsync(design);
        await using var input = await PowerPointSdk.OpenAsync(native, new WorksOpenOptions("native-theme.pptx"));
        var doc = PowerPointSdk.GetDocument(input);
        Assert.Equal(2, doc.Design!.Masters.Length);
        Assert.Equal(3, doc.Design.Layouts.Length);
        Assert.Equal(2, doc.Design.Themes.Length);
        Assert.Equal(80, doc.Slides[0].Objects[0].Bounds.X);
        Assert.Equal(125, doc.Slides[1].Objects[0].Bounds.X);
        Assert.Equal(80, doc.Slides[2].Objects[0].Bounds.X);
        Assert.Equal("#247658", doc.Slides[0].Objects[0].Color);
        Assert.Equal("#ECE7FE", doc.Slides[2].Background);
        Assert.Equal("#247658", Assert.Single(doc.Slides[0].InheritedArtwork).Fill);
        Assert.Empty(doc.Slides[1].InheritedArtwork);
        Assert.Empty(input.Compatibility.Where(notice => notice.Code == "PPT-MASTER"));

        var inherited = doc.Slides[0].Objects[0];
        PowerPointSdk.MoveObjects(input, doc.Slides[0].Id, [inherited.Id], 12, 0, bypassSnapping: true);
        var moved = PowerPointSdk.GetDocument(input);
        Assert.Equal(92, moved.Slides[0].Objects[0].Bounds.X);
        Assert.False(moved.Slides[0].Objects[0].Design!.Inherited.HasFlag(SlideInheritedFormatting.Bounds));
        var master = moved.Design!.Masters[0];
        var title = master.Placeholders[0];
        var theme = moved.Design.Themes.Single(theme => theme.Id == master.ThemeId);
        var replacement = master with
        {
            Placeholders = master.Placeholders.SetItem(0, title with
            {
                Formatting = title.Formatting with { Bounds = title.Formatting.Bounds! with { X = 140 }, PointSize = 39 }
            })
        };
        var changedTheme = theme with { Colors = theme.Colors.SetItem("accent1", "#315FAD"), MajorLatinFont = "Liberation Serif" };
        var catalog = moved.Design with { Masters = moved.Design.Masters.Replace(master, replacement), Themes = moved.Design.Themes.Replace(theme, changedTheme) };
        PowerPointSdk.SetDesign(input, catalog);
        CheckAppearance(PowerPointSdk.GetDocument(input));
        Assert.True(input.Undo());
        Assert.Equal("#247658", PowerPointSdk.GetDocument(input).Slides[0].Objects[0].Color);
        Assert.True(input.Redo());
        CheckAppearance(PowerPointSdk.GetDocument(input));

        using var output = new MemoryStream();
        await input.SaveCopyAsync(output, format);
        output.Position = 0;
        if (format == Engine.DocumentFormat.Pptx)
        {
            using (var package = Pptx.Open(output, false))
                Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package).Select(error => error.Description));
            output.Position = 0;
            using var zip = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true);
            var second = ReadPart(zip, "ppt/slides/slide2.xml").Descendants(P + "sp").First();
            Assert.Single(second.Descendants(P + "ph"));
            Assert.Empty(second.Descendants(A + "xfrm"));
            Assert.Equal("accent1", (string?)ReadPart(zip, "ppt/slides/slide1.xml")
                .Descendants(A + "schemeClr").Last().Attribute("val"));
            Assert.NotNull(zip.GetEntry("ppt/notesMasters/notesMaster1.xml"));
        }
        output.Position = 0;
        await using var restored = await PowerPointSdk.OpenAsync(output, new WorksOpenOptions("changed" + DocumentStore.Extension(format)));
        CheckAppearance(PowerPointSdk.GetDocument(restored));

        static void CheckAppearance(PresentationDocument result)
        {
            Assert.Equal(92, result.Slides[0].Objects[0].Bounds.X);
            Assert.Equal(125, result.Slides[1].Objects[0].Bounds.X);
            Assert.Equal(39, result.Slides[0].Objects[0].PointSize);
            Assert.Equal(39, result.Slides[1].Objects[0].PointSize);
            Assert.Equal("#315FAD", result.Slides[0].Objects[0].Color);
            Assert.Equal("Liberation Serif", result.Slides[0].Objects[0].TextBox?.LatinFont);
            Assert.Equal("#DDCCBB", result.Slides[0].Objects[1].Fill);
            Assert.Equal("#315FAD", result.Slides[0].Objects[2].Fill);
            var rich = result.Slides[0].Objects[3].RichText!.Paragraphs[0].Runs;
            Assert.Equal("#315FAD", rich[0].Style?.Color);
            Assert.Equal("Liberation Serif", rich[0].Style?.LatinFont);
            Assert.Equal("#AD673F", rich[1].Style?.Color);
            Assert.Equal("#315FAD", Assert.Single(result.Slides[0].InheritedArtwork).Fill);
            Assert.Empty(result.Slides[1].InheritedArtwork);
            Assert.Equal("#824EBA", result.Slides[2].Objects[0].Color);
            Assert.Equal(80, result.Slides[2].Objects[0].Bounds.X);
        }
    }

    [Fact]
    public async Task MastersSharingALogicalThemeOwnSeparatePowerPointParts()
    {
        await using var seed = PowerPointSdk.Create();
        var design = BuildDesign(seed);
        var theme = design.Themes[0];
        design = design with
        {
            Themes = [theme],
            Masters = design.Masters.Select(master => master with { ThemeId = theme.Id }).ToImmutableArray()
        };
        var slides = design.Masters.Select(master => new Slide(Guid.NewGuid(), "#FFFFFF", [])
        {
            Design = new(design.Layouts.First(layout => layout.MasterId == master.Id).Id)
        }).ToImmutableArray();
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), slides) { Design = design });
        using var output = new MemoryStream();
        await session.SaveCopyAsync(output, Engine.DocumentFormat.Pptx);
        output.Position = 0;
        using (var native = Pptx.Open(output, false))
        {
            var parts = native.PresentationPart!.SlideMasterParts.Select(master => master.ThemePart!.Uri).ToArray();
            Assert.Equal(2, parts.Distinct().Count());
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native));
        }
        output.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(output, new WorksOpenOptions("shared-theme.pptx"));
        var restored = PowerPointSdk.GetDocument(reopened).Design!;
        Assert.Equal(theme.Id, Assert.Single(restored.Themes).Id);
        Assert.All(restored.Masters, master => Assert.Equal(theme.Id, master.ThemeId));
    }

    [Fact]
    public async Task ThemeChangesInvalidateTheCachedInheritedArtworkInFixedPageOutput()
    {
        await using var seed = PowerPointSdk.Create();
        var design = BuildDesign(seed);
        var slide = new Slide(Guid.NewGuid(), "#FFFFFF", []) { Design = new(design.Layouts[0].Id) };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]) { Design = design });
        var before = await ArtworkPixel(session);
        await ArtworkPixel(session);
        var stats = PowerPointSdk.GetPageRenderStatistics(session);
        Assert.True(stats.ReusedPages > 0);
        var color = design.Themes[0] with { Colors = design.Themes[0].Colors.SetItem("accent1", "#9D522E") };
        PowerPointSdk.SetDesign(session, design with { Themes = design.Themes.SetItem(0, color) });
        Assert.Equal(new SKColor(0x24, 0x76, 0x58), before);
        Assert.Equal(new SKColor(0x9d, 0x52, 0x2e), await ArtworkPixel(session));
        Assert.Equal(stats.RecordedPages + 1, PowerPointSdk.GetPageRenderStatistics(session).RecordedPages);

        static async Task<SKColor> ArtworkPixel(WorksSession session)
        {
            using var stream = new MemoryStream();
            await session.RenderPagePngAsync(stream, new PngPageOptions(Dpi: 72));
            stream.Position = 0;
            using var bitmap = SKBitmap.Decode(stream);
            return bitmap.GetPixel(80, 490);
        }
    }

    [Fact]
    public async Task ReassignLayoutPreservesLocalContentAndCreatesMissingPlaceholderIdentities()
    {
        await using var session = PowerPointSdk.Create();
        var design = PowerPointSdk.CreateDesign(session);
        var original = PowerPointSdk.GetDocument(session).Slides[0];
        PowerPointSdk.SetDesign(session, design, design.Layouts[0].Id);
        Assert.Empty(PowerPointSdk.GetDocument(session).Slides[0].Objects);
        PowerPointSdk.SetSlideLayout(session, original.Id, design.Layouts[1].Id);
        var applied = PowerPointSdk.GetDocument(session).Slides[0];
        Assert.Equal(2, applied.Objects.Length);
        Assert.True(applied.Objects[0].Bounds.Width > 700);
        var edited = applied with { Objects = applied.Objects.SetItem(0, applied.Objects[0] with { Text = "A local headline" }) };
        var snapshot = session.GetSnapshot();
        session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "design-test", [new SetSlides([edited])]));
        PowerPointSdk.SetSlideLayout(session, original.Id, design.Layouts[0].Id);
        var blank = PowerPointSdk.GetDocument(session).Slides[0];
        Assert.Equal("A local headline", blank.Objects[0].Text);
        Assert.Null(blank.Objects[0].Design?.PlaceholderIndex);
        PowerPointSdk.SetSlideLayout(session, original.Id, design.Layouts[1].Id);
        var reapplied = PowerPointSdk.GetDocument(session).Slides[0];
        Assert.Equal(reapplied.Objects.Length, reapplied.Objects.Select(shape => shape.Id).Distinct().Count());
        Assert.Equal("A local headline", reapplied.Objects[0].Text);
        Assert.Equal(design.Layouts[1].Id, reapplied.Design?.LayoutId);
        var revision = session.GetSnapshot().Revision;
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetSlideLayout(session, original.Id, Guid.NewGuid()));
        Assert.Equal(revision, session.GetSnapshot().Revision);
    }

    private static PresentationDesign BuildDesign(WorksSession seed)
    {
        var created = PowerPointSdk.CreateDesign(seed);
        var first = created.Themes[0];
        var second = first with { Id = Guid.NewGuid(), Name = "Orchid", Colors = first.Colors.SetItem("accent1", "#824EBA") };
        var master = created.Masters[0];
        var firstTitle = master.Placeholders[0];
        var title = firstTitle with
        {
            Formatting = firstTitle.Formatting with { Bounds = new(80, 40, 640, 82), PointSize = 34, TextColor = new SlidePaint("accent1", true) }
        };
        var bar = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(35, 480, 250, 24), Fill: "#FFFFFF")
        { Design = new(Fill: new SlidePaint("accent1", true)), IsDecorative = true };
        master = master with { Name = "Forest", Placeholders = [title], Background = new("bg1", true), Artwork = [bar] };
        var other = master with { Id = Guid.NewGuid(), Name = "Orchid Master", ThemeId = second.Id, Background = new("#ECE7FE") };
        var firstLayout = new SlideLayoutDesign(Guid.NewGuid(), "Inherited", master.Id, [new(0, "title", new())], Type: "titleOnly");
        var secondLayout = new SlideLayoutDesign(Guid.NewGuid(), "Inset", master.Id, [new(0, "title", new(new(125, 75, 640, 100)))], Type: "titleOnly");
        var thirdLayout = firstLayout with { Id = Guid.NewGuid(), Name = "Orchid Layout", MasterId = other.Id };
        return new([first, second], [master, other], [firstLayout, secondLayout, thirdLayout]);
    }

    private static async Task<MemoryStream> WriteFixtureAsync(PresentationDesign design)
    {
        var slides = design.Layouts.Select((layout, i) => new Slide(Guid.NewGuid(), null,
        [
            new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(0, 0, 1, 1), $"Native title {i + 1}")
            { Design = new(0, "title", SlideInheritedFormatting.All) },
            new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(80, 170, 205, 64), Fill: "#DDCCBB"),
            new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(330, 170, 200, 64), Fill: "#FFFFFF")
            { Design = new(Fill: new SlidePaint("accent1", true)) },
            new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(80, 292, 420, 70)).WithRichText(new SlideRichText(
            [
                new SlideRichParagraph(
                [
                    new SlideTextRun("Theme", new SlideRunStyle { Theme = new(new SlidePaint("accent1", true), "+mj-lt") }),
                    new SlideTextRun(" and local", new SlideRunStyle(Color: "#AD673F"))
                ])
            ]))
        ], Notes: i == 0 ? "Speaker notes" : "") { Design = new(layout.Id, ShowMasterArtwork: i != 1) }).ToImmutableArray();
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), slides) { Design = design });
        var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, Engine.DocumentFormat.Pptx);
        stream.Position = 0;
        return stream;
    }

    private static XElement ReadPart(ZipArchive zip, string name)
    {
        using var part = zip.GetEntry(name)!.Open();
        return XElement.Load(part);
    }
}
