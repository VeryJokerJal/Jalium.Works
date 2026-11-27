using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;

internal static class TextPictureExample
{
    internal static async Task RunAsync(CancellationToken token)
    {
        var (document, insert, asset) = Create();
        await using var session = WordSdk.FromDocument(document);
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "sdk-sample", [insert]));
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, DocumentFormat.Docx, cancellationToken: token);
        saved.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions("image-review.docx"), token);
        Verify(reopened, insert.Picture, asset);

        using var pdf = new MemoryStream();
        await reopened.ExportAsync(pdf, "Illustration review", cancellationToken: token);
        using var parsed = UglyToad.PdfPig.PdfDocument.Open(pdf.ToArray());
        if (parsed.NumberOfPages != 1 || parsed.GetPage(1).GetImages().Count() != 1)
            throw new InvalidDataException("The inline image was not placed on the exported page.");
        Console.WriteLine("Reopened a cropped DOCX picture and verified its original bytes and PDF placement.");
        await VerifyFloatingPictureAsync(asset, token);
    }

    private static async Task VerifyFloatingPictureAsync(RasterAsset asset, CancellationToken token)
    {
        var paragraph = TextParagraph.Create("Floating illustration with the text below its border.");
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup(320, 300, 36, 36, 36, 36));
        var anchor = new TextPictureAnchor(TextPictureHorizontalReference.Page, TextPictureVerticalReference.Page,
            X: 42, Y: 36, Wrap: TextPictureWrap.TopAndBottom, DistanceBottom: 8, Locked: true);
        var picture = new TextPicture(Guid.NewGuid(), asset.Id, 120, 72, AlternateText: "Anchored review illustration") { Anchor = anchor };
        await using var session = WordSdk.FromDocument(document);
        var edit = new SetParagraphPicture(paragraph.Id, picture, 0, asset);
        session.ApplyCommands(new(session.DocumentId, 0, Guid.NewGuid(), "sdk-sample", [edit]));
        using var saved = new MemoryStream();
        await session.SaveCopyAsync(saved, DocumentFormat.Docx, cancellationToken: token);
        saved.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions("floating-illustration.docx"), token);
        if (WordSdk.GetDocument(reopened).Paragraphs[0].Runs[0].Picture != picture)
            throw new InvalidDataException("The floating DOCX picture changed its anchor or original object identity.");

        using var pdf = new MemoryStream();
        await reopened.ExportAsync(pdf, "Floating illustration", cancellationToken: token);
        using var parsed = UglyToad.PdfPig.PdfDocument.Open(pdf.ToArray());
        var page = parsed.GetPage(1);
        var bounds = page.GetImages().Single().BoundingBox;
        var firstWord = page.GetWords().First(word => word.Text == "Floating");
        if (parsed.NumberOfPages != 1 || Math.Abs(bounds.Left - 42) > .5 || Math.Abs(bounds.Top - 264) > .5 ||
            firstWord.BoundingBox.Top > bounds.Bottom - 7)
            throw new InvalidDataException("The reopened floating DOCX image and text did not share the expected fixed-page geometry.");
        Console.WriteLine("Reopened a floating DOCX picture and verified its anchor and PDF wrapping.");
    }

    internal static async Task RunRemoteAsync(WorksDocumentClient client, CancellationToken token)
    {
        var (document, insert, asset) = Create();
        await using var session = WordSdk.FromDocument(document);
        using var source = new MemoryStream();
        await session.SaveCopyAsync(source, DocumentFormat.Docx, cancellationToken: token);
        source.Position = 0;
        var imported = await client.ImportAsync(source, "image-review.docx", Guid.NewGuid(), token);
        var revision = await client.ApplyCommandsAsync(imported.Id, new RemoteApplyRequest(imported.CurrentVersion.Revision, Guid.NewGuid(), [insert]), token);
        using var saved = new MemoryStream();
        await client.DownloadAsync(imported.Id, saved, revision.Revision, token);
        saved.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(saved, new WorksOpenOptions(revision.Name, ReadOnly: true), token);
        Verify(reopened, insert.Picture, asset);
        Console.WriteLine("Committed an inline picture and its original asset through the revision API.");
    }

    private static (TextDocument Document, SetParagraphPicture Insert, RasterAsset Asset) Create()
    {
        using var surface = SKSurface.Create(new SKImageInfo(40, 24));
        surface.Canvas.Clear(new SKColor(38, 100, 73));
        using var picture = surface.Snapshot();
        using var png = picture.Encode(SKEncodedImageFormat.Png, 100);
        var asset = RasterAsset.Read(png.ToArray());
        var paragraph = TextParagraph.Create("Cover before and after illustration");
        var document = new TextDocument(Guid.NewGuid(), [paragraph], new PageSetup());
        var objectModel = new TextPicture(Guid.NewGuid(), asset.Id, 140, 84, new(.12, .08, .05, .09), 12, "Review illustration");
        return (document, new SetParagraphPicture(paragraph.Id, objectModel, 13, asset), asset);
    }

    private static void Verify(WorksSession reopened, TextPicture picture, RasterAsset asset)
    {
        var document = WordSdk.GetDocument(reopened);
        var runs = document.Paragraphs[0].Runs;
        if (runs.Length != 3 || runs[0].Text != "Cover before " || runs[1].Picture != picture ||
            runs[2].Text != "and after illustration" || !document.Assets[asset.Id].Bytes.AsSpan().SequenceEqual(asset.Bytes.AsSpan()))
            throw new InvalidDataException("The saved inline picture changed position, crop, alternative text or image asset.");
    }
}
