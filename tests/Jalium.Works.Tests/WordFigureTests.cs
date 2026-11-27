using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using DocumentFormat.OpenXml.Wordprocessing;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordFigureTests
{
    [Fact]
    public async Task OlderNativeDocumentWithoutFigureMemberLoadsWithEmptyFigures()
    {
        const string marker = "JALIUM-WORKS\n";
        await using var session = WordSdk.Create();
        using var current = new MemoryStream();
        await session.SaveCopyAsync(current, WorksFormat.Works);
        var model = JsonNode.Parse(current.ToArray().AsSpan(marker.Length))!.AsObject();
        Assert.True(model["model"]!.AsObject().Remove("figures"));
        using var previous = new MemoryStream(Encoding.UTF8.GetBytes(marker + model.ToJsonString()));
        await using var reopened = await WordSdk.OpenAsync(previous, new WorksOpenOptions("older.jwork"));
        Assert.Empty(WordSdk.GetFigures(reopened));
    }

    [Fact]
    public async Task WritesNativeDocxGroupsAndIndependentTextAndPreservesStableIdentities()
    {
        var paragraph = TextParagraph.Create("Body text stays independent.");
        var group = CreateGroup(paragraph.Id);
        var document = new TextDocument(Guid.NewGuid(), [paragraph], TestPage) { Figures = [group] };
        await using var session = WordSdk.FromDocument(document);
        foreach (var format in new[] { WorksFormat.Docx, WorksFormat.Works })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format);
            if (format == WorksFormat.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
                var errors = new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package).Select(item => item.Description).ToArray();
                Assert.Empty(errors);
                var anchor = Assert.Single(package.MainDocumentPart!.Document!.Descendants<Drawing>()).GetFirstChild<DocumentFormat.OpenXml.Drawing.Wordprocessing.Anchor>();
                Assert.NotNull(anchor);
                Assert.Contains("wordprocessingGroup", anchor.OuterXml, StringComparison.Ordinal);
                Assert.Contains("straight label", anchor.OuterXml, StringComparison.Ordinal);
            }
            stream.Position = 0;
            await using var loaded = await WordSdk.OpenAsync(stream, new WorksOpenOptions("figures" + DocumentStore.Extension(format)));
            Assert.DoesNotContain(loaded.Compatibility, notice => notice.Code is "DOC-FIGURE" or "DOC-PICTURE" or "DOC-RUN");
            var reopened = WordSdk.GetDocument(loaded);
            Assert.Equal(paragraph.Text, Assert.Single(reopened.Paragraphs).Text);
            var figure = Assert.Single(reopened.Figures);
            Assert.Equal(paragraph.Id, figure.AnchorParagraphId);
            Assert.Equal(group.Anchor, figure.Anchor);
            Assert.Equal(group.Root.Frame, figure.Root.Frame);
            Assert.Equal(group.Root.ChildSpace, figure.Root.ChildSpace);
            Assert.Equal(group.Root.Rotation, figure.Root.Rotation);
            Assert.Equal(group.Root.Children.Select(item => item.Id), figure.Root.Children.Select(item => item.Id));
            Assert.Equal("straight label", figure.Root.Children[1].Children[1].Text);
            Assert.Equal(TextFigureKind.WordArt, figure.Root.Children[1].Children[1].Kind);
        }

        using var plain = new MemoryStream();
        var export = await session.SaveCopyAsync(plain, WorksFormat.Text, allowLoss: true);
        Assert.Contains(export.Preview.Notices, item => item.Code == "EXPORT-TEXT");
    }

    [Fact]
    public async Task PaintAndHitTestShareRotatedNestedGeometryAndPageClipping()
    {
        var paragraph = TextParagraph.Create("Group test");
        using var face = SKTypeface.FromFamilyName("Segoe UI");
        using var font = new SKFont(face, 7);
        double labelWidth = Math.Max(55, 16 + font.MeasureText("straight label"));
        var group = CreateGroup(paragraph.Id, labelWidth);
        var edge = new TextFigure(paragraph.Id, Anchor(280, 166),
            new(Guid.NewGuid(), TextFigureKind.Rectangle, new(0, 0, 40, 30), Fill: "#E35038"));
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [paragraph], TestPage) { Figures = [group, edge] });
        var layout = await WordSdk.LayoutFiguresAsync(session);
        Assert.Equal(1, layout.PageCount);
        var location = layout.Placements.Single(item => item.Figure.Root.Id == group.Root.Id);
        var ellipse = TextFigureGeometry.Flatten(group.Root, location.X, location.Y).First();
        var center = Vector2.Transform(new((float)ellipse.Node.Frame.Width / 2, (float)ellipse.Node.Frame.Height / 2), ellipse.Transform);
        Assert.Equal(new WordFigureHit(group.Root.Id, ellipse.Node.Id), layout.HitTest(1, center.X, center.Y));
        Assert.Equal(new WordFigureHit(edge.Root.Id, edge.Root.Id), layout.HitTest(1, 293, 174));
        Assert.Null(layout.HitTest(1, 312, 174));

        using var png = new MemoryStream();
        var receipt = await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 72));
        Assert.Equal(300, receipt.PixelWidth);
        using var pixels = SKBitmap.Decode(png.ToArray());
        Assert.Equal(SKColor.Parse("#39875C"), pixels.GetPixel((int)center.X, (int)center.Y));
        Assert.Equal(SKColor.Parse("#E35038"), pixels.GetPixel(293, 174));
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Figure layout");
        Assert.Contains("straight label", await DocumentOutput.ReadPdfTextAsync(ImmutableArray.Create(pdf.Bytes), 1));
    }

    [Fact]
    public async Task VerticalFigureCaptionKeepsItsLogicalSpacesOnAnUnrotatedPage()
    {
        var paragraph = TextParagraph.Create("Figure A");
        var caption = new TextFigure(paragraph.Id, Anchor(80, 95),
            new(Guid.NewGuid(), TextFigureKind.WordArt, new(0, 0, 110, 28), "Vertical label",
                Rotation: 90, Text: "Wide W 1972", TextSize: 12));
        var document = new TextDocument(Guid.NewGuid(), [paragraph], TestPage) { Figures = [caption] };
        var pdf = await DocumentOutput.RenderPdfAsync(new(0, document), "Vertical caption");
        Assert.Contains("Wide W 1972", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1));
    }

    [Fact]
    public void GroupResizeAlignUngroupAndReanchorUseUndoableCommands()
    {
        var paragraph = TextParagraph.Create("First");
        var next = TextParagraph.Create("Second");
        var a = new TextFigure(paragraph.Id, Anchor(35, 50), new(Guid.NewGuid(), TextFigureKind.Rectangle, new(0, 0, 35, 20), "A", Rotation: 15, Fill: "#445566"));
        var b = new TextFigure(paragraph.Id, Anchor(90, 65), new(Guid.NewGuid(), TextFigureKind.Ellipse, new(0, 0, 30, 16), "B", Fill: "#558877"));
        var document = new TextDocument(Guid.NewGuid(), [paragraph, next], TestPage) { Figures = [a, b] };
        var session = DocumentSession.FromDocument(document);
        var id = Guid.NewGuid();
        Assert.True(session.Execute(new AlignTextFigures([a.Root.Id, b.Root.Id], TextFigureAlignment.Top)).Changed);
        var aligned = (TextDocument)session.Snapshot.Document;
        Assert.Equal(TextFigureGeometry.Bounds(a.Root, a.Anchor.X, a.Anchor.Y).Y,
            TextFigureGeometry.Bounds(b.Root, aligned.Figures[1].Anchor.X, aligned.Figures[1].Anchor.Y).Y, precision: 4);
        Assert.True(session.Execute(new GroupTextFigures(id, [b.Root.Id, a.Root.Id], "Pair")).Changed);
        var group = Assert.Single(((TextDocument)session.Snapshot.Document).Figures);
        var enlarged = group with { Root = group.Root with { Rotation = 30, Frame = group.Root.Frame with
            { Width = group.Root.Frame.Width * 1.3, Height = group.Root.Frame.Height * 1.3 } } };
        session.Execute(new SetTextFigure(enlarged));
        var expected = TextFigureGeometry.Flatten(enlarged.Root, enlarged.Anchor.X, enlarged.Anchor.Y).ToArray();
        Assert.True(session.Execute(new UngroupTextFigure(id)).Changed);
        var separated = ((TextDocument)session.Snapshot.Document).Figures;
        foreach (var wanted in expected)
        {
            var actual = separated.Single(item => item.Root.Id == wanted.Node.Id);
            var shape = Assert.Single(TextFigureGeometry.Flatten(actual.Root, actual.Anchor.X, actual.Anchor.Y));
            var expectedCenter = Vector2.Transform(new((float)wanted.Node.Frame.Width / 2, (float)wanted.Node.Frame.Height / 2), wanted.Transform);
            var actualCenter = Vector2.Transform(new((float)actual.Root.Frame.Width / 2, (float)actual.Root.Frame.Height / 2), shape.Transform);
            Assert.InRange(Vector2.Distance(expectedCenter, actualCenter), 0, .01);
        }
        Assert.True(session.Undo());
        Assert.Equal(enlarged, Assert.Single(((TextDocument)session.Snapshot.Document).Figures));
        session.Execute(new ReplaceParagraphs([next]));
        Assert.Equal(next.Id, Assert.Single(((TextDocument)session.Snapshot.Document).Figures).AnchorParagraphId);
        Assert.True(session.Undo());
        Assert.Equal(paragraph.Id, Assert.Single(((TextDocument)session.Snapshot.Document).Figures).AnchorParagraphId);
    }

    private static readonly PageSetup TestPage = new(300, 230, 24, 24, 24, 24);

    private static TextPictureAnchor Anchor(double x, double y) =>
        new(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page, x, y, Wrap: TextPictureWrap.InFrontOfText);

    private static TextFigure CreateGroup(Guid paragraph, double labelWidth = 55)
    {
        var ellipse = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Ellipse, new(25, 24, 26, 21), "Leaf", Rotation: 14, Fill: "#39875C");
        var connector = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Connector, new(4, 2, 22, 0), "Line", FlipX: true, Stroke: "#661D1D", StrokeWidth: 1.5);
        var wordArt = new TextFigureNode(Guid.NewGuid(), TextFigureKind.WordArt, new(5, 9, labelWidth, 18), "Label", Text: "straight label", TextSize: 7);
        var nested = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Group, new(55, 24, 67, 35), "Subgroup", Rotation: -12)
        { ChildSpace = new(0, 0, 64, 35), Children = [connector, wordArt] };
        var root = new TextFigureNode(Guid.NewGuid(), TextFigureKind.Group, new(0, 0, 170, 93), "Geometry", Rotation: 18)
        { ChildSpace = new(18, 12, 106, 57), Children = [ellipse, nested] };
        return new(paragraph, Anchor(76, 70), root);
    }
}
