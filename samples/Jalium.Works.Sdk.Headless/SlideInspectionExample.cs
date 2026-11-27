using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using SkiaSharp;

internal static class SlideInspectionExample
{
    internal static async Task VerifyAsync(CancellationToken token)
    {
        var retained = Picture(SKColors.DarkGreen);
        var unused = Picture(SKColors.Orange);
        var art = new SlideObject(Guid.NewGuid(), SlideObjectKind.Image, new(-8, 26, 50, 36), AssetId: retained.Id)
            { ClickAction = new(SlideActionKind.External, Address: "https://example.org/") };
        const string missing = "JaliumWorks-Missing-Sample-Font";
        var text = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(90, 26, 300, 86), "Inspection sample")
            { TextBox = new(LatinFont: missing) };
        var deck = new PresentationDocument(Guid.NewGuid(), [new Slide(Guid.NewGuid(), "#FFFFFF", [art, text])])
            { Assets = ImmutableDictionary<Guid, RasterAsset>.Empty.Add(retained.Id, retained).Add(unused.Id, unused) };
        await using var session = PowerPointSdk.FromDocument(deck);
        var inspection = await PowerPointSdk.InspectAsync(session, cancellationToken: token);
        var cleanup = inspection.PreviewCleanup(SlideCleanupOperations.FitObjects | SlideCleanupOperations.RemoveExternalActions |
            SlideCleanupOperations.RemoveUnusedImages);
        if (!inspection.DiagnosticsComplete || !cleanup.CanApply || cleanup.Changes.Length != 3 ||
            !inspection.Findings.Any(item => item.Resolution is { HorizontalDpi: < 150 }) ||
            !inspection.Findings.Any(item => item.Font?.RequestedFamily == missing &&
                item.Font.Issues.HasFlag(FixedPageFontIssue.RequestedFamilyMissing)))
            throw new InvalidDataException("Inspection did not report the actual font substitution, photo DPI or complete cleanup plan.");

        var result = PowerPointSdk.ApplyCleanup(session, cleanup, Guid.NewGuid(), "sdk-sample");
        if (!result.Changed || !session.Undo() || !PowerPointSdk.GetDocument(session).Assets.ContainsKey(unused.Id) || !session.Redo())
            throw new InvalidDataException("The previewed presentation cleanup did not commit as one undoable edit.");

        foreach (var (format, name) in new[] { (DocumentFormat.Pptx, "review.pptx"), (DocumentFormat.Works, "review.jwork") })
        {
            using var stream = new MemoryStream();
            await session.SaveCopyAsync(stream, format, cancellationToken: token);
            stream.Position = 0;
            await using var reopened = await PowerPointSdk.OpenAsync(stream, new WorksOpenOptions(name), token);
            var saved = PowerPointSdk.GetDocument(reopened);
            if (saved.Slides[0].Objects[0] is not { AssetId: { } assetId, Bounds.X: 0, ClickAction: null } ||
                assetId != retained.Id || saved.Assets.Count != 1 || !saved.Assets.ContainsKey(retained.Id))
                throw new InvalidDataException($"The cleaned presentation changed the referenced picture or restored the removed link in {name}.");
        }
        Console.WriteLine("Inspected actual slide fonts and picture DPI, then reopened an undoable cleanup in PPTX and JWORK.");
    }

    private static RasterAsset Picture(SKColor color)
    {
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(color);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return RasterAsset.Read(encoded.ToArray());
    }
}
