using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using LegacyPdf = UglyToad.PdfPig.PdfDocument;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class NativePdfPresentationTextTests
{
    [Fact]
    public async Task WindowsPowerPointTextUsesTheSameGlyphPositionsAsCompatibilityPdf()
    {
        if (!OperatingSystem.IsWindows()) return;
        var deck = CreateDeck();
        var settings = new FixedPageSettings(new(2026, 11, 27, 8, 0, 0, TimeSpan.Zero), "en-US", "UTC");
        var native = await DocumentOutput.RenderPdfWithEnvironmentAsync(new(17, deck), "Release briefing", settings);
        Assert.Equal(DocumentOutput.ManagedPresentationPdfVersion, native.RendererVersion);
        Assert.Equal(2, native.PageCount);
        Assert.Equal(17, native.Revision);
        Assert.True(native.Environment!.FontManifestComplete);
        Assert.Contains(native.Environment.Fonts, font => font.RequestedBold && font.ResolvedFamily == "Arial");
        Assert.Contains(native.Environment.Fonts, font => font.RequestedItalic && font.ResolvedFamily == "Arial");
        Assert.Null(native.GraphicsPageSize);
        Assert.True(NativePdfStructure.TryReadFixedPageReplayPages(native.Bytes, native.PageCount, out _, default));
        Assert.Equal(LegacyPdfOracle.ReplayDigest(native.Bytes), native.Environment.LayoutSha256);
        Assert.Equal("works-fixed-page-3", native.Environment.LayoutVersion);

        var compatibility = await DocumentOutput.RenderPdfAsync(new(17, WithUnsupportedSlide(deck)), "Release briefing");
        Assert.Null(compatibility.RendererVersion);
        using var prior = LegacyPdf.Open(compatibility.Bytes);
        using var current = LegacyPdf.Open(native.Bytes);
        for (int number = 1; number <= native.PageCount; number++)
        {
            var expected = prior.GetPage(number);
            var page = current.GetPage(number);
            Assert.Equal(expected.Width, page.Width);
            Assert.Equal(expected.Height, page.Height);
            var expectedInk = expected.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
            var ink = page.Letters.Where(letter => !string.IsNullOrWhiteSpace(letter.Value)).ToArray();
            Assert.Equal(expectedInk.Select(letter => letter.Value), ink.Select(letter => letter.Value));
            for (int index = 0; index < ink.Length; index++)
            {
                Assert.InRange(ink[index].StartBaseLine.X - expectedInk[index].StartBaseLine.X, -.015, .015);
                Assert.InRange(ink[index].StartBaseLine.Y - expectedInk[index].StartBaseLine.Y, -.015, .015);
                Assert.InRange(ink[index].PointSize - expectedInk[index].PointSize, -.02, .02);
            }
        }
        Assert.Contains(current.GetPage(1).Letters, glyph => Math.Abs(glyph.EndBaseLine.Y - glyph.StartBaseLine.Y) > .05);
        Assert.Contains("handoff", await DocumentOutput.ReadPdfTextAsync([.. native.Bytes], 2));

        await using var session = WorksSdk.FromDocument(deck);
        var layout = await session.LayoutAsync();
        Assert.Contains(layout.Pages.SelectMany(page => page.Content), node => node.Role == LayoutRole.Text && node.Label == "handoff");
        using var copy = new MemoryStream();
        var exported = await session.ExportWithEnvironmentAsync(copy, "Release briefing", settings);
        Assert.Equal(DocumentOutput.ManagedPresentationPdfVersion, exported.RendererVersion);
        using var saved = LegacyPdf.Open(copy.ToArray());
        Assert.Equal(2, saved.NumberOfPages);
    }

    [Fact]
    public async Task GraphicsOnlyPresentationRetainsTheBclCacheAndCustomTextStaysEditableThroughPptx()
    {
        var deck = CreateDeck();
        var allGraphics = deck with { Slides = [deck.Slides[0] with { Objects = [deck.Slides[0].Objects[0]] }] };
        await using var drawings = new DocumentOutput.PresentationPageCache();
        var snapshot = new DocumentSnapshot(0, allGraphics);
        var first = await DocumentOutput.RenderPdfAsync(snapshot, "Graphics", null, drawings, default);
        var repeated = await DocumentOutput.RenderPdfAsync(snapshot, "Graphics", null, drawings, default);
        Assert.Equal(GraphicsSlidePdf.RendererVersion, first.RendererVersion);
        Assert.Equal(first.Bytes, repeated.Bytes);
        Assert.Equal(1, drawings.Statistics.RecordedPages);
        Assert.Equal(1, drawings.Statistics.ReusedPages);

        await using var session = WorksSdk.FromDocument(deck);
        using var stream = new MemoryStream();
        await session.SaveCopyAsync(stream, WorksFormat.Pptx);
        stream.Position = 0;
        await using var reopened = await WorksSdk.OpenAsync(stream, new WorksOpenOptions("Release briefing.pptx"));
        var restored = Assert.IsType<PresentationDocument>(reopened.GetSnapshot().Document);
        Assert.Equal(deck.Slides[0].Objects[2].RichText!.PlainText, restored.Slides[0].Objects[2].RichText!.PlainText);
        Assert.Equal("Arial", restored.Slides[0].Objects[2].TextBox!.LatinFont);
        if (OperatingSystem.IsWindows())
        {
            var rendered = await DocumentOutput.RenderPdfAsync(reopened.GetSnapshot(), "Release briefing");
            Assert.Equal(DocumentOutput.ManagedPresentationPdfVersion, rendered.RendererVersion);
        }
    }

    internal static PresentationDocument CreateDeck()
    {
        const string ink = "#152A3E", slate = "#3C5266", emerald = "#22715F";
        var panel = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(24, 78, 504, 206), Fill: "#FFFFFF", Stroke: "#CEDDDB");
        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(26, 22, 470, 44), "Release readiness", 29,
            ink, Bold: true) { TextBox = new(LatinFont: "Arial") };
        var body = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(39, 91, 299, 165), "", 15, slate)
            .WithRichText(new([
                new([new("Launch checklist", new(22, ink, Bold: true))], SpaceAfter: 8),
                new([new("Review the "), new("signed checklist", new(Color: emerald, Bold: true)), new(" before sending the release to the regional teams.")],
                    SpaceAfter: 6, LineSpacingRatio: 1.16),
                new([new("Record the approval", new(Underline: true)), new(" in the shared release log.")],
                    LeftIndent: 14, FirstLineIndent: -14, Bullet: SlideBulletKind.Character, BulletCharacter: "•")
            ])) with { TextBox = new(4, 4, 8, 4, Fit: SlideTextFit.GrowShape, LatinFont: "Arial") };
        var caption = new SlideObject(Guid.NewGuid(), SlideObjectKind.Ellipse, new(364, 111, 135, 78), "Ready for\nreview", 15,
            "#154634", "#DFEFE7", Bold: true, Rotation: -7, Alignment: ParagraphAlignment.Center)
        {
            TextBox = new(9, 4, 9, 4, SlideTextAnchor.Center, LatinFont: "Arial")
        };
        var rule = new SlideObject(Guid.NewGuid(), SlideObjectKind.Line, new(44, 257, 458, 1), Stroke: "#B6C9C3");
        var first = new Slide(Guid.NewGuid(), "#EEF5F3", [panel, title, body, caption, rule]);
        var followupTitle = title with { Id = Guid.NewGuid(), Text = "Follow-up and owners" };
        var notes = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(26, 78, 500, 200), "", 16, slate, "#FFFFFF",
            Stroke: "#CEDDDB").WithRichText(new([
                new([new("Documentation", new(21, ink, Bold: true))], SpaceAfter: 7),
                new([new("Publish the refreshed overview after the "), new("final handoff", new(Color: emerald, Italic: true)),
                    new(" and notify the operations group.")], Alignment: ParagraphAlignment.Justify, SpaceAfter: 11),
                new([new("The coordinator confirms delivery on Friday.")], Alignment: ParagraphAlignment.Right)
            ])) with { TextBox = new(18, 15, 20, 14, SlideTextAnchor.Center, Fit: SlideTextFit.None, LatinFont: "Arial") };
        var second = new Slide(Guid.NewGuid(), "#EEF5F3", [followupTitle, notes]);
        return new PresentationDocument(Guid.NewGuid(), [first, second], 552, 306);
    }

    internal static PresentationDocument WithUnsupportedSlide(PresentationDocument deck)
    {
        var table = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(25, 25, 200, 70))
        {
            Table = SlideTable.Create(2, 2, 200, 70)
        };
        return deck with { Slides = deck.Slides.Add(new Slide(Guid.NewGuid(), "#FFFFFF", [table])) };
    }
}
