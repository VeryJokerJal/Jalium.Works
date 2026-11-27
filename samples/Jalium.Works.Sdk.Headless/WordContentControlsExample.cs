using System.Collections.Immutable;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;

internal static class WordContentControlsExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var heading = TextParagraph.Create("Site inspection", ParagraphRole.Heading);
        var client = TextParagraph.Create("Site: ");
        var mirror = TextParagraph.Create("Site on report: ");
        var date = TextParagraph.Create("Inspection date: ");
        var result = TextParagraph.Create("Result: ");
        var readiness = TextParagraph.Create("Documentation: ");
        var signature = TextParagraph.Create("Reviewed by: ");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(),
            [heading, client, mirror, date, result, readiness, signature], new PageSetup(420, 330, 42, 44, 42, 44)));
        Guid store = Guid.NewGuid();
        var binding = new TextControlBinding(store, "/inspection/site");
        WordSdk.SetCustomXmlItem(session, new(store, "<inspection><site>West workshop</site></inspection>"));
        var site = new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText, "Inspection site", "site")
        {
            Text = "West workshop", Binding = binding, Required = true, Placeholder = "Enter inspection site"
        };
        WordSdk.SetContentControl(session, client.Id, site, client.Text.Length);
        WordSdk.SetContentControl(session, mirror.Id, site with { Id = Guid.NewGuid(), Title = "Report site", Lock = TextControlLock.Control }, mirror.Text.Length);
        WordSdk.SetContentControl(session, date.Id, new TextContentControl(Guid.NewGuid(), TextControlKind.Date, "Inspection date")
        { Date = new DateOnly(2026, 11, 27), DateFormat = "yyyy-MM-dd" }, date.Text.Length);
        WordSdk.SetContentControl(session, result.Id, new TextContentControl(Guid.NewGuid(), TextControlKind.DropDown, "Inspection result")
        { Text = "pass", Choices = [new("Accepted", "pass"), new("Follow up", "follow")] }, result.Text.Length);
        WordSdk.SetContentControl(session, readiness.Id, new TextContentControl(Guid.NewGuid(), TextControlKind.CheckBox, "Documentation attached")
        { Checked = true }, readiness.Text.Length);
        WordSdk.SetContentControl(session, signature.Id, new TextContentControl(Guid.NewGuid(), TextControlKind.PlainText, "Reviewer")
        { Required = true, Placeholder = "Enter reviewer name" }, signature.Text.Length);
        WordSdk.SetContentControl(session, client.Id, site with { Text = "North workshop" }, expectedRevision: session.GetSnapshot().Revision);

        foreach (var format in new[] { DocumentFormat.Docx, DocumentFormat.Works })
        {
            string path = Path.Combine(directory, "site-inspection" + DocumentStore.Extension(format));
            await using (var file = File.Create(path)) await session.SaveCopyAsync(file, format, cancellationToken: token);
            await using var reopened = await WordSdk.OpenAsync(path, token);
            var doc = WordSdk.GetDocument(reopened);
            var controls = doc.Paragraphs.SelectMany(paragraph => paragraph.Runs).Select(run => run.ContentControl).OfType<TextContentControl>().ToArray();
            if (controls.Length != 6 || controls[0].Text != "North workshop" || controls[1].Text != controls[0].Text ||
                controls[0].Binding != binding || XElement.Parse(doc.CustomXmlItems.Single().Xml).Value != "North workshop" ||
                WordSdk.GetUnfilledRequiredControls(reopened).Single().Placeholder != "Enter reviewer name")
                throw new InvalidDataException($"The {format} form data did not survive reopening.");
        }
        var pdf = await DocumentOutput.RenderPdfAsync(session.GetSnapshot(), "Site inspection", token);
        var text = await DocumentOutput.ReadPdfTextAsync(ImmutableArray.Create(pdf.Bytes), 1, token);
        if (pdf.PageCount != 1 || !text.Contains("North workshop", StringComparison.Ordinal))
            throw new InvalidDataException("The output did not contain the bound inspection controls.");
        await File.WriteAllBytesAsync(Path.Combine(directory, "site-inspection.pdf"), pdf.Bytes, token);
        await using (var png = File.Create(Path.Combine(directory, "site-inspection.png")))
            await session.RenderPagePngAsync(png, new PngPageOptions(PageNumber: 1, Dpi: 144), cancellationToken: token);
        Console.WriteLine("WORD_CONTENT_CONTROLS_OK");
        return 0;
    }
}
