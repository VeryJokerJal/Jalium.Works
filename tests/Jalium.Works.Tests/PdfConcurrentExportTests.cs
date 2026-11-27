using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;

namespace Jalium.Works.Tests;

public sealed class PdfConcurrentExportTests
{
    [Fact]
    public async Task SimultaneousPdfAndPngExportsKeepEachPdfSearchable()
    {
        var pages = Enumerable.Range(1, 24).Select(number =>
        {
            string label = $"Parallel export {number:D2}";
            var document = new TextDocument(Guid.NewGuid(), [TextParagraph.Create(label)], new PageSetup());
            return (label, snapshot: new DocumentSnapshot(0, document));
        }).ToArray();

        var pngs = pages.Take(4).Select(async page =>
        {
            using var stream = new MemoryStream();
            var receipt = await DocumentOutput.RenderPagePngAsync(page.snapshot, stream, new PngPageOptions(Dpi: 72));
            Assert.Equal(1, receipt.PageNumber);
        }).ToArray();
        var pdfs = pages.Select(page => DocumentOutput.RenderPdfAsync(page.snapshot, page.label)).ToArray();
        await Task.WhenAll(Task.WhenAll(pdfs), Task.WhenAll(pngs));

        for (int index = 0; index < pages.Length; index++)
        {
            var exported = await pdfs[index];
            var text = await DocumentOutput.ReadPdfTextAsync(exported.Bytes.ToImmutableArray(), 1);
            Assert.Contains(pages[index].label, text);
        }
    }

    [Fact]
    public async Task PngDestinationCanStartAPdfExportWhileReceivingImageData()
    {
        const string label = "Reentrant fixed layout export";
        var document = new TextDocument(Guid.NewGuid(), [TextParagraph.Create(label)], new PageSetup());
        var snapshot = new DocumentSnapshot(0, document);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var output = new ReentrantPngStream(async token =>
        {
            var pdf = await DocumentOutput.RenderPdfAsync(snapshot, label, token);
            return await DocumentOutput.ReadPdfTextAsync(pdf.Bytes.ToImmutableArray(), 1, token);
        });

        var png = await DocumentOutput.RenderPagePngAsync(snapshot, output, new PngPageOptions(Dpi: 72), timeout.Token);

        Assert.Equal(1, png.PageNumber);
        Assert.Contains(label, output.ExtractedText);
    }

    private sealed class ReentrantPngStream(Func<CancellationToken, Task<string>> readPdf) : MemoryStream
    {
        internal string ExtractedText { get; private set; } = "";

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (ExtractedText.Length == 0 && buffer.Length == 8 && buffer.Span[4..].SequenceEqual("IDAT"u8))
                ExtractedText = await readPdf(cancellationToken);
            await base.WriteAsync(buffer, cancellationToken);
        }
    }
}
