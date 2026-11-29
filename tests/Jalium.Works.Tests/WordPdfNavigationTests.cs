using Jalium.Works.Engine;
using Jalium.Works.Output;
using UglyToad.PdfPig.Actions;
using UglyToad.PdfPig.Annotations;
using UglyToad.PdfPig.Core;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class WordPdfNavigationTests
{
    private static readonly TextFormat Format = new(OperatingSystem.IsWindows() ? "Arial" : "DejaVu Sans", 12);
    private const string Tip = "跳到计划锚点";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrappedLinksCoverTheirTextAndJumpToTheRealBookmarkLine(bool useFixedPageFallback)
    {
        string linked = string.Join(' ', Enumerable.Repeat("Travel", 70));
        var source = Paragraph("Before " + linked + " After") with { Alignment = ParagraphAlignment.Justify };
        source = source with { Links = [new(Guid.NewGuid(), 7, linked.Length, TextLinkKind.Bookmark, "TARGET", Tip)] };
        string prefix = string.Concat(Enumerable.Repeat("Context ", 64));
        var destination = Paragraph(prefix + "Arrival location in the report") with { Pagination = new(PageBreakBefore: true) };
        var tail = Paragraph("Continuation of the selected passage.");
        destination = destination with
        {
            Bookmarks =
            [
                new(Guid.NewGuid(), "Target", prefix.Length) { End = new(tail.Id, 12) },
                new(Guid.NewGuid(), "_HiddenBookmark", 0),
                new(Guid.NewGuid(), "末端", destination.Text.Length)
            ]
        };
        var document = new TextDocument(Guid.NewGuid(), [source, destination, tail], new(225, 150, 20, 20, 20, 20))
        {
            PageDecorations = useFixedPageFallback ? new TextPageDecorations() : null
        };
        var pdf = await DocumentOutput.RenderPdfAsync(new(2, document), "Word bookmark geometry");
        if (useFixedPageFallback) Assert.Null(pdf.RendererVersion);
        else Assert.Equal(DocumentOutput.NativeWordManagedPdfVersion, pdf.RendererVersion);
        Assert.True(NativePdfStructure.TryReadNavigation(pdf.Bytes, out var navigation, default));
        Assert.Equal(new[] { "Target", "末端" }, navigation.Outline.Select(mark => mark.Title));
        Assert.Contains(navigation.NamedDestinations, mark => mark.Name == "_HiddenBookmark");
        var target = Assert.Single(navigation.NamedDestinations, mark => mark.Name == "Target").Destination;
        using var reopened = PdfFile.Open(pdf.Bytes);
        var landing = reopened.GetPage(target.PageNumber);
        var arrival = Assert.Single(landing.GetWords(), word => word.Text == "Arrival").BoundingBox;
        Assert.InRange(Math.Abs(landing.Width * target.Left!.Value - arrival.Left), 0, 1.25);
        Assert.InRange(landing.Height * (1 - target.Top!.Value) - arrival.Top, -1, 18);

        int count = 0, linkedPages = 0;
        foreach (var page in reopened.GetPages())
        {
            var links = page.GetAnnotations().Where(annotation => annotation.Type == AnnotationType.Link).ToArray();
            if (links.Length > 0) linkedPages++;
            foreach (var annotation in links)
            {
                Assert.Equal(Tip, annotation.Content);
                Assert.Equal(target.PageNumber, Assert.IsType<GoToAction>(annotation.Action).Destination.PageNumber);
            }
            foreach (var word in page.GetWords())
            {
                bool covered = links.Any(link => ContainsCenter(link.Rectangle, word.BoundingBox));
                if (word.Text == "Travel") { Assert.True(covered); count++; }
                else Assert.False(covered, $"Link covers nearby word {word.Text} on page {page.Number}.");
            }
        }
        Assert.Equal(70, count);
        Assert.True(linkedPages >= 2);
    }

    [Fact]
    public async Task ExportsSafeWebAndMailActionsWithTheirOwnRectangles()
    {
        var paragraph = Paragraph("Website Mail Local Script Missing");
        paragraph = paragraph with
        {
            Links =
            [
                new(Guid.NewGuid(), 0, 7, TextLinkKind.External, "https://example.com/roadmap?q=1", "Roadmap", "phase-2"),
                new(Guid.NewGuid(), 8, 4, TextLinkKind.External, "mailto:team@example.com"),
                new(Guid.NewGuid(), 13, 5, TextLinkKind.External, "file:///C:/private/other.docx"),
                new(Guid.NewGuid(), 19, 6, TextLinkKind.External, "javascript:noop"),
                new(Guid.NewGuid(), 26, 7, TextLinkKind.Bookmark, "Unknown")
            ]
        };
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new(360, 190, 24, 24, 24, 24));
        var pdf = await DocumentOutput.RenderPdfAsync(new(0, document), "Web and email");
        using var reopened = PdfFile.Open(pdf.Bytes);
        var page = reopened.GetPage(1);
        var links = page.GetAnnotations().ToArray();
        Assert.Collection(links,
            link =>
            {
                Assert.Equal("https://example.com/roadmap?q=1#phase-2", Assert.IsType<UriAction>(link.Action).Uri.ToString());
                Assert.Equal("Roadmap", link.Content);
            },
            link => Assert.Equal("mailto:team@example.com", Assert.IsType<UriAction>(link.Action).Uri.ToString()));
        var boxes = page.GetWords().ToDictionary(word => word.Text, word => word.BoundingBox);
        Assert.True(ContainsCenter(links[0].Rectangle, boxes["Website"]));
        Assert.True(ContainsCenter(links[1].Rectangle, boxes["Mail"]));
        Assert.False(ContainsCenter(links[0].Rectangle, boxes["Mail"]));
        Assert.All(new[] { "Local", "Script", "Missing" }, word => Assert.DoesNotContain(links, link => ContainsCenter(link.Rectangle, boxes[word])));
    }

    [Fact]
    public async Task RepeatedTableHeadersKeepTheOriginalBookmarkAndClickableHeader()
    {
        var head = Paragraph("Header portal") with
        {
            Bookmarks = [new(Guid.NewGuid(), "TableStart", 0)],
            Links = [new(Guid.NewGuid(), 7, 6, TextLinkKind.External, "https://example.com/table")]
        };
        var title = Paragraph("Table");
        var rows = Enumerable.Range(1, 15).Select(index => Row(Paragraph($"Record {index} with enough text for a table row")));
        var table = new TextTable(Guid.NewGuid(), title.Id, [175], [Row(head, header: true), .. rows]);
        var doc = new TextDocument(Guid.NewGuid(), [title], new(235, 155, 18, 18, 18, 18)) { Tables = [table] };
        var pdf = await DocumentOutput.RenderPdfAsync(new(0, doc), "Repeated table navigation");
        Assert.True(pdf.PageCount > 1);
        Assert.True(NativePdfStructure.TryReadNavigation(pdf.Bytes, out var navigation, default));
        Assert.Equal(1, Assert.Single(navigation.Outline).Destination?.PageNumber);
        using var reopened = PdfFile.Open(pdf.Bytes);
        foreach (var page in reopened.GetPages())
        {
            var annotation = Assert.Single(page.GetAnnotations(), item => item.Type == AnnotationType.Link);
            Assert.Equal("https://example.com/table", Assert.IsType<UriAction>(annotation.Action).Uri.ToString());
        }
        var first = reopened.GetPage(1);
        var portal = Assert.Single(first.GetWords(), word => word.Text == "portal");
        Assert.True(ContainsCenter(Assert.Single(first.GetAnnotations()).Rectangle, portal.BoundingBox));

        static TextTableRow Row(TextParagraph paragraph, bool header = false) =>
            new(Guid.NewGuid(), [new TextTableCell(Guid.NewGuid(), [paragraph])], header);
    }

    [Fact]
    public async Task BidirectionalLinkUsesSeparateRegionsForVisuallyDisjointText()
    {
        const string text = "אבג ABCDEF גדה";
        var paragraph = Paragraph(text) with
        {
            Links = [new(Guid.NewGuid(), 0, 7, TextLinkKind.External, "https://example.com/mixed")]
        };
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new(300, 190, 24, 24, 24, 24));
        var pdf = await DocumentOutput.RenderPdfAsync(new(0, document), "Mixed-direction link");
        using var reopened = PdfFile.Open(pdf.Bytes);
        var page = reopened.GetPage(1);
        var links = page.GetAnnotations().OrderBy(link => link.Rectangle.Left).ToArray();
        Assert.Equal(2, links.Length);
        Assert.True(links[0].Rectangle.Right < links[1].Rectangle.Left);
        foreach (char character in "ABCDEF")
        {
            var glyph = Assert.Single(page.Letters, glyph => glyph.Value == character.ToString());
            Assert.Equal(character <= 'C', links.Any(link => ContainsCenter(link.Rectangle, glyph.BoundingBox)));
        }
    }

    [Fact]
    public async Task AReaderCanLoadMoreThanFourThousandBookmarksFromAValidWordExport()
    {
        var paragraphs = Enumerable.Range(0, 5).Select(paragraph => Paragraph("Bookmark inventory") with
        {
            Bookmarks = [.. Enumerable.Range(0, 900).Select(bookmark =>
                new ParagraphBookmark(Guid.NewGuid(), $"Mark_{paragraph}_{bookmark}", 0))]
        });
        var doc = new TextDocument(Guid.NewGuid(), [.. paragraphs], new PageSetup());
        var pdf = await DocumentOutput.RenderPdfAsync(new(0, doc), "Large bookmark inventory");
        Assert.True(NativePdfStructure.TryReadNavigation(pdf.Bytes, out var navigation, default));
        Assert.Equal(4500, navigation.NamedDestinations.Length);
        Assert.Equal(4500, navigation.Outline.Length);
        Assert.Equal("Mark_4_899", navigation.Outline[^1].Title);
    }

    private static TextParagraph Paragraph(string text) => new(Guid.NewGuid(), [new(text, Format)]);

    private static bool ContainsCenter(PdfRectangle area, PdfRectangle word)
    {
        double x = (word.Left + word.Right) / 2, y = (word.Top + word.Bottom) / 2;
        return x >= area.Left && x <= area.Right && y >= area.Bottom && y <= area.Top;
    }
}
