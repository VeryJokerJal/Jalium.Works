using System.Collections.Immutable;
using System.Security.Cryptography;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;

internal static class PdfTaggedExample
{
    internal static async Task<int> VerifyAsync(string directory, CancellationToken cancellationToken)
    {
        var validator = PdfValidationOptions.FromEnvironment() ?? throw new InvalidOperationException("Set JALIUM_WORKS_VERAPDF_JAR.");
        string destination = Path.GetFullPath(directory);
        Directory.CreateDirectory(destination);
        var document = CreateDocument();
        await using var word = WordSdk.FromDocument(document);
        await word.SaveAsync(Path.Combine(destination, "Reading-order.docx"), cancellationToken: cancellationToken);
        string path = Path.Combine(destination, "Reading-order.pdf");
        var result = await PdfSdk.ExportTaggedAsync(word, "Operations & access", path, "en-US", validator, cancellationToken: cancellationToken);
        if (result.Path != path || result.PageCount < 2 || !result.Validation.IsCompliant)
            throw new InvalidDataException($"Tagged PDF did not pass: {string.Join(", ", result.Validation.Failures.Select(failure => failure.Clause + " " + failure.Description))}");
        string hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(path, cancellationToken))).ToLowerInvariant();
        await using var pdf = await PdfSdk.OpenAsync(path, cancellationToken);
        var checkedAgain = await PdfSdk.ValidateConformanceAsync(pdf, PdfValidationProfile.PdfUa1, validator, cancellationToken: cancellationToken);
        var nativeText = await PdfSdk.SearchTextAsync(pdf, "Verification table", cancellationToken: cancellationToken);
        if (!checkedAgain.IsCompliant || checkedAgain.Sha256 != hash || result.Validation.Sha256 != hash || nativeText.Hits is not [{ Count: 1 }])
            throw new InvalidDataException("The exported PDF does not retain its validated bytes or searchable text.");
        var regular = await DocumentOutput.RenderPdfAsync(word.GetSnapshot(), "Operations & access", cancellationToken);
        var regularText = await DocumentOutput.SearchPdfTextAsync([.. regular.Bytes], "Verification table", cancellationToken);
        if (regular.PageCount != result.PageCount || regularText.Hits is not [var plainHit] ||
            plainHit.PageNumber != nativeText.Hits[0].PageNumber ||
            !plainHit.Occurrences[0].Bounds.SequenceEqual(nativeText.Hits[0].Occurrences[0].Bounds))
            throw new InvalidDataException("The tagged output changed the table location or page layout.");
        using (var stream = File.OpenRead(path))
        using (var tagged = PdfReader.Open(stream, PdfDocumentOpenMode.Modify))
        {
            var catalog = tagged.Internals.Catalog;
            var documentTag = catalog.Elements.GetDictionary("/StructTreeRoot")!.Elements.GetDictionary("/K")!;
            var children = Children(documentTag).ToArray();
            if (catalog.Language != "en-US" || !children.Select(Role).SequenceEqual(new[] { "/H1", "/P", "/H2", "/L", "/Table", "/Figure" }))
                throw new InvalidDataException("PDF tags must retain the document's semantic reading order.");
            var paragraphPages = Children(children[1]).Select(child => child.Elements.GetReference("/Pg")!.ObjectID).Distinct().Count();
            var tableRows = Children(children[4]).ToArray();
            var headers = Children(tableRows[0]).ToArray();
            if (paragraphPages < 2 || Children(children[3]).Count() != 2 || headers.Length != 2 ||
                headers.Any(header => Role(header) != "/TH" || header.Elements.GetDictionary("/A")!.Elements.GetName("/Scope") != "/Column") ||
                children[5].Elements.GetString("/Alt") != "A teal bar followed by an amber bar")
                throw new InvalidDataException("Pagination, list items, table headers, or the figure alternative text were lost.");
        }
        await checkedAgain.SaveAsync(Path.Combine(destination, "Reading-order.validation.json"), cancellationToken: cancellationToken);
        Console.WriteLine("PDF_TAGGED_OK");
        return 0;
    }

    private static IEnumerable<PdfDictionary> Children(PdfDictionary parent)
    {
        var items = parent.Elements.GetArray("/K")!.Elements;
        for (int index = 0; index < items.Count; index++)
            yield return items.GetDictionary(index)!;
    }

    private static string Role(PdfDictionary node) => node.Elements.GetName("/S");

    private static TextDocument CreateDocument()
    {
        var title = TextParagraph.Create("Operations & access", ParagraphRole.Title);
        var body = TextParagraph.Create(string.Join(' ', Enumerable.Repeat("A continued paragraph follows the same logical reading order across page boundaries.", 34)));
        var heading = TextParagraph.Create("Checklist", ParagraphRole.Subheading);
        var style = TextListStyle.Create(TextListFormat.Decimal);
        var list = new TextListInstance(Guid.NewGuid(), style.Id, []);
        var first = TextParagraph.Create("Inspect the reference sample.") with { Numbering = new(list.Id, 0) };
        var last = TextParagraph.Create("Record the measured result.") with { Numbering = new(list.Id, 0) };
        var table = new TextTable(Guid.NewGuid(), last.Id, [130d, 130d],
        [
            new(Guid.NewGuid(), [Cell("Verification table"), Cell("Reading")], Header: true),
            new(Guid.NewGuid(), [Cell("Sample one"), Cell("Accepted")])
        ]);
        using var surface = SKSurface.Create(new SKImageInfo(80, 24));
        surface.Canvas.Clear(new SKColor(252, 250, 245));
        using var paint = new SKPaint { Color = new SKColor(38, 114, 108) };
        surface.Canvas.DrawRect(5, 5, 29, 14, paint);
        paint.Color = new SKColor(207, 139, 49);
        surface.Canvas.DrawRect(42, 5, 32, 14, paint);
        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(encoded.ToArray());
        var figure = new TextParagraph(Guid.NewGuid(), [TextRun.FromPicture(new TextPicture(Guid.NewGuid(), asset.Id, 100, 30,
            AlternateText: "A teal bar followed by an amber bar"))]);
        return new TextDocument(Guid.NewGuid(), [title, body, heading, first, last, figure], new PageSetup(420, 490, 38, 38, 38, 38))
        {
            ListStyles = [style], Lists = [list], Tables = [table], Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(asset.Id, asset)
        };

        static TextTableCell Cell(string value) => new(Guid.NewGuid(), [TextParagraph.Create(value)]);
    }
}
