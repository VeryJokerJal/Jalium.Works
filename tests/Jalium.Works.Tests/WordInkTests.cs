using System.Collections.Immutable;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordInkTests
{
    private static readonly ImmutableArray<TextInkPoint> Samples =
        [new(30, 100, 0, -45, 22), new(78, 100, .5f, 6, -8, 17), new(130, 100, 1, 80, -90, 36)];

    [Theory]
    [InlineData(WorksFormat.Works)]
    [InlineData(WorksFormat.Docx)]
    public async Task ReopensSamplesTransformAndLinkedReviewWithVisibleDrawing(WorksFormat format)
    {
        await using var session = WordSdk.Create();
        Guid anchor = WordSdk.GetDocument(session).Paragraphs[0].Id;
        Guid id = WordSdk.AddInk(session, anchor, Samples, "#BE3551", 3.75);
        WordSdk.TransformInk(session, [id], 12, -4, 1.5, 35);
        Guid discussion = WordSdk.AnnotateInk(session, [id], "林岚", "这里还要补数据");
        Assert.Equal(discussion, WordSdk.AnnotateInk(session, [id], "闻川", "收到"));
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, format);
        if (format == WorksFormat.Docx)
        {
            using var package = WordprocessingDocument.Open(new MemoryStream(stream.ToArray()), false);
            var errors = new OpenXmlValidator(FileFormatVersions.Office2019).Validate(package)
                .Select(item => $"{item.Path?.XPath} {item.Description}");
            Assert.Empty(errors);
            string drawing = package.MainDocumentPart!.Document!.OuterXml;
            Assert.Contains("custGeom", drawing);
            Assert.Contains("lnTo", drawing);
            Assert.Contains("urn:jalium-works:word-ink:1", drawing);
        }
        stream.Position = 0;
        await using var loaded = await WordSdk.OpenAsync(stream, new WorksOpenOptions("ink" + DocumentStore.Extension(format)));
        Assert.DoesNotContain(loaded.Compatibility, notice => notice.Code == "DOC-FIGURE");
        var figure = Assert.Single(WordSdk.GetInk(loaded));
        Assert.Equal(id, figure.Root.Id);
        Assert.Equal(anchor, figure.AnchorParagraphId);
        Assert.Equal(TextFigureKind.Ink, figure.Root.Kind);
        Assert.Equal(35, figure.Root.Rotation);
        Assert.Equal(3.75, figure.Root.StrokeWidth);
        Assert.Equal("#BE3551", figure.Root.Stroke);
        Assert.Equal(Samples.ToArray(), figure.Root.Ink!.Points.ToArray());
        Assert.Equal(discussion, figure.Root.Ink.CommentThreadId);
        var thread = Assert.Single(WordSdk.GetCommentThreads(loaded));
        Assert.Equal(discussion, thread.Id);
        Assert.Equal(["这里还要补数据", "收到"], thread.Messages.Select(item => item.Body).ToArray());
        WordSdk.EraseInk(loaded, [id]);
        Assert.Empty(WordSdk.GetInk(loaded));
        Assert.Single(WordSdk.GetCommentThreads(loaded));
        Assert.True(loaded.Undo());
        Assert.Equal(id, Assert.Single(WordSdk.GetInk(loaded)).Root.Id);
    }

    [Fact]
    public async Task PressureMatchesRenderedPixelsAndInteractiveHitTestingAtDifferentZoomLevels()
    {
        var paragraph = TextParagraph.Create("Ink output");
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new(300, 230, 24, 24, 24, 24)));
        Guid line = WordSdk.AddInk(session, paragraph.Id, Samples, "#BE3551", 12);
        Guid dot = WordSdk.AddInk(session, paragraph.Id, [new(210, 112, .5f), new(210, 112, 1)], "#132A4A", 8);
        var preview = await WordSdk.OpenPagePreviewAsync(session);
        foreach (var zoom in new[] { .75, 1.5 })
        {
            var frame = await preview.RenderPageAsync(1, zoom);
            var layout = frame.TextLayout;
            Assert.Equal(paragraph.Id, layout.InkAnchorParagraphId);
            Assert.Equal(2, layout.Ink.Length);
            Assert.Equal(line, layout.HitTestInk(126, 107, 0));
            Assert.Null(layout.HitTestInk(32, 107, 0));
            Assert.Equal(line, layout.HitTestInk(32, 107, 6));
            Assert.Equal(dot, layout.HitTestInk(210, 112, 0));
            Assert.Null(layout.HitTestInk(double.NaN, 112));
            Assert.Null(layout.HitTestInk(222, 112, 2));
            Assert.Equal(0xBE3551, Color(126, 106));
            Assert.Equal(0xFFFFFF, Color(32, 106));
            Assert.Equal(0x132A4A, Color(210, 112));

            int Color(int x, int y)
            {
                int offset = 4 * ((int)(frame.PixelHeight * y / 230d) * frame.PixelWidth + (int)(frame.PixelWidth * x / 300d));
                var rgb = frame.RgbaPixels.Span.Slice(offset, 3);
                return (rgb[0] << 16) | (rgb[1] << 8) | rgb[2];
            }
        }
        var locations = await WordSdk.LayoutFiguresAsync(session);
        Assert.Equal(line, locations.HitTest(1, 126, 107)?.FigureId);
        Assert.Null(locations.HitTest(1, 32, 107));
        using var png = new MemoryStream();
        await session.RenderPagePngAsync(png, new PngPageOptions(1, 72));
        Assert.True(png.Length > 100);
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Ink");
        Assert.Contains("Ink output", await DocumentOutput.ReadPdfTextAsync([.. pdf.Bytes], 1));
    }

    [Fact]
    public async Task EditablePageAnchorIsNotBorrowedFromThePreviousPage()
    {
        var longParagraph = TextParagraph.Create(string.Concat(Enumerable.Repeat("Page continuation. ", 80)));
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [longParagraph], new(300, 170, 24, 24, 24, 24)));
        var preview = await WordSdk.OpenPagePreviewAsync(session);
        Assert.Equal(longParagraph.Id, (await preview.RenderPageAsync(1)).TextLayout.InkAnchorParagraphId);
        Assert.Null((await preview.RenderPageAsync(2)).TextLayout.InkAnchorParagraphId);
    }

    [Fact]
    public async Task SecondPageHasItsOwnFirstParagraphAndReopenedStrokeRemainsEditable()
    {
        var first = TextParagraph.Create("First page");
        var next = TextParagraph.Create("Second page") with { Pagination = new(PageBreakBefore: true) };
        await using var session = WordSdk.FromDocument(new(Guid.NewGuid(), [first, next], new(300, 230, 24, 24, 24, 24)));
        var preview = await WordSdk.OpenPagePreviewAsync(session);
        var page = (await preview.RenderPageAsync(2)).TextLayout;
        Assert.Equal(next.Id, page.InkAnchorParagraphId);
        Guid id = WordSdk.AddInk(session, page.InkAnchorParagraphId!.Value, Samples, expectedRevision: page.Revision);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, WorksFormat.Docx);
        stream.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(stream, new WorksOpenOptions("ink.docx"));
        WordSdk.TransformInk(reopened, [id], 0, 15);
        using var updated = new MemoryStream();
        await reopened.SaveCopyAsync(updated, WorksFormat.Docx);
        updated.Position = 0;
        await using var loaded = await WordSdk.OpenAsync(updated, new WorksOpenOptions("ink-updated.docx"));
        var pages = await WordSdk.OpenPagePreviewAsync(loaded);
        Assert.Empty((await pages.RenderPageAsync(1)).TextLayout.Ink);
        var layout = (await pages.RenderPageAsync(2)).TextLayout;
        Assert.Equal(id, layout.HitTestInk(78, 115, 0));
        Assert.Null(layout.HitTestInk(78, 100));
        Assert.Equal(Samples.ToArray(), WordSdk.GetInk(loaded).Single().Root.Ink!.Points.ToArray());
    }

    [Fact]
    public async Task TransformAndEraserAreAtomicAndIndependentlyUndoable()
    {
        await using var session = WordSdk.Create();
        var anchor = WordSdk.GetDocument(session).Paragraphs[0].Id;
        var line = WordSdk.AddInk(session, anchor, Samples);
        var dot = WordSdk.AddInk(session, anchor, [new(220, 110)]);
        var initial = WordSdk.GetInk(session);
        WordSdk.TransformInk(session, [line, dot], 30, 12, 2, 90);
        var moved = WordSdk.GetInk(session);
        Assert.Equal(90, moved[0].Root.Rotation);
        Assert.Equal(2 * initial[0].Root.Frame.Width, moved[0].Root.Frame.Width);
        Assert.Same(initial[0].Root.Ink, moved[0].Root.Ink);
        Assert.Throws<EditConflictException>(() => WordSdk.EraseInk(session, [line, Guid.NewGuid()]));
        Assert.Throws<ArgumentException>(() => WordSdk.TransformInk(session, [line, line], 10, 0));
        Assert.Equal(moved.ToArray(), WordSdk.GetInk(session).ToArray());
        WordSdk.EraseInk(session, [line, dot]);
        Assert.Empty(WordSdk.GetInk(session));
        Assert.True(session.Undo());
        Assert.Equal(moved.ToArray(), WordSdk.GetInk(session).ToArray());
        Assert.True(session.Undo());
        Assert.Equal(initial.ToArray(), WordSdk.GetInk(session).ToArray());
        Assert.True(session.Undo());
        Assert.Equal(line, Assert.Single(WordSdk.GetInk(session)).Root.Id);
        Assert.True(session.Redo());
        Assert.Equal(2, WordSdk.GetInk(session).Length);
    }
}
