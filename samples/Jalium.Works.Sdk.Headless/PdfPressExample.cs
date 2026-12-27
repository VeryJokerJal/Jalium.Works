using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;

internal static class PdfPressExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var blue = new SrgbColor(36, 72, 130);
        var orange = new SrgbColor(224, 104, 32);
        var options = new PdfPressOptions
        {
            Bleed = PdfBleed.Millimeters(3), MinimumImageDpi = 300,
            Inks = [new(blue, new CmykInk(.8, .52, .12, .04)), new(orange, SpotName: "Sun Orange")]
        };
        var page = new Slide(Guid.NewGuid(), "#FFFFFF", [
            new(Guid.NewGuid(), SlideObjectKind.Rectangle, new(24, 16, 64, 80), Fill: blue.Hex),
            new(Guid.NewGuid(), SlideObjectKind.Ellipse, new(106, 16, 64, 80), Fill: orange.Hex)
        ]);
        await using var session = PowerPointSdk.FromDocument(new(Guid.NewGuid(), [page], 200, 120));
        var revision = session.GetSnapshot().Revision;
        var proof = await session.PreparePressPdfAsync("Print proof", options, revision: revision, cancellationToken: token);
        if (proof.Report.Inks[0].Disposition != PdfInkDisposition.ProcessCmyk ||
            proof.Report.Inks[1].Disposition != PdfInkDisposition.Separation ||
            proof.Report.Pages[0].TrimWidth >= 200 || proof.Pdf.Revision != revision)
            throw new InvalidDataException("Press mapping or trim failed.");
        var alternate = await session.PreparePressPdfAsync("Screen proof", options with
        {
            SpotPolicy = PdfSpotPolicy.ConvertToSrgb
        }, revision: revision, cancellationToken: token);
        if (alternate.Report.Inks[1].Preview.Compare(orange).DeltaE76 != 0 ||
            !alternate.Report.Notices.Any(n => n.Code == "SPOT-SRGB"))
            throw new InvalidDataException("Missing alternate ink warning.");

        var sheet = Worksheet.Create("Proof");
        var cell = new Cell("Works", Style: new CellStyle(Fill: orange.Hex));
        var book = new WorkbookDocument(Guid.NewGuid(), [sheet with { Cells = sheet.Cells.Add(new(0, 0), cell) }]);
        var word = new TextDocument(Guid.NewGuid(),
            [new(Guid.NewGuid(), [new TextRun("Proof", new TextFormat(Color: orange.Hex))])], new PageSetup());
        foreach (var document in new OfficeDocument[] { book, word })
        {
            var snapshot = new DocumentSnapshot(0, document);
            if (!DocumentOutput.GetPressColorSamples(snapshot).Contains(orange))
                throw new InvalidDataException("Missing document swatch.");
            var print = await DocumentOutput.RenderPressPdfAsync(snapshot, "Proof", options, cancellationToken: token);
            if (print.Report.Inks[1].PaintCount < 1 || print.Pdf.PageCount != 1)
                throw new InvalidDataException($"No spot paint on {document.Kind}.");
        }
        Console.WriteLine("WORKS_PRESS_PDF_OK");
    }
}
