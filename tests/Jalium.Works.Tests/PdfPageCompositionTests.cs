using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using PdfFile = PdfSharp.Pdf.PdfDocument;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class PdfPageCompositionTests
{
    [Fact]
    public async Task MergeAndExtractKeepSearchableTextAndApplyPageGeometry()
    {
        var invoice = await MakePage("Invoice 1971");
        var appendix = await MakePage("Appendix 1972");
        var result = await WorksSdk.ComposePdfPagesAsync([invoice, appendix],
            [new(1, 1, 1, new PdfCrop(15, 20, 15, 20)), new(0, 1)], "Delivery");

        Assert.Equal(2, result.PageCount);
        Assert.False(result.Compatibility.RequiresConfirmation);
        var hit = Assert.Single(await DocumentOutput.FindPdfAsync(result.Document.Bytes, "Invoice"));
        Assert.Equal(2, hit.PageNumber);
        Assert.Contains("Appendix 1972", await DocumentOutput.ReadPdfTextAsync(result.Document.Bytes, 1));
        using var stream = new MemoryStream(result.Document.Bytes.ToArray());
        using var file = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        var page = file.Pages[0];
        Assert.Equal(90, page.Rotate);
        Assert.Equal(page.MediaBoxReadOnly.Width - 30, page.EffectiveCropBoxReadOnly.Width, 2);
        Assert.Equal(page.MediaBoxReadOnly.Height - 40, page.EffectiveCropBoxReadOnly.Height, 2);

        var extracted = await WorksSdk.ComposePdfPagesAsync([result.Document], [new(0, 2)], "Invoice");
        Assert.Equal(1, extracted.PageCount);
        Assert.Contains("Invoice", await DocumentOutput.ReadPdfTextAsync(extracted.Document.Bytes, 1));
    }

    [Fact]
    public async Task ReorderRetainsBookmarkAndLinkTargetsAndExtractionRequiresAcknowledgement()
    {
        using var generated = new PdfFile();
        var cover = generated.AddPage();
        var body = generated.AddPage();
        generated.Outlines.Add("Body", body);
        cover.AddDocumentLink(new PdfRectangle(new XPoint(10, 10), new XPoint(80, 30)), 2);
        using var original = new MemoryStream();
        generated.Save(original, false);
        var model = new PdfModel(Guid.NewGuid(), ImmutableArray.Create(original.ToArray()));

        var result = await WorksSdk.ComposePdfPagesAsync([model], [new(0, 2), new(0, 1)], "Ordered");
        using var stream = new MemoryStream(result.Document.Bytes.ToArray());
        using var reordered = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        Assert.Same(reordered.Pages[0], reordered.Outlines[0].DestinationPage);
        var reference = PdfSharp.Pdf.Advanced.PdfInternals.GetReference(reordered.Pages[0]);
        Assert.NotNull(reference);
        var annotations = reordered.Pages[1].Elements.GetArray("/Annots");
        Assert.NotNull(annotations);
        var annotation = annotations.Elements.GetDictionary(0);
        Assert.NotNull(annotation);
        var destination = annotation.Elements.GetArray("/Dest");
        Assert.NotNull(destination);
        var destinationReference = destination.Elements.GetReference(0);
        Assert.NotNull(destinationReference);
        Assert.Equal(reference.ObjectID, destinationReference.ObjectID);

        var blocked = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.ComposePdfPagesAsync([model], [new(0, 1)], "Excerpt"));
        Assert.Equal("EXPORT_LOSS_BLOCKED", blocked.Diagnostic.Code);
        Assert.Contains(blocked.Notices, notice => notice.Code == "PDF-NAVIGATION");
        Assert.Contains(blocked.Notices, notice => notice.Code == "PDF-ANNOTATIONS");
        var excerpt = await WorksSdk.ComposePdfPagesAsync([model], [new(0, 1)], "Excerpt", allowLoss: true);
        Assert.Equal(1, excerpt.PageCount);
        Assert.True(excerpt.Compatibility.RequiresConfirmation);
        Assert.True(model.Bytes.AsSpan().SequenceEqual(original.ToArray()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ComposedPageRotationKeepsLogicalSpacesAndRealLineBreaks(int turns)
    {
        const string text = "Appendix 1972\nWide W remains on this line";
        var source = await MakePage(text);
        var composed = await WorksSdk.ComposePdfPagesAsync([source],
            [new(0, 1, turns, new PdfCrop(15, 20, 15, 20))], "Rotated appendix");
        Assert.Equal(text, (await DocumentOutput.ReadPdfTextAsync(composed.Document.Bytes, 1)).ReplaceLineEndings("\n"));
        var hit = Assert.Single(await DocumentOutput.FindPdfAsync(composed.Document.Bytes, "Appendix 1972"));
        Assert.Equal(1, hit.PageNumber);
    }

    [Fact]
    public async Task InvalidPlansFailBeforeProducingAnArtifact()
    {
        var source = await MakePage("Reference page");
        var duplicate = await Assert.ThrowsAsync<WorksSdkException>(() =>
            WorksSdk.ComposePdfPagesAsync([source], [new(0, 1), new(0, 1)], "Duplicate"));
        Assert.Equal("INVALID_ARGUMENT", duplicate.Diagnostic.Code);
        var crop = await Assert.ThrowsAsync<WorksSdkException>(() =>
            WorksSdk.ComposePdfPagesAsync([source], [new(0, 1, 0, new PdfCrop(1_000, 0, 1_000, 0))], "Crop"));
        Assert.Equal("INVALID_ARGUMENT", crop.Diagnostic.Code);
    }

    private static async Task<PdfModel> MakePage(string text)
    {
        var document = new TextDocument(Guid.NewGuid(), [TextParagraph.Create(text)], new PageSetup());
        var artifact = await DocumentOutput.RenderPdfAsync(new(0, document), text);
        return new PdfModel(Guid.NewGuid(), ImmutableArray.Create(artifact.Bytes));
    }
}
