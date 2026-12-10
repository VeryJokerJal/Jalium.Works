using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;
using OpenXmlDocument = DocumentFormat.OpenXml.Packaging.WordprocessingDocument;
using OpenXmlValidator = DocumentFormat.OpenXml.Validation.OpenXmlValidator;

namespace Jalium.Works.Tests;

public sealed class WordDocumentHtmlTests
{
    private const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5ioAAAAASUVORK5CYII=";

    [Fact]
    public async Task HtmlRoundTripsStructuredWordContentThroughThePublicSdk()
    {
        string html = $$"""
            <!DOCTYPE html>
            <html><head><meta charset="utf-8"><title>Report</title>
            <style>
            .title { color:#365775; font-family:"Georgia"; font-size:24pt; }
            h1.title { color:#254a71; }
            #Overview { color:#204060; }
            .reading { text-align:center; margin:8pt 2pt 6pt; line-height:120%; white-space:pre-wrap; }
            </style>
            </head><body style="background-color:#fffbec">
            <h1 id="Overview" class="title">Quarterly <em>brief</em></h1>
            <p class="reading">财务  Café <a href="#Overview">back</a> <a href="https://example.test/review?a=1&amp;b=2">review</a><br>Next <mark>highlight</mark><sup>2</sup>.
            <img alt="Budget diagram" src="data:image/png;base64,{{Pixel}}" width="32" height="16"></p>
            <ol start="7" type="A">
              <li><p>Opening</p><ul style="list-style-type:square"><li>Sub-item</li></ul></li>
              <li value="10">Analysis</li><li>Review</li>
            </ol>
            <table><colgroup><col style="width:100pt"><col style="width:120pt"><col style="width:80pt"></colgroup>
            <tbody>
              <tr><th rowspan="2" colspan="2" style="background-color:#e8eff6">Merged header</th><th>Total</th></tr>
              <tr><td><p>Nested cell</p><table><tr><td>Nested amount</td></tr></table></td></tr>
            </tbody></table>
            </body></html>
            """;
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(html));
        await using var session = await WordSdk.OpenAsync(input, new WorksOpenOptions("renamed-content.bin"));
        Assert.Equal(Format.Html, session.SourceFormat);
        Assert.Empty(session.Compatibility);
        var before = WordSdk.GetDocument(session);
        var firstParagraph = before.Paragraphs[0];
        Assert.Equal(1, firstParagraph.OutlineLevel);
        Assert.Equal("Quarterly brief", firstParagraph.Text);
        Assert.Equal("Georgia", firstParagraph.Runs[0].Format.Font);
        Assert.Equal("#204060", firstParagraph.Runs[0].Format.Color);
        Assert.Equal(24, firstParagraph.Runs[0].Format.PointSize);
        Assert.Contains(firstParagraph.Runs, run => run.Text == "brief" && run.Format.Italic);
        Assert.Equal("Overview", Assert.Single(firstParagraph.Bookmarks).Name);
        var details = before.Paragraphs[1];
        Assert.StartsWith("财务  Café back review\nNext highlight2.", details.Text);
        Assert.Equal(ParagraphAlignment.Center, details.Alignment);
        Assert.Equal((8d,6d,2d,1.2d), (details.Layout?.SpaceBefore, details.Layout?.SpaceAfter,
            details.Layout?.LeftIndent, details.Layout?.LineSpacing?.Value));
        Assert.Equal((TextLinkKind.Bookmark, "Overview"), (details.Links[0].Kind, details.Links[0].Target));
        Assert.Equal("https://example.test/review?a=1&b=2", details.Links[1].Target);
        Assert.Contains(details.Runs, run => run.Text == "highlight" && run.Format.Highlight == TextHighlightColor.Yellow);
        Assert.Contains(details.Runs, run => run.Text == "2" && run.Format.Baseline == TextBaseline.Superscript);
        var picture = Assert.Single(details.Runs.Select(run => run.Picture).OfType<TextPicture>());
        Assert.Equal((24d, 12d, "Budget diagram"), (picture.Width, picture.Height, picture.AlternateText));
        var table = Assert.Single(before.Tables, item => item.ParentCellId is null);
        Assert.Equal(new[] { 100d, 120d, 80d }, table.ColumnWidths);
        Assert.Equal(new CellRange(new(0,0), new(1,1)), Assert.Single(table.VerticalMerges));
        Assert.Equal("#E8EFF6", table.Rows[0].Cells[0].Fill);
        var nested = Assert.Single(before.Tables, item => item.ParentCellId is not null);
        Assert.Equal(table.Rows[1].Cells[1].Id, nested.ParentCellId);
        Assert.Equal("Nested amount", nested.Rows[0].Cells[0].Paragraphs[0].Text);
        Assert.Equal("#FFFBEC", before.PageBackgroundColor);
        Assert.Equal(new[] { "G.", "▪", "J.", "K." }, Labels(before));

        var edit = WordSdk.PreviewReplace(session, new("Nested amount"), "Revised amount");
        Assert.True(WordSdk.ApplyReplace(session, edit).Changed);
        Assert.False(session.PreviewSave(Format.Html).RequiresConfirmation);
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, Format.Html);
        string page = Encoding.UTF8.GetString(saved.ToArray());
        Assert.Contains("<ol start=\"7\"", page);
        Assert.Contains("<ul style=\"list-style-type:square\"", page);
        Assert.Contains("rowspan=\"2\"", page);
        Assert.Contains("colspan=\"2\"", page);
        Assert.Contains("data:image/png;base64,", page);
        saved.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(saved, new("report.htm"));
        var actual = WordSdk.GetDocument(reopened);
        Assert.Empty(reopened.Compatibility);
        Assert.Equal(Labels(before), Labels(actual));
        Assert.Equal(details.Text, actual.Paragraphs[1].Text);
        Assert.Equal(2, actual.Tables.Length);
        Assert.Contains(TextNavigation.Story(actual), item => item.Text == "Revised amount");
        Assert.True(before.Assets[picture.AssetId].Bytes.SequenceEqual(actual.Assets[picture.AssetId].Bytes));

        using var docx = new MemoryStream();
        await reopened.SaveCopyAsync(docx, Format.Docx);
        docx.Position = 0;
        using (var native = OpenXmlDocument.Open(docx, false))
            Assert.Empty(new OpenXmlValidator().Validate(native).Select(error => error.Description));
        docx.Position = 0;
        await using var nativeSession = await WordSdk.OpenAsync(docx, new("converted.docx"));
        Assert.Equal(Labels(actual), Labels(WordSdk.GetDocument(nativeSession)));
        Assert.Equal(2, WordSdk.GetDocument(nativeSession).Tables.Length);
    }

    [Fact]
    public async Task NativeFileReadsApprovedRelativeImagesAndDeclaredLegacyEncoding()
    {
        var scratch = Directory.CreateTempSubdirectory("works-html-test-");
        try
        {
            var original = scratch.CreateSubdirectory("report");
            var images = original.CreateSubdirectory("appendix");
            byte[] pixel = Convert.FromBase64String(Pixel);
            await File.WriteAllBytesAsync(Path.Combine(images.FullName, "image 1.png"), pixel);
            await File.WriteAllBytesAsync(Path.Combine(scratch.FullName, "outside.png"), pixel);
            const string html = """
                <html><head><meta http-equiv="Content-Type" content="text/html; charset=windows-1252">
                <link rel="stylesheet" href="https://example.test/never.css"></head><body>
                <p>Café <img src="appendix/image%201.png" alt="diagram"><img src="../outside.png" alt="outside fallback"></p>
                <script>hidden-script-text</script>
                <p><a href="javascript:ignored">plain label</a></p>
                </body></html>
                """;
            byte[] bytes = CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetBytes(html);
            string sourcePath = Path.Combine(original.FullName, "report.htm");
            await File.WriteAllBytesAsync(sourcePath, bytes);
            await using var session = await WordSdk.OpenAsync(sourcePath);
            var document = WordSdk.GetDocument(session);
            Assert.Equal(Format.Html, session.SourceFormat);
            Assert.Single(document.Assets);
            Assert.Contains("Café", document.Paragraphs[0].Text);
            Assert.Contains("outside fallback", document.Paragraphs[0].Text);
            Assert.DoesNotContain(document.Paragraphs, paragraph => paragraph.Text.Contains("hidden-script-text"));
            Assert.All(document.Paragraphs, paragraph => Assert.Empty(paragraph.Links));
            Assert.Contains(session.Compatibility, notice => notice.Code == "HTML-EXTERNAL-IMAGE");
            Assert.Contains(session.Compatibility, notice => notice.Code == "HTML-OBJECT");
            Assert.Contains(session.Compatibility, notice => notice.Code == "HTML-STYLE");
            Assert.Contains(session.Compatibility, notice => notice.Code == "HTML-LINK");

            Assert.True(session.PreviewSave(Format.Html).RequiresConfirmation);
            using var copied = new MemoryStream();
            await session.SaveCopyAsync(copied, Format.Html, allowLoss: true);
            copied.Position = 0;
            await using var localCopy = await WordSdk.OpenAsync(copied, new("portable.html"));
            Assert.Single(WordSdk.GetDocument(localCopy).Assets);

            using var detached = new MemoryStream(bytes);
            await using var fromStream = await WordSdk.OpenAsync(detached, new(sourcePath));
            Assert.Empty(WordSdk.GetDocument(fromStream).Assets);
            Assert.Contains("diagram", WordSdk.GetDocument(fromStream).Paragraphs[0].Text);
        }
        finally { scratch.Delete(recursive: true); }
    }

    [Fact]
    public async Task FilteredWordHtmlRecoversLegacyEuroHeadingAndAnEditableNumberedList()
    {
        const string gif = "R0lGODdhNQAbAHcAACH+GlNvZnR3YXJlOiBNaWNyb3NvZnQgT2ZmaWNlACwAAAAANQAbAID///8BAgMCJISPqcvtD6OctNqLs968+w+G4kiW5omm6sq27gvH8kzX9o3nBQA7";
        string html = $$"""
            <html><head><meta http-equiv="Content-Type" content="text/html; charset=gb2312">
            <meta name=Generator content="Microsoft Word 15 (filtered)"></head><body>
            <p class=Heading1><a name=Plan></a>秋季项目 €27,500</p>
            <p class=MsoNormal style='margin-left:32.0pt;text-indent:-24.0pt'><span>4.<span style='font:7.0pt "Times New Roman"'>&nbsp;&nbsp;</span></span><span>Inspect docks</span></p>
            <p class=MsoNormal style='margin-left:32.0pt;text-indent:-24.0pt'><span>5.<span>&nbsp;&nbsp;</span></span><span>Approve budget</span></p>
            <p><img alt="Permit mark" src="data:image/gif;base64,{{gif}}"></p></body></html>
            """;
        byte[] legacy = CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetBytes(html);
        Assert.Contains((byte)0x80, legacy);
        using var source = new MemoryStream(legacy);
        await using var session = await WordSdk.OpenAsync(source, new("filtered.htm"));
        var document = WordSdk.GetDocument(session);
        Assert.Equal("秋季项目 €27,500", document.Paragraphs[0].Text);
        Assert.Equal(1, document.Paragraphs[0].OutlineLevel);
        Assert.Equal("Plan", Assert.Single(document.Paragraphs[0].Bookmarks).Name);
        Assert.Equal(new[] { "4.", "5." }, Labels(document));
        Assert.Equal("Inspect docks", document.Paragraphs[1].Text);
        Assert.Equal("Approve budget", document.Paragraphs[2].Text);
        var image = Assert.Single(document.Assets).Value;
        Assert.Equal((RasterFormat.Png, 53, 27), (image.Format, image.PixelWidth, image.PixelHeight));
    }

    [Fact]
    public async Task SavePreviewReportsWordSpecificPropertiesBeforeHtmlConversion()
    {
        var paragraph = TextParagraph.Create("Printable text");
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup(612, 792))
        {
            HeaderFooter = new(Header: new("Paper header")),
            Notes = [new(Guid.NewGuid(), TextNoteKind.Footnote, paragraph.Id, 4, "Footnote")]
        };
        await using var session = WordSdk.FromDocument(document);
        var preview = session.PreviewSave(Format.Html);
        Assert.True(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "EXPORT-HTML-PAGE");
        Assert.Contains(preview.Notices, notice => notice.Code == "EXPORT-HTML-OBJECT");
        Assert.Equal(Format.Html, DocumentStore.FormatForPath("report.HTM"));
    }

    private static string[] Labels(TextDocument document)
    {
        var markers = TextNumbering.Resolve(document);
        return TextNavigation.Story(document).Where(paragraph => markers.ContainsKey(paragraph.Id))
            .Select(paragraph => markers[paragraph.Id].Text).ToArray();
    }
}
