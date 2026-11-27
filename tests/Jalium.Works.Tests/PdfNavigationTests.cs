using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;

namespace Jalium.Works.Tests;

public sealed class PdfNavigationTests
{
    [Fact]
    public async Task ReadsHierarchyNamedDestinationsAndRotatedVisibleCoordinates()
    {
        var document = NavigationDocument();
        Assert.True(NativePdfStructure.TryReadNavigation(document.Bytes.AsMemory(), out _, default));
        await using var session = PdfSdk.FromDocument(document);
        var navigation = await PdfSdk.ReadNavigationAsync(session, session.GetSnapshot().Revision);

        Assert.Collection(navigation.Outline,
            chapter =>
            {
                Assert.Equal("目录", chapter.Title);
                Assert.True(chapter.InitiallyExpanded);
                Assert.Equal(1, chapter.Destination?.PageNumber);
                var detail = Assert.Single(chapter.Children);
                Assert.Equal("Detail", detail.Title);
                Assert.Equal(new PdfPageDestination(2, 0.75, 0.25), detail.Destination);
            },
            external =>
            {
                Assert.Equal("External", external.Title);
                Assert.Null(external.Destination);
            },
            legacy =>
            {
                Assert.Equal("Legacy", legacy.Title);
                Assert.Equal(new PdfPageDestination(3), legacy.Destination);
            });

        Assert.Collection(navigation.NamedDestinations,
            detail => Assert.Equal(new PdfNamedDestination("Details", new PdfPageDestination(2, 0.75, 0.25)), detail),
            legacy => Assert.Equal(new PdfNamedDestination("Old", new PdfPageDestination(3)), legacy),
            appendix => Assert.Equal(new PdfNamedDestination("Section 3", new PdfPageDestination(3, Top: 0.2)), appendix));
    }

    [Theory]
    [InlineData("1.7", @"(\200 Caf\351 \240)", "• Café €")]
    [InlineData("2.0", "<EFBBBFE7ABA0C3A9>", "章é")]
    public async Task NativeBookmarksDecodeDocumentAndBomMarkedUnicodeStrings(string version, string encoded, string expected)
    {
        var document = NavigationDocument(version, encoded);
        Assert.True(NativePdfStructure.TryReadNavigation(document.Bytes.AsMemory(), out var native, default));
        Assert.Equal(expected, native.Outline[0].Title);
        await using var session = PdfSdk.FromDocument(document);
        Assert.Equal(expected, (await PdfSdk.ReadNavigationAsync(session)).Outline[0].Title);
    }

    [Fact]
    public async Task OffsetHeaderWorksThroughTheNormalImportAndPageCompositionApis()
    {
        var seed = NavigationDocument();
        byte[] bytes = [.. "Outer container preamble\r\n"u8, .. seed.Bytes.AsSpan()];
        using var stream = new MemoryStream(bytes, writable: false);
        await using var opened = await PdfSdk.OpenAsync(stream, new("renamed.data"));
        var model = PdfSdk.GetDocument(opened);

        Assert.Equal(bytes, model.Bytes.ToArray());
        Assert.True(NativePdfStructure.TryReadNavigation(model.Bytes.AsMemory(), out var current, default));
        Assert.Equal("目录", current.Outline[0].Title);
        Assert.Equal(3, await PdfPageComposer.GetPageCountAsync(model));
        var identity = await PdfSdk.ComposePagesAsync([model], [new(0, 1), new(0, 2), new(0, 3)], "Original");
        Assert.Equal(bytes, identity.Document.Bytes.ToArray());

        var edited = await PdfSdk.ComposePagesAsync([model], [new(0, 3), new(0, 2), new(0, 1)], "Order");
        Assert.True(edited.Document.Bytes.AsSpan().StartsWith("%PDF-"u8));
        Assert.True(NativePdfStructure.TryReadNavigation(edited.Document.Bytes.AsMemory(), out var reordered, default));
        Assert.Equal(3, reordered.Outline[0].Destination?.PageNumber);
    }

    [Theory]
    [InlineData("PDF format notes\n%PDF-1.7\nThe startxref token precedes %%EOF in the trailer.\n")]
    [InlineData("PDF format notes\n%PDF-1.7\nA reference table follows.\nstartxref\n9\n%%EOF\n")]
    public async Task PlainTextThatMentionsPdfTokensStaysPlainText(string text)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false);
        var opened = await DocumentStore.OpenAsync(stream, "notes.txt");
        Assert.IsType<TextDocument>(opened.Snapshot.Document);
    }

    [Fact]
    public async Task FullReorderKeepsTheIdentityOfNamedAndBookmarkTargets()
    {
        var source = NavigationDocument();
        var result = await PdfSdk.ComposePagesAsync([source], [new(0, 3), new(0, 2), new(0, 1)], "Reordered");
        await using var session = PdfSdk.FromDocument(result.Document);
        var navigation = await PdfSdk.ReadNavigationAsync(session);

        Assert.Equal(3, navigation.Outline[0].Destination?.PageNumber);
        Assert.Equal(2, navigation.Outline[0].Children[0].Destination?.PageNumber);
        Assert.Equal(1, navigation.Outline[2].Destination?.PageNumber);
        Assert.Equal(1, navigation.NamedDestinations.Single(item => item.Name == "Section 3").Destination.PageNumber);
    }

    [Fact]
    public async Task CancelledNavigationDoesNotOpenTheInput()
    {
        var invalid = new PdfDocument(Guid.NewGuid(), ImmutableArray.Create<byte>(1, 2, 3));
        await using var session = PdfSdk.FromDocument(invalid);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PdfSdk.ReadNavigationAsync(session, cancellationToken: cancellation.Token));
    }

    private static PdfDocument NavigationDocument(string version = "1.7", string title = "<FEFF76EE5F55>")
    {
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R /Outlines 6 0 R /Names << /Dests 11 0 R >> /Dests << /Old [5 0 R /Fit] >> >>",
            "<< /Type /Pages /Count 3 /Kids [3 0 R 4 0 R 5 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 500 600] /Resources << >> >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 250 500] /CropBox [20 40 220 440] /Rotate 90 /Resources << >> >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 600 500] /Resources << >> >>",
            "<< /Type /Outlines /First 7 0 R /Last 10 0 R /Count 4 >>",
            $"<< /Title {title} /Parent 6 0 R /Dest [3 0 R /Fit] /First 8 0 R /Last 8 0 R /Count 1 /Next 9 0 R >>",
            "<< /Title (Detail) /Parent 7 0 R /A << /S /GoTo /D (Details) >> >>",
            "<< /Title (External) /Parent 6 0 R /Prev 7 0 R /Next 10 0 R /A << /S /URI /URI (https://example.invalid/) >> >>",
            "<< /Title (Legacy) /Parent 6 0 R /Prev 9 0 R /Dest /Old >>",
            "<< /Kids [12 0 R] >>",
            "<< /Names [(Details) << /D [4 0 R /XYZ 70 340 null] >> (Section 3) [5 0 R /FitH 400]] /Limits [(Details) (Section 3)] >>"
        ];
        using var file = new MemoryStream();
        void Write(string value) => file.Write(Encoding.ASCII.GetBytes(value));
        Write($"%PDF-{version}\n");
        var offsets = new long[objects.Length];
        for (int index = 0; index < objects.Length; index++)
        {
            offsets[index] = file.Position;
            Write($"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }
        long xref = file.Position;
        Write($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets)
            Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return new PdfDocument(Guid.NewGuid(), ImmutableArray.CreateRange(file.ToArray()));
    }
}
