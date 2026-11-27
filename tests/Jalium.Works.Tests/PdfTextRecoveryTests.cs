using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using SkiaSharp;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class PdfTextRecoveryTests
{
    [Fact]
    public async Task ReordersVisibleTextPreservesSourceSectionsAndReopensEditableWord()
    {
        var source = CreateSource();
        await using var input = PdfSdk.FromDocument(source);
        var progress = new CheckProgress();
        var result = await PdfSdk.RecoverTextAsync(input, new(1, 3), progress);
        Assert.Equal(3, result.SourcePageCount);
        Assert.Equal(new[] { 1, 2, 3 }, progress.Pages);
        Assert.Equal(PdfTextRecoveryOrder.Geometric, result.Pages[0].ReadingOrder);
        Assert.Equal(PdfTextRecoveryOrder.NoText, result.Pages[1].ReadingOrder);
        Assert.Equal(1, result.Pages[1].OmittedImages);
        Assert.Contains(result.Notices, notice => notice is { Code: "PDF_RECOVERY_NO_TEXT", Location: "/pages/2" });
        Assert.Contains(result.Notices, notice => notice.Code == "PDF_TEXT_RECOVERY_REFLOW");
        var document = Assert.IsType<TextDocument>(result.Document);
        Assert.Equal(2, document.SectionBreaks.Length);
        Assert.Equal(380, document.Page.Width);
        Assert.Equal(240, document.GetSectionLayouts()[2].Page.Width);
        Assert.Equal("Quarterly report", document.Paragraphs[0].Text);
        Assert.Equal(ParagraphRole.Heading, document.Paragraphs[0].Role);
        Assert.Contains(document.Paragraphs, paragraph => paragraph.Text.Contains("Read the next sentence", StringComparison.Ordinal));
        Assert.Equal("Appendix evidence", document.Paragraphs[^1].Text);

        await using var word = WordSdk.FromDocument(document);
        using var docx = new MemoryStream();
        await word.SaveCopyAsync(docx, WorksFormat.Docx);
        docx.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(docx, new WorksOpenOptions("Recovery.docx"));
        var native = WordSdk.GetDocument(reopened);
        Assert.Equal(document.Paragraphs.Select(paragraph => paragraph.Text), native.Paragraphs.Select(paragraph => paragraph.Text));
        Assert.Equal(3, native.GetSectionLayouts().Length);
        var first = native.Paragraphs[0];
        reopened.ApplyCommands(new(reopened.DocumentId, reopened.GetSnapshot().Revision, Guid.NewGuid(), "proof",
            [new ReplaceParagraphs(native.Paragraphs.SetItem(0,
                first with { Runs = [new TextRun("Edited quarter", first.Runs[0].Format)] }))]));
        Assert.Equal("Edited quarter", WordSdk.GetDocument(reopened).Paragraphs[0].Text);
        using var savedSource = new MemoryStream();
        await input.SaveCopyAsync(savedSource, WorksFormat.Pdf);
        Assert.True(source.Bytes.AsSpan().SequenceEqual(savedSource.ToArray()));
    }

    [Fact]
    public async Task RestrictsPageRangesAndLeavesImageOnlyPagesWithoutEditableContent()
    {
        await using var input = PdfSdk.FromDocument(CreateSource());
        var imageOnly = await PdfSdk.RecoverTextAsync(input, new(2, 2));
        Assert.Null(imageOnly.Document);
        Assert.Equal(2, Assert.Single(imageOnly.Pages).PageNumber);
        Assert.Equal(0, imageOnly.Pages[0].ParagraphCount);
        var selected = await PdfSdk.RecoverTextAsync(input, new(3, 3));
        Assert.Equal(3, Assert.Single(selected.Pages).PageNumber);
        Assert.Equal(240, selected.Document!.Page.Width);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => PdfSdk.RecoverTextAsync(input, new(3, 4)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PdfSdk.RecoverTextAsync(input, cancellationToken: new(true)));
        var pinned = await DocumentOutput.RecoverPdfTextAsync(new(12, CreateSource()), new(3, 3));
        Assert.Equal(12, pinned.SourceRevision);
    }

    [Fact]
    public async Task RequiresAuthenticatedExtractionRightsBeforeRecoveringProtectedText()
    {
        await using var original = PdfSdk.FromDocument(CreateSource());
        var encrypted = await PdfSdk.ProtectCopyAsync(original, "case-reader".AsMemory(), "case-owner".AsMemory(),
            new(PdfEncryptionAlgorithm.Aes128, AllowExtraction: false));
        await using var source = PdfSdk.FromDocument(encrypted);
        Assert.Equal(PdfAccessError.PasswordRequired,
            (await Assert.ThrowsAsync<PdfAccessException>(() => PdfSdk.RecoverTextAsync(source))).Error);
        using var user = await PdfSdk.AuthorizeAsync(source, "case-reader".AsMemory());
        Assert.Equal(PdfAccessError.PermissionDenied,
            (await Assert.ThrowsAsync<PdfAccessException>(() => user.RecoverTextAsync())).Error);
        using var owner = await PdfSdk.AuthorizeAsync(source, "case-owner".AsMemory());
        Assert.Equal("Appendix evidence", (await owner.RecoverTextAsync(new(3, 3))).Document!.Paragraphs[0].Text);
    }

    private static PdfDocument CreateSource()
    {
        using var output = new MemoryStream();
        using var pdf = SKDocument.CreatePdf(output);
        using var paint = new SKPaint { Color = SKColors.Black };
        using var type = SKTypeface.FromFamilyName("sans-serif");
        using var body = new SKFont(type, 12);
        using var title = new SKFont(type, 25);
        var canvas = pdf.BeginPage(380, 280);
        canvas.DrawText("Read the next sentence for details.", 32, 98, SKTextAlign.Left, body, paint);
        canvas.DrawText("The line above was drawn later.", 32, 112, SKTextAlign.Left, body, paint);
        canvas.DrawText("Quarterly report", 32, 46, SKTextAlign.Left, title, paint);
        pdf.EndPage();
        using var image = new SKBitmap(8, 8);
        image.Erase(SKColors.CornflowerBlue);
        pdf.BeginPage(300, 240).DrawBitmap(image, SKRect.Create(12, 12, 276, 216));
        pdf.EndPage();
        pdf.BeginPage(240, 280).DrawText("Appendix evidence", 25, 42, SKTextAlign.Left, body, paint);
        pdf.EndPage();
        pdf.Close();
        return new PdfDocument(Guid.NewGuid(), ImmutableArray.Create(output.ToArray()));
    }

    private sealed class CheckProgress : IProgress<int>
    {
        internal List<int> Pages { get; } = [];
        public void Report(int value) => Pages.Add(value);
    }
}
