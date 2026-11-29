using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Pptx = DocumentFormat.OpenXml.Packaging.PresentationDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PresentationPageSizeTests
{
    [Fact]
    public async Task FitKeepsMasterInheritanceAndScalesTextTablesAndAnchorsInOneUndoableEdit()
    {
        await using var seed = PowerPointSdk.Create();
        var design = PowerPointSdk.CreateDesign(seed);
        var master = design.Masters[0];
        var title = master.Placeholders[0] with { Formatting = new(new(80, 72, 480, 96), PointSize: 40) };
        var artwork = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(0, 480, 960, 60), Fill: "#236856");
        master = master with { Placeholders = master.Placeholders.SetItem(0, title), Artwork = [artwork] };
        var layout = design.Layouts[1];
        var rich = new SlideRichText([new([new SlideTextRun("Heading", new(PointSize: 32))], LeftIndent: 12,
            FirstLineIndent: -4, SpaceAfter: 8, LineSpacingPoints: 40)]);
        const SlideInheritedFormatting inheritedFields = SlideInheritedFormatting.Bounds | SlideInheritedFormatting.PointSize;
        var inherited = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(80, 72, 480, 96))
        {
            Design = new(0, "title", inheritedFields),
            TextBox = new(12, 8, 12, 8, Columns: 2, ColumnGap: 20)
        }.WithRichText(rich);
        var local = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(120, 120, 360, 80), Text: "Second title")
        {
            Design = new(0, "title", SlideInheritedFormatting.PointSize), Rotation = 18
        };
        var table = SlideTable.Create(2, 2, 320, 100).WithCell(0, 0, new("Totals", PointSize: 16,
            Borders: SlideTableBorders.Uniform("#243752", 2), Margins: new(8, 4, 8, 4))).Merge(new(0, 0, 0, 1));
        var grid = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(140, 216, 320, 100)) { Table = table };
        var animation = new SlideAnimation(Guid.NewGuid(), inherited.Id, SlideAnimationKind.Appear, SlideAnimationTrigger.OnClick, DurationMilliseconds: 1);
        var slide = new Slide(Guid.NewGuid(), null, [inherited, grid], Notes: "Speaker notes")
        {
            Design = new(layout.Id), Animations = [animation], ReadingOrder = [inherited.Id, grid.Id]
        };
        var hidden = new Slide(Guid.NewGuid(), null, [local], Hidden: true) { Design = new(layout.Id) };
        var thread = new SlideCommentThread(Guid.NewGuid(), new(slide.Id, inherited.Id, new(80, 72)), [new(Guid.NewGuid(), "Editor", "Check title")]);
        var guide = new SlideGuide(Guid.NewGuid(), SlideGuideOrientation.Horizontal, 72);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide, hidden])
        {
            Design = design with { Masters = [master] },
            ViewSettings = new SlideViewSettings(GridWidth: 10) { Guides = [guide] },
            CommentThreads = [thread], Sections = [new(Guid.NewGuid(), "Summary", [slide.Id, hidden.Id])]
        });
        var before = PowerPointSdk.GetDocument(session);
        Assert.Equal(new PresentationPageSize(960, 540), PowerPointSdk.GetPageSize(session));
        Assert.True(PowerPointSdk.SetPageSize(session, 720, 540, expectedRevision: 0).Changed);

        var resized = PowerPointSdk.GetDocument(session);
        var updated = resized.Slides[0];
        var text = updated.Objects[0];
        Assert.Equal(new PresentationPageSize(720, 540), PowerPointSdk.GetPageSize(session));
        Assert.Equal(inherited.Id, text.Id);
        Assert.Equal(inheritedFields, text.Design!.Inherited);
        Assert.Equal(new LogicalBounds(60, 121.5, 360, 72), text.Bounds);
        Assert.Equal(text.Bounds, resized.Design!.Masters[0].Placeholders[0].Formatting.Bounds);
        Assert.Equal(30, text.PointSize);
        Assert.Equal(9, text.TextBox!.LeftInset);
        Assert.Equal(15, text.TextBox.ColumnGap);
        var paragraph = Assert.Single(text.RichText!.Paragraphs);
        Assert.Equal(24, Assert.Single(paragraph.Runs).Style!.PointSize);
        Assert.Equal((9d, -3d, 6d, 30d), (paragraph.LeftIndent, paragraph.FirstLineIndent, paragraph.SpaceAfter, paragraph.LineSpacingPoints!.Value));
        Assert.Equal(new LogicalBounds(0, 427.5, 720, 45), Assert.Single(updated.InheritedArtwork).Bounds);
        Assert.Equal(artwork.Id, updated.InheritedArtwork[0].Id);
        var resizedLocal = Assert.Single(resized.Slides[1].Objects);
        Assert.Equal(new LogicalBounds(90, 157.5, 270, 60), resizedLocal.Bounds);
        Assert.Equal(SlideInheritedFormatting.PointSize, resizedLocal.Design!.Inherited);
        Assert.Equal(18, resizedLocal.Rotation);
        Assert.True(resized.Slides[1].Hidden);
        var resizedTable = updated.Objects[1].Table!;
        Assert.Equal(new LogicalBounds(105, 229.5, 240, 75), updated.Objects[1].Bounds);
        Assert.Equal(240, resizedTable.Width);
        Assert.Equal(75, resizedTable.Height);
        Assert.Equal(table.Merges, resizedTable.Merges);
        Assert.Equal(12, resizedTable.Rows[0].Cells[0].PointSize);
        Assert.Equal(1.5, resizedTable.Rows[0].Cells[0].Borders!.Left!.Width);
        Assert.Equal(new SlideTableMargins(6, 3, 6, 3), resizedTable.Rows[0].Cells[0].Margins);
        Assert.Equal(slide.Notes, updated.Notes);
        Assert.Equal(animation, Assert.Single(updated.Animations));
        Assert.Equal(slide.ReadingOrder, updated.ReadingOrder);
        Assert.Equal(before.Sections, resized.Sections);
        Assert.Equal(10, resized.ViewSettings!.GridWidth);
        Assert.Equal(guide with { Position = 121.5 }, Assert.Single(resized.ViewSettings.Guides));
        Assert.Equal(thread with { Anchor = thread.Anchor with { OriginalPosition = new(60, 121.5) } }, Assert.Single(resized.CommentThreads));
        Assert.False(PowerPointSdk.SetPageSize(session, 720, 540).Changed);
        Assert.True(session.Undo());
        Assert.Same(before, PowerPointSdk.GetDocument(session));
        Assert.True(session.Redo());
        Assert.Same(resized, PowerPointSdk.GetDocument(session));
    }

    [Fact]
    public async Task CanvasOnlyRetainsEffectiveGeometryForAnUndeclaredPlaceholderAcrossNativeSave()
    {
        await using var seed = PowerPointSdk.Create();
        var design = PowerPointSdk.CreateDesign(seed);
        var layout = design.Layouts[0] with { Placeholders = [new(7, "pic", new())] };
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(10, 10, 40, 40), Text: "Caption")
        {
            Design = new(7, "pic", SlideInheritedFormatting.Bounds | SlideInheritedFormatting.PointSize)
        };
        var slide = new Slide(Guid.NewGuid(), null, [shape]) { Design = new(layout.Id) };
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide])
        {
            Design = design with { Layouts = [layout] }
        });
        var original = PowerPointSdk.GetDocument(session).Slides[0].Objects[0];
        Assert.Equal(new LogicalBounds(40, 25, 880, 55), original.Bounds);
        Assert.True(PowerPointSdk.SetPageSize(session, 540, 720, PresentationResizeMode.CanvasOnly).Changed);
        var saved = PowerPointSdk.GetDocument(session).Slides[0].Objects[0];
        Assert.Equal(original.Bounds, saved.Bounds);
        Assert.Equal(original.PointSize, saved.PointSize);
        Assert.Equal(SlideInheritedFormatting.PointSize, saved.Design!.Inherited);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, WorksFormat.Pptx);
        stream.Position = 0;
        await using var opened = await PowerPointSdk.OpenAsync(stream, new("portrait.pptx"));
        Assert.Equal(new PresentationPageSize(540, 720), PowerPointSdk.GetPageSize(opened));
        Assert.Equal(original.Bounds, PowerPointSdk.GetDocument(opened).Slides[0].Objects[0].Bounds);
    }

    [Theory]
    [InlineData(720d, 540d, "screen4x3", 9_144_000L, 6_858_000L)]
    [InlineData(960d, 540d, "screen16x9", 12_192_000L, 6_858_000L)]
    [InlineData(540.25d, 719.5d, "custom", 6_861_175L, 9_137_650L)]
    public async Task FillStoresExactPageSizeInPptxAndJworkWithEditableObjects(double width, double height, string kind, long cx, long cy)
    {
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(24, 40, 240, 120), Fill: "#22775D");
        var slide = new Slide(Guid.NewGuid(), "#FFFBF4", [item]);
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide], 720, 405));
        Assert.True(PowerPointSdk.SetPageSize(session, width, height, PresentationResizeMode.Fill).Changed);
        var expected = PowerPointSdk.GetDocument(session).Slides[0].Objects[0].Bounds;
        double scale = Math.Max(width / 720, height / 405);
        Assert.Equal(240 * scale, expected.Width, precision: 8);
        Assert.Equal(24 * scale + (width - 720 * scale) / 2, expected.X, precision: 8);
        foreach (var format in new[] { WorksFormat.Pptx, WorksFormat.Works })
        {
            using var file = new MemoryStream();
            await session.SaveCopyAsync(file, format);
            file.Position = 0;
            if (format == WorksFormat.Pptx)
            {
                using (var native = Pptx.Open(file, false))
                    Assert.Empty(new OpenXmlValidator(FileFormatVersions.Office2019).Validate(native).Select(error => error.Description));
                file.Position = 0;
                using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
                using var main = zip.GetEntry("ppt/presentation.xml")!.Open();
                var xml = XDocument.Load(main);
                var size = xml.Root!.Element(xml.Root.Name.Namespace + "sldSz")!;
                Assert.Equal(cx, (long)size.Attribute("cx")!);
                Assert.Equal(cy, (long)size.Attribute("cy")!);
                Assert.Equal(kind, (string?)size.Attribute("type"));
            }
            file.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(file, new("page" + DocumentStore.Extension(format)));
            Assert.Equal(new PresentationPageSize(width, height), PowerPointSdk.GetPageSize(reopened));
            var restored = Assert.Single(PowerPointSdk.GetDocument(reopened).Slides[0].Objects);
            Assert.Equal(item.Kind, restored.Kind);
            Assert.Equal(expected.X, restored.Bounds.X, precision: 4);
            Assert.Equal(expected.Y, restored.Bounds.Y, precision: 4);
            Assert.Equal(expected.Width, restored.Bounds.Width, precision: 4);
        }
    }

    [Fact]
    public async Task CanvasSizeInvalidatesCachedRenderingAndUpdatesPngAndPdfPages()
    {
        var item = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(30, 40, 580, 240), Fill: "#375D8D");
        await using var session = PowerPointSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [new(Guid.NewGuid(), null, [item])]));
        using var first = new MemoryStream();
        var original = await session.RenderPagePngAsync(first, new(Dpi: 72));
        var statistics = PowerPointSdk.GetPageRenderStatistics(session);
        Assert.Equal((960, 540), (original.PixelWidth, original.PixelHeight));
        PowerPointSdk.SetPageSize(session, 540, 720, PresentationResizeMode.CanvasOnly);
        Assert.Equal(item.Bounds, PowerPointSdk.GetDocument(session).Slides[0].Objects[0].Bounds);
        using var png = new MemoryStream();
        var resized = await session.RenderPagePngAsync(png, new(Dpi: 72));
        Assert.Equal((540, 720), (resized.PixelWidth, resized.PixelHeight));
        Assert.Equal(statistics.RecordedPages + 1, PowerPointSdk.GetPageRenderStatistics(session).RecordedPages);
        using var pdf = new MemoryStream();
        var output = await session.ExportAsync(pdf, "Portrait");
        Assert.Equal(1, output.PageCount);
        Assert.Matches(@"/MediaBox\s*\[\s*0\s+0\s+540\s+720\s*\]", Encoding.Latin1.GetString(output.Bytes));
    }

    [Fact]
    public async Task InvalidAndStaleResizesCannotChangeContentAndRemoteCommandsRoundTrip()
    {
        await using var session = PowerPointSdk.Create();
        var original = PowerPointSdk.GetDocument(session);
        foreach (double width in new[] { 0, 71.99, 4_032.01, double.NaN, double.PositiveInfinity })
            Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetPageSize(session, width, 540));
        Assert.Throws<WorksSdkException>(() => PowerPointSdk.SetPageSize(session, 720, 540, (PresentationResizeMode)54));
        Assert.Same(original, PowerPointSdk.GetDocument(session));
        Assert.Equal(0, session.GetSnapshot().Revision);
        var edit = new SetPresentationPageSize(72, 4_032, PresentationResizeMode.CanvasOnly);
        var request = new RemoteApplyRequest(0, Guid.NewGuid(), [edit]);
        var encoded = JsonSerializer.Serialize(request, WorksProtocolJson.Default.RemoteApplyRequest);
        var decoded = JsonSerializer.Deserialize(encoded, WorksProtocolJson.Default.RemoteApplyRequest)!;
        Assert.Equal(edit, Assert.IsType<SetPresentationPageSize>(Assert.Single(decoded.Edits)));
        var apply = new ApplyRequest(session.DocumentId, decoded.BaseRevision, decoded.IdempotencyKey, "test", decoded.Edits);
        var result = session.ApplyCommands(apply);
        Assert.Equal(result, session.ApplyCommands(apply));
        Assert.Equal(new PresentationPageSize(72, 4_032), PowerPointSdk.GetPageSize(session));
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            PowerPointSdk.SetPageSize(session, 720, 540, expectedRevision: 0)).Diagnostic.Code);
        Assert.Equal(result.Revision, session.GetSnapshot().Revision);
    }
}
