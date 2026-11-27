using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class RichClipboardTests
{
    [Fact]
    public void ReadsCfHtmlByteOffsetsThroughMultibyteContextAndReportsDroppedContent()
    {
        const string fragment = """
            <style>p { background: teal; }</style>
            <h2 style="text-align: right; font-size: 16px"><strong>中文</strong> &amp; <i>&#x20BB7;</i> <a href="https://example.com/guide">说明</a><br>第二行</h2>
            <script>document.write('不可见')</script>
            <p hidden>不可见</p>
            <a href="javascript:void(0)">保留文字</a> <img src="file:///private.png" alt="图片说明">
            <tr><td>甲<td>乙<tr><td colspan="2">丙
            """;
        const string prefix = "<html><body>片段外文字";
        const string suffix = "同样在片段外</body></html>";
        const string header = "Version:1.0\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        int startHtml = string.Format(CultureInfo.InvariantCulture, header, 0, 0, 0, 0).Length;
        int startFragment = startHtml + Encoding.UTF8.GetByteCount(prefix);
        int endFragment = startFragment + Encoding.UTF8.GetByteCount(fragment);
        string html = string.Format(CultureInfo.InvariantCulture, header, startHtml, endFragment + Encoding.UTF8.GetByteCount(suffix),
            startFragment, endFragment) + prefix + fragment + suffix;
        var result = WorksClipboard.ReadHtml(html);
        Assert.Equal(3, result.Blocks.Length);
        var heading = Assert.IsType<WorksRichParagraph>(result.Blocks[0]).Paragraph;
        Assert.Equal("中文 & 𠮷 说明\n第二行", heading.Text);
        Assert.Equal(ParagraphRole.Subheading, heading.Role);
        Assert.Equal(ParagraphAlignment.Right, heading.Alignment);
        Assert.Equal(12, heading.Runs[0].Format.PointSize);
        Assert.True(heading.Runs[0].Format.Bold);
        Assert.Contains(heading.Runs, run => run.Text == "𠮷" && run.Format.Italic);
        var link = Assert.Single(heading.Links);
        Assert.Equal("说明", heading.Text.Substring(link.Start, link.Length));
        Assert.Equal("https://example.com/guide", link.Target);
        var fallback = Assert.IsType<WorksRichParagraph>(result.Blocks[1]).Paragraph;
        Assert.Equal("保留文字 图片说明", fallback.Text);
        Assert.Empty(fallback.Links);
        var loose = Assert.IsType<WorksRichTable>(result.Blocks[2]).Table;
        Assert.Equal(2, loose.Rows.Length);
        Assert.Equal(2, Assert.Single(loose.Rows[1].Cells).ColumnSpan);
        Assert.Empty(result.Assets);
        Assert.Equal(new[] { "HTML-STYLE", "HTML-EXTERNAL-IMAGE", "HTML-LINK", "HTML-OBJECT", "HTML-HIDDEN" },
            result.Notices.Select(notice => notice.Code));
    }

    [Fact]
    public async Task WordReplacesUtf16SelectionAndRoundTripsEditableDocxObjects()
    {
        var source = Sample();
        var original = (TextDocument)DocumentFactory.Create(DocumentKind.Text);
        var paragraph = original.Paragraphs[0] with { Runs = [new("前𠮷选后")] };
        await using var word = WordSdk.FromDocument(original with { Paragraphs = [paragraph] });
        Assert.Throws<ArgumentException>(() => WordSdk.PreviewPasteRich(word, new(paragraph.Id, 2), new(paragraph.Id, 4), source));
        var preview = WordSdk.PreviewPasteRich(word, new(paragraph.Id, 3), new(paragraph.Id, 4), source);
        Assert.True(preview.ReplacesSelection);
        Assert.DoesNotContain(preview.Notices, item => item.Code == "WORD-HTML-ROWSPAN");
        Assert.Throws<InvalidOperationException>(() => WordSdk.PasteRich(word, preview, WorksPasteFormatting.KeepSource));
        Assert.True(WordSdk.PasteRich(word, preview, WorksPasteFormatting.KeepSource, acceptChanges: true).Changed);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            WordSdk.PasteRich(word, preview, WorksPasteFormatting.KeepSource, acceptChanges: true)).Diagnostic.Code);

        using var output = new MemoryStream();
        await word.SaveCopyAsync(output, Format.Docx);
        output.Position = 0;
        await using var file = await WordSdk.OpenAsync(output, new("html.docx"));
        var reopened = WordSdk.GetDocument(file);
        Assert.Equal(new[] { "前𠮷浏览器 说明", " 后" }, reopened.Paragraphs.Select(item => item.Text));
        Assert.Contains(reopened.Paragraphs[0].Runs, run => run.Text == "浏览器" && run.Format is { Bold: true, Color: "#247451", PointSize: 12 });
        var link = Assert.Single(reopened.Paragraphs[0].Links);
        Assert.Equal("说明", reopened.Paragraphs[0].Text.Substring(link.Start, link.Length));
        var table = Assert.Single(reopened.Tables);
        Assert.Equal(reopened.Paragraphs[0].Id, table.AfterParagraphId);
        Assert.Equal(2, table.Rows[0].Cells[0].ColumnSpan);
        Assert.Equal(new CellRange(new(0, 0), new(1, 1)), Assert.Single(table.VerticalMerges));
        Assert.Equal("#DFEEE4", table.Rows[0].Cells[0].Fill);
        Assert.Equal("=1+2", table.Rows[1].Cells[1].Paragraphs[0].Text);
        AssertPictures(source, reopened.Assets);
        Assert.Equal(2, reopened.Paragraphs[1].Runs.Count(run => run.Picture is not null));
        Assert.True(word.Undo());
        Assert.Empty(WordSdk.GetDocument(word).Assets);
        Assert.Equal(paragraph.Text, WordSdk.GetDocument(word).Paragraphs[0].Text);
    }

    [Fact]
    public async Task WordMatchesDestinationStyleAndRemintsLinksAcrossMixedPastes()
    {
        var original = (TextDocument)DocumentFactory.Create(DocumentKind.Text);
        var target = new TextFormat(Italic: true, Color: "#514C80", PointSize: 13);
        var first = original.Paragraphs[0] with { Runs = [new("前旧", target)], Alignment = ParagraphAlignment.Center, ExplicitAlignment = true };
        var last = new TextParagraph(Guid.NewGuid(), [new("旧后", target)]);
        await using var word = WordSdk.FromDocument(original with { Paragraphs = [first, last] });
        var source = WorksClipboard.ReadHtml("""
            <p style="color: red"><b>一</b></p><p><a href="https://example.com">二</a></p>
            """);
        var preview = WordSdk.PreviewPasteRich(word, new(first.Id, 1), new(last.Id, 1), source);
        WordSdk.PasteRich(word, preview, WorksPasteFormatting.MatchDestination, acceptChanges: true);
        var body = WordSdk.GetDocument(word).Paragraphs;
        Assert.Equal(new[] { "前一", "二", "后" }, body.Select(item => item.Text));
        Assert.Equal(first.Id, body[0].Id);
        Assert.Equal(last.Id, body[2].Id);
        Assert.All(body.SelectMany(item => item.Runs), run => Assert.Equal(target, run.Format));
        Assert.Equal(ParagraphAlignment.Center, body[1].Alignment);
        Guid firstLink = Assert.Single(body[1].Links).Id;

        var end = new TextRangePoint(last.Id, 1);
        var repeated = WordSdk.PreviewPasteRich(word, end, end, source);
        WordSdk.PasteRich(word, repeated, WorksPasteFormatting.MatchDestination, acceptChanges: true);
        var links = WordSdk.GetDocument(word).Paragraphs.SelectMany(item => item.Links).ToArray();
        Assert.Equal(2, links.Length);
        Assert.Equal(firstLink, links[0].Id);
        Assert.NotEqual(firstLink, links[1].Id);
    }

    [Fact]
    public async Task WordTracksTextPasteAndRejectsImagesWhileTracking()
    {
        var document = (TextDocument)DocumentFactory.Create(DocumentKind.Text);
        var body = document.Paragraphs[0] with { Runs = [new("前后")] };
        await using var word = WordSdk.FromDocument(document with { Paragraphs = [body], TrackTextRevisions = true });
        var point = new TextRangePoint(body.Id, 1);
        Assert.Throws<InvalidOperationException>(() => WordSdk.PreviewPasteRich(word, point, point, Sample()));
        var preview = WordSdk.PreviewPasteRich(word, point, point, WorksClipboard.ReadHtml("<b>新增</b>"));
        Assert.Throws<ArgumentException>(() => WordSdk.PasteRich(word, preview, WorksPasteFormatting.KeepSource, revisionAuthor: ""));
        Assert.Equal(0, word.GetSnapshot().Revision);

        WordSdk.PasteRich(word, preview, WorksPasteFormatting.KeepSource, revisionAuthor: "编辑");
        var result = WordSdk.GetDocument(word);
        Assert.Equal("前新增后", result.Paragraphs[0].Text);
        var revision = Assert.Single(result.Revisions);
        Assert.Equal((TextRevisionKind.Insertion, "编辑", 1, 2), (revision.Kind, revision.Author, revision.Start, revision.Length));
    }

    [Fact]
    public async Task ExcelPreservesRectangularMergeImagesAndLiteralCellValues()
    {
        var source = Sample();
        var start = new CellAddress(2, 1);
        var seed = new CellStyle(Fill: "#EADDFF");
        var sheet = Worksheet.Create("目标") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(start, new("旧值", Style: seed)) };
        await using var workbook = ExcelSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var preview = ExcelSdk.PreviewPasteRich(workbook, sheet.Id, start, source);
        Assert.Equal(new CellRange(start, new(5, 3)), preview.Range);
        Assert.Equal(1, preview.OverwrittenCells);
        Assert.Contains(preview.Notices, item => item.Code == "SHEET-HTML-PARAGRAPHS");
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.PasteTable(workbook, preview, WorksPasteFormatting.KeepSource));
        ExcelSdk.PasteTable(workbook, preview, WorksPasteFormatting.MatchDestination, acceptChanges: true);
        Assert.Equal(seed, ExcelSdk.GetDocument(workbook).Sheets[0].Cells[start].Style);
        Assert.True(workbook.Undo());

        ExcelSdk.PasteTable(workbook, ExcelSdk.PreviewPasteRich(workbook, sheet.Id, start, source), WorksPasteFormatting.KeepSource, acceptChanges: true);
        using var output = new MemoryStream();
        await workbook.SaveCopyAsync(output, Format.Xlsx);
        output.Position = 0;
        await using var file = await ExcelSdk.OpenAsync(output, new("html.xlsx"));
        var result = Assert.Single(ExcelSdk.GetDocument(file).Sheets);
        Assert.Equal(new CellRange(new(3, 1), new(4, 2)), Assert.Single(result.Merges).Range);
        Assert.Equal("#DFEEE4", result.Cells[new(3, 1)].Style?.Fill);
        Assert.Equal("0012", result.Cells[new(3, 3)].Input);
        Assert.Equal("=1+2", result.Cells[new(4, 3)].Input);
        Assert.Equal(CellValueKind.Text, result.Cells[new(4, 3)].ValueKind);
        Assert.False(result.Cells[new(4, 3)].IsFormula);
        Assert.All(result.Drawings, picture => Assert.Equal(new CellAddress(5, 1), picture.Anchor.From.Cell));
        AssertPictures(source, result.Drawings.ToDictionary(picture => picture.Picture!.Id, picture => picture.Picture!));
    }

    [Fact]
    public async Task PowerPointKeepsObjectOrderAndRoundTripsBothDimensionsOfTheMerge()
    {
        var source = Sample();
        await using var presentation = PowerPointSdk.Create();
        var slide = PowerPointSdk.GetDocument(presentation).Slides[0];
        var preview = PowerPointSdk.PreviewPasteRich(presentation, slide.Id, source);
        Assert.Contains(preview.Notices, item => item.Code == "SLIDE-HTML-LINK");
        Assert.Throws<InvalidOperationException>(() => PowerPointSdk.PasteRich(presentation, preview, WorksPasteFormatting.KeepSource));
        PowerPointSdk.PasteRich(presentation, preview, WorksPasteFormatting.KeepSource, acceptChanges: true);
        using var output = new MemoryStream();
        await presentation.SaveCopyAsync(output, Format.Pptx);
        output.Position = 0;
        await using var file = await PowerPointSdk.OpenAsync(output, new("html.pptx"));
        var result = PowerPointSdk.GetDocument(file);
        var objects = Assert.Single(result.Slides).Objects;
        Assert.Equal(new[] { SlideObjectKind.Text, SlideObjectKind.Table, SlideObjectKind.Image, SlideObjectKind.Image }, objects.Select(item => item.Kind));
        Assert.Equal("浏览器 说明", objects[0].Text);
        var first = objects[0].RichText!.Paragraphs[0].Runs[0].Style!;
        Assert.True(first.Bold);
        Assert.Equal("#247451", first.Color);
        Assert.Equal(new SlideTableRange(0, 0, 1, 1), Assert.Single(objects[1].Table!.Merges));
        Assert.Equal("#DFEEE4", objects[1].Table!.Rows[0].Cells[0].Fill);
        AssertPictures(source, result.Assets);
        Assert.Equal("原始 PNG", objects[2].AlternateText);
        Assert.Equal("原始 JPEG", objects[3].AlternateText);
    }

    private static WorksRichClipboard Sample()
    {
        string png = Convert.ToBase64String(WorksClipboard.ReadBgra32([12, 64, 110, 192], 1, 1, 4).Asset.Bytes.AsSpan());
        return WorksClipboard.ReadHtml($"""
            <h2 style="font-size: 16px; text-align: right"><b style="color: rgb(36,116,81)">浏览器</b> <a href="https://example.com">说明</a></h2>
            <table><tbody>
              <tr><td rowspan="2" colspan="2" style="background-color: #dfeee4">合并</td><td>0012</td></tr>
              <tr><td>=1+2</td></tr>
            </tbody></table>
            <p><img src="data:image/png;base64,{png}" alt="原始 PNG" width="24">
            <img src="data:image/jpeg;base64,{NativeRasterDecoderTests.ProgressiveRgb}" alt="原始 JPEG" width="24"></p>
            """);
    }

    private static void AssertPictures(WorksRichClipboard source, IReadOnlyDictionary<Guid, RasterAsset> actual)
    {
        Assert.Equal(2, source.Assets.Count);
        Assert.Equal(source.Assets.Count, actual.Count);
        foreach (var (id, asset) in source.Assets)
            Assert.True(actual[id].Bytes.AsSpan().SequenceEqual(asset.Bytes.AsSpan()));
    }
}
