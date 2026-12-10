using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Word;

internal static class WordDocumentHtmlExample
{
    internal static async Task<int> RunAsync(string? directory, CancellationToken token)
    {
        await VerifyLegacyInputAsync(token);
        const string page = """
            <!doctype html><html><head><meta charset="utf-8">
            <style>.title { font-family:Georgia; color:#194B58; font-size:28pt; }
            .lead { color:#344F5A; font-size:13pt; margin-bottom:18pt; }
            .amount { background-color:#EBF4EF; }
            </style></head><body>
            <h1 class="title" id="Plan">Harbour operations</h1>
            <p class="lead">秋季项目 · Coastal maintenance and ferry coordination</p>
            <p>Start with the <a href="#Plan">operations plan</a> and review the <strong>budget milestones</strong> with the harbour team.</p>
            <ol start="4"><li>Confirm the inspection dates</li><li>Release the maintenance budget</li></ol>
            <table>
            <colgroup><col style="width:170pt"><col style="width:110pt"><col style="width:110pt"></colgroup>
            <tr><th colspan="2" class="amount">Work stream</th><th class="amount">Allocation</th></tr>
            <tr><td rowspan="2">Ferry terminals</td><td>Inspection</td><td>€12,500</td></tr>
            <tr><td>Maintenance</td><td>€28,000</td></tr>
            </table>
            </body></html>
            """;

        if (directory is not null) Directory.CreateDirectory(directory);
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(page));
        await using var session = await WordSdk.OpenAsync(source, new("renamed-source.data"), token);
        if (session.SourceFormat != DocumentFormat.Html || session.Compatibility.Length != 0)
            throw new InvalidDataException("HTML file recognition, styles or content projection failed.");
        var edit = WordSdk.PreviewReplace(session, new("€28,000"), "€27,500");
        if (!WordSdk.ApplyReplace(session, edit).Changed)
            throw new InvalidDataException("The table imported from HTML could not be edited.");
        foreach (var format in new[] { DocumentFormat.Html, DocumentFormat.Docx, DocumentFormat.Works })
        {
            string name = "harbour-operations" + DocumentStore.Extension(format);
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, cancellationToken: token);
            if (directory is not null) await File.WriteAllBytesAsync(Path.Combine(directory, name), stream.ToArray(), token);
            stream.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(stream, new(name), token);
            var actual = WordSdk.GetDocument(reopened);
            if (!actual.Paragraphs.Any(paragraph => paragraph.Text.Contains("秋季项目", StringComparison.Ordinal)) ||
                !actual.Paragraphs.SelectMany(paragraph => paragraph.Links).Any(link => link.Kind == TextLinkKind.Bookmark && link.Target == "Plan") ||
                !TextNumbering.Resolve(actual).Values.Any(marker => marker.Text == "4.") ||
                !actual.Tables.SelectMany(table => table.Rows).SelectMany(row => row.Cells)
                    .SelectMany(cell => cell.Paragraphs).Any(paragraph => paragraph.Text == "€27,500") ||
                actual.Tables.Length != 1 || actual.Tables[0].VerticalMerges.Length != 1)
                throw new InvalidDataException($"The {format} round-trip changed content or structure.");
            if (format == DocumentFormat.Html && reopened.Compatibility.Length != 0)
                throw new InvalidDataException("The exported HTML produced a compatibility notice on reopening.");
        }
        var preview = await WordSdk.OpenPagePreviewAsync(session, cancellationToken: token);
        if (preview.PageCount != 1) throw new InvalidDataException("The imported HTML did not paginate as a readable Word document.");
        Console.WriteLine("WORD_HTML_ROUNDTRIP_OK");
        return 0;
    }

    private static async Task VerifyLegacyInputAsync(CancellationToken token)
    {
        const string legacy = """
            <html><meta charset=gb2312><p>港口 €27,500
            <img alt="Permit mark" src="data:image/gif;base64,R0lGODdhNQAbAHcAACH+GlNvZnR3YXJlOiBNaWNyb3NvZnQgT2ZmaWNlACwAAAAANQAbAID///8BAgMCJISPqcvtD6OctNqLs968+w+G4kiW5omm6sq27gvH8kzX9o3nBQA7">
            </p></html>
            """;
        using var source = new MemoryStream(CodePagesEncodingProvider.Instance.GetEncoding(936)!.GetBytes(legacy));
        await using var session = await WordSdk.OpenAsync(source, new("legacy.htm"), token);
        var document = WordSdk.GetDocument(session);
        if (!document.Paragraphs[0].Text.Contains("港口 €27,500", StringComparison.Ordinal) ||
            document.Assets.Count != 1 || document.Assets.Values.Single().Format != RasterFormat.Png)
            throw new InvalidDataException("Legacy HTML encoding or GIF conversion failed.");
    }
}
