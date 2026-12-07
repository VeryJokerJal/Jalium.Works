using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationCharacterInheritanceTests
{
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";

    [Theory]
    [InlineData(WorksFormat.Pptx)]
    [InlineData(WorksFormat.Works)]
    public async Task NativeCharacterDefaultsAndLocalResetsRoundTrip(WorksFormat format)
    {
        using var fixture = await NativeFixture();
        await using var session = await PowerPointSdk.OpenAsync(fixture, new("characters.pptx"));
        var before = PowerPointSdk.GetDocument(session);
        Check(before, 31, "#247658");
        var master = Assert.Single(before.Design!.Masters);
        var theme = Assert.Single(before.Design.Themes);
        var styles = master.BodyStyle!.Paragraphs!;
        var design = before.Design with
        {
            Masters = [master with
            {
                BodyStyle = master.BodyStyle with
                {
                    Paragraphs = styles.SetItem(1, styles[1] with { Characters = styles[1].Characters! with { PointSize = 43 } })
                }
            }],
            Themes = [theme with { Colors = theme.Colors.SetItem("accent1", "#315FAD") }]
        };

        Assert.True(PowerPointSdk.SetDesign(session, design).Changed);
        Check(PowerPointSdk.GetDocument(session), 43, "#315FAD");
        Assert.True(session.Undo());
        Assert.Same(before, PowerPointSdk.GetDocument(session));
        Assert.True(session.Redo());

        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, format);
        saved.Position = 0;
        if (format == WorksFormat.Pptx)
        {
            CheckXml(saved);
            saved.Position = 0;
        }
        await using var reopened = await PowerPointSdk.OpenAsync(saved, new("characters" + DocumentStore.Extension(format)));
        Check(PowerPointSdk.GetDocument(reopened), 43, "#315FAD");
    }

    [Fact]
    public async Task EditingAnInheritedRunLeavesTheOtherCharacterFieldsLive()
    {
        using var fixture = await NativeFixture();
        await using var session = await PowerPointSdk.OpenAsync(fixture, new("style-edit.pptx"));
        var document = PowerPointSdk.GetDocument(session);
        var page = document.Slides[0];
        var item = Assert.Single(page.Objects);
        var rich = item.RichText!;
        var original = rich.Paragraphs[1];
        var first = original.Runs[0];
        var edited = original.EditText(first.Text + "!" + original.Runs[1].Text)
            .Format(0, 1, style => style with { Underline = true });
        Assert.Equal(new(Underline: true), edited.Runs[0].LocalFormatting);
        Assert.Null(edited.Runs[0].LocalFormatting!.PointSize);
        Assert.Equal(new(PointSize: 19, Bold: false), edited.Runs[^1].LocalFormatting);

        edited = edited.InheritCharacters(0, 1);
        Assert.Equal(new SlideCharacterFormatting(), edited.Runs[0].LocalFormatting);
        Apply(session, new SetSlides(document.Slides.SetItem(0, page with
        {
            Objects = [item.WithRichText(new(rich.Paragraphs.SetItem(1, edited)))]
        })));
        var changed = PowerPointSdk.GetDocument(session);
        var chars = changed.Slides[0].Objects[0].RichText!.Paragraphs[1].Runs;
        Assert.All(chars[..^1], run =>
        {
            Assert.Equal(31, run.Style?.PointSize);
            Assert.False(run.Style!.Underline);
        });
        Apply(session, new SetPresentationPageSize(changed.Width * 2, changed.Height * 2));
        var scaled = PowerPointSdk.GetDocument(session).Slides[0].Objects[0].RichText!;
        Assert.Equal(62, scaled.Paragraphs[1].Runs[0].Style?.PointSize);
        Assert.Equal(38, scaled.Paragraphs[1].Runs[^1].LocalFormatting?.PointSize);
        Assert.Equal(52, scaled.Paragraphs[3].Placeholder?.EndCharacters?.PointSize);
    }

    private static void Check(PresentationDocument document, double levelTwoSize, string themeColor)
    {
        Assert.Equal(18, document.Design!.DefaultParagraphs![-1].Characters!.PointSize);
        Assert.Equal(levelTwoSize, document.Design.Masters[0].BodyStyle!.Paragraphs![1].Characters!.PointSize);

        var first = Assert.Single(document.Slides[0].Objects).RichText!.Paragraphs;
        var second = Assert.Single(document.Slides[1].Objects).RichText!.Paragraphs;
        var levelOne = Assert.Single(first[0].Runs);
        Assert.Equal(24, levelOne.Style?.PointSize);
        Assert.Equal("#114466", levelOne.Style?.Color);

        var inherited = first[1].Runs[0];
        Assert.Equal(new SlideCharacterFormatting(), inherited.LocalFormatting);
        Assert.Equal((levelTwoSize, themeColor, true, false, false, "Arial", "SimSun"),
            (inherited.Style!.PointSize, inherited.Style.Color, inherited.Style.Bold,
                inherited.Style.Italic, inherited.Style.Underline, inherited.Style.LatinFont, inherited.Style.EastAsianFont));
        var local = first[1].Runs[1];
        Assert.Equal(new(PointSize: 19, Bold: false), local.LocalFormatting);
        Assert.Equal(19, local.Style?.PointSize);
        Assert.False(local.Style?.Bold);
        Assert.Equal(themeColor, local.Style?.Color);
        Assert.True(second[1].Runs[0].Style?.Italic);
        Assert.Equal(21, second[1].Runs[0].Style?.PointSize);
        Assert.Equal(18, first[2].Runs[0].Style?.PointSize);
        Assert.Equal("#AD673F", first[2].Runs[0].Style?.Color);
        Assert.Equal(26, first[3].EmptyLineStyle?.PointSize);
        Assert.False(first[3].Placeholder!.EndCharacters?.Underline);
    }

    private static async Task<MemoryStream> NativeFixture()
    {
        await using var seed = PowerPointSdk.Create();
        var catalog = PowerPointSdk.CreateDesign(seed);
        var layout = catalog.Layouts[1] with { Placeholders = ClearPrompts(catalog.Layouts[1].Placeholders) };
        var master = catalog.Masters[0] with { Placeholders = ClearPrompts(catalog.Masters[0].Placeholders) };
        var theme = catalog.Themes[0] with { MinorLatinFont = "Arial" };
        var design = catalog with { Themes = [theme], Masters = [master], Layouts = [layout] };
        Slide Page() => new(Guid.NewGuid(), null, [new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(60, 140, 780, 360), "Placeholder")
        {
            Design = new(1, "obj", SlideInheritedFormatting.All)
            {
                TextBody = new(LeftInset: 14, TopInset: 12)
            }
        }]) { Design = new(layout.Id) };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [Page(), Page()]) { Design = design });
        var output = new MemoryStream();
        await session.SaveCopyAsync(output, WorksFormat.Pptx);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Update, true))
        {
            Edit(zip, "ppt/presentation.xml", main => main.Add(
                new XElement(P + "defaultTextStyle", new XElement(A + "defPPr",
                    new XElement(A + "defRPr", new XAttribute("sz", 1800), new XAttribute("u", "sng"), Paint("schemeClr", "accent2"))))));
            Edit(zip, "ppt/slideMasters/slideMaster1.xml", main =>
            {
                var style = main.Descendants(P + "bodyStyle").Single();
                style.ReplaceNodes(
                    new XElement(A + "lvl1pPr", new XElement(A + "defRPr", new XAttribute("sz", 2400), Paint("srgbClr", "114466"))),
                    new XElement(A + "lvl2pPr", new XElement(A + "defRPr", new XAttribute("sz", 3100),
                        new XAttribute("b", 1), new XAttribute("i", 1), Paint("schemeClr", "accent1"),
                        new XElement(A + "latin", new XAttribute("typeface", "+mn-lt")))));
            });
            Edit(zip, "ppt/slideLayouts/slideLayout1.xml", main =>
                main.Descendants(P + "sp").Single(shape => (string?)shape.Descendants(P + "ph").Single().Attribute("idx") == "1")
                    .Descendants(A + "lstStyle").Single().ReplaceNodes(new XElement(A + "lvl2pPr",
                        new XElement(A + "defRPr", new XAttribute("u", "none"), new XElement(A + "ea", new XAttribute("typeface", "SimSun"))))));
            for (int page = 1; page <= 2; page++)
            {
                bool localParagraphSize = page == 2;
                Edit(zip, $"ppt/slides/slide{page}.xml", main =>
                {
                    var body = main.Descendants(P + "txBody").Single();
                    body.Elements(A + "p").Remove();
                    if (!localParagraphSize)
                        body.Element(A + "lstStyle")!.Add(new XElement(A + "lvl2pPr", new XElement(A + "defRPr", new XAttribute("i", 0))));
                    body.Add(
                        new XElement(A + "p", Run("Overview")),
                        new XElement(A + "p", new XElement(A + "pPr", new XAttribute("lvl", 1), localParagraphSize
                            ? new XElement(A + "defRPr", new XAttribute("sz", 2100)) : null),
                            Run("Operating income"), Run(" local", new XAttribute("sz", 1900), new XAttribute("b", 0))),
                        new XElement(A + "p", new XElement(A + "pPr", new XAttribute("lvl", 2)), Run("Default level")),
                        new XElement(A + "p", new XElement(A + "pPr", new XAttribute("lvl", 2)),
                            new XElement(A + "endParaRPr", new XAttribute("sz", 2600), new XAttribute("u", "none"))));
                });
            }
        }
        output.Position = 0;
        return output;
    }

    private static ImmutableArray<SlidePlaceholderDefinition> ClearPrompts(ImmutableArray<SlidePlaceholderDefinition> placeholders)
        => placeholders.Select(item => item.Index == 1
            ? item with { Formatting = new(Bounds: item.Formatting.Bounds) } : item).ToImmutableArray();

    private static XElement Run(string text, params XAttribute[] properties) => new(A + "r",
        properties.Length == 0 ? null : new XElement(A + "rPr", properties), new XElement(A + "t", text));

    private static XElement Paint(string name, string value) => new(A + "solidFill", new XElement(A + name, new XAttribute("val", value)));

    private static void Edit(ZipArchive zip, string path, Action<XElement> change)
    {
        var entry = zip.GetEntry(path)!;
        XElement document;
        using (var input = entry.Open()) document = XElement.Load(input);
        change(document);
        entry.Delete();
        using var output = zip.CreateEntry(path).Open();
        document.Save(output);
    }

    private static void CheckXml(Stream stream)
    {
        using (var native = Pptx.Open(stream, false))
            Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2021).Validate(native).Select(error => error.Description));
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
        using var page = zip.GetEntry("ppt/slides/slide1.xml")!.Open();
        var body = XElement.Load(page).Descendants(P + "txBody").Single();
        var paragraphs = body.Elements(A + "p").ToArray();
        var runs = paragraphs[1].Elements(A + "r").ToArray();
        Assert.Null(runs[0].Element(A + "rPr"));
        Assert.Equal("1900", (string?)runs[1].Element(A + "rPr")?.Attribute("sz"));
        Assert.Equal("0", (string?)runs[1].Element(A + "rPr")?.Attribute("b"));
        Assert.Null(runs[1].Element(A + "rPr")?.Element(A + "solidFill"));
        Assert.Equal("none", (string?)paragraphs[3].Element(A + "endParaRPr")?.Attribute("u"));
        Assert.Equal("0", (string?)body.Element(A + "lstStyle")?.Element(A + "lvl2pPr")?.Element(A + "defRPr")?.Attribute("i"));
    }

    private static void Apply(WorksSession session, DocumentEdit edit)
    {
        var snapshot = session.GetSnapshot();
        Assert.True(session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "character-style-test", [edit])).Changed);
    }
}
