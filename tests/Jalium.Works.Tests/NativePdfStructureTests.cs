using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Xunit;
using PdfFile = PdfSharp.Pdf.PdfDocument;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfStructureTests
{
    [Fact]
    public async Task ReadsInheritedFramesAndRotationWithoutOpeningContentStreams()
    {
        byte[] source = Create().Bytes;
        Assert.True(NativePdfStructure.TryReadUnencrypted(source, out var metadata));
        Assert.Equal(new[]
        {
            new NativePdfPageMetadata(new(10, 20, 620, 800), new(10, 30, 610, 790), 270),
            new NativePdfPageMetadata(new(-3.5, 4, 200.5, 280), new(0, 30, 200.5, 280), 90)
        }, metadata!.Pages.ToArray());
        Assert.Equal(2, await PdfPageComposer.GetPageCountAsync(AsModel(source)));
        var unchanged = await DocumentOutput.RenderPdfAsync(new DocumentSnapshot(7, AsModel(source)), "Passthrough");
        Assert.Equal(7, unchanged.Revision);
        Assert.Equal(2, unchanged.PageCount);
        Assert.Equal(source, unchanged.Bytes);
    }

    [Theory]
    [InlineData("/Encrypt 8 0 R")]
    [InlineData("/En#63rypt 8 0 R")]
    [InlineData("/Encrypt null")]
    [InlineData("/Prev 9")]
    [InlineData("/XRefStm 9")]
    [InlineData("/R#6Fot 1 0 R")]
    public void DeclinesUncertainTrailerAndEncryptionKeys(string addition)
    {
        byte[] bytes = Create(trailer: addition).Bytes;
        Assert.False(NativePdfStructure.TryReadUnencrypted(bytes, out var metadata));
        Assert.Null(metadata);
        Assert.False(NativePdfStructure.TryReadPageCount(bytes, out _, default));
    }

    [Theory]
    [InlineData("/Kids [3 0 R 3 0 R] /Count 2", "2 0 R", 0)]
    [InlineData("/Kids [2 0 R 5 0 R] /Count 2", "2 0 R", 0)]
    [InlineData("/Kids [3 1 R 5 0 R] /Count 2", "2 0 R", 0)]
    [InlineData("/Kids [3 0 R 5 0 R] /Count 3", "2 0 R", 0)]
    [InlineData("/Kids [3 0 R 5 0 R] /Count 2", "5 0 R", 0)]
    [InlineData("/Kids [3 0 R 5 0 R] /Count 2", "2 0 R", 12)]
    public void DeclinesMismatchedReferencesCountsAndObjectEnvelopes(string root, string parent, int lengthDelta)
    {
        byte[] bytes = Create(root: root, parent: parent, lengthDelta: lengthDelta).Bytes;
        Assert.False(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        Assert.False(NativePdfStructure.TryReadPageCount(bytes, out _, default));
    }

    [Theory]
    [InlineData("/MediaBox [10 20 620 800] /Rotate -45")]
    [InlineData("/MediaBox [10 20 10 800]")]
    [InlineData("/MediaBox [10 20 620 800] /CropBox [700 20 800 800]")]
    public async Task PageCountMatchesCompatibleImportWhenGeometryCannotBeUsed(string geometry)
    {
        byte[] bytes = Create(geometry: geometry).Bytes;
        Assert.False(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        Assert.True(NativePdfStructure.TryReadPageCount(bytes, out int count, default));
        using var input = new MemoryStream(bytes);
        using var compatibility = PdfReader.Open(input, PdfDocumentOpenMode.Import);
        Assert.Equal(2, compatibility.PageCount);
        Assert.Equal(compatibility.PageCount, count);
        var model = AsModel(bytes);
        Assert.Equal(count, await PdfPageComposer.GetPageCountAsync(model));
        var exported = await DocumentOutput.RenderPdfAsync(new(7, model), "Original PDF");
        Assert.Equal(7, exported.Revision);
        Assert.Equal(count, exported.PageCount);
        Assert.Equal(bytes, exported.Bytes);
        var unchanged = await PdfPageComposer.ComposeAsync([model], [new(0, 1), new(0, 2)], "Verified copy");
        Assert.Equal(bytes, unchanged.Document.Bytes.ToArray());
        Assert.Empty(unchanged.Compatibility.Notices);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/MediaBox [10 20 620]")]
    [InlineData("/MediaBox 99 0 R")]
    [InlineData("/MediaBox [10 20 620 800] /Rotate (45)")]
    public void PageCountStillRequiresWellFormedGeometryFields(string geometry)
    {
        Assert.False(NativePdfStructure.TryReadPageCount(Create(geometry: geometry).Bytes, out _, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpensAndReordersWrappedClassicPdf(bool physicalOffsets)
    {
        string wrapper = "% " + new string(' ', 700) + "\n";
        var fixture = Create(prefix: physicalOffsets ? wrapper : "");
        byte[] bytes = physicalOffsets ? fixture.Bytes : [.. Encoding.ASCII.GetBytes(wrapper), .. fixture.Bytes];
        using var input = new MemoryStream(bytes);
        await using var session = await PdfSdk.OpenAsync(input, new WorksOpenOptions("wrapped.pdf"));
        var opened = PdfSdk.GetDocument(session);
        Assert.Equal(bytes, opened.Bytes.ToArray());
        Assert.True(NativePdfStructure.TryReadPageCount(bytes, out int count, default));
        Assert.Equal(2, count);
        ImmutableArray<PdfPagePlacement> plan = [new(0, 2, 1), new(0, 1)];
        Assert.True(NativePdfStructure.TryComposePages([opened], plan, "Wrapped pages", out var managed, default));
        var publicCopy = await PdfPageComposer.ComposeAsync([opened], plan, "Wrapped pages");
        Assert.Equal(managed!.Document.Bytes.ToArray(), publicCopy.Document.Bytes.ToArray());
        Assert.True(publicCopy.Document.Bytes.AsSpan().StartsWith("%PDF-1.7\n"u8));
        Assert.True(NativePdfStructure.TryReadUnencrypted(publicCopy.Document.Bytes.AsMemory(), out var geometry));
        Assert.Equal(new[] { 180, 270 }, geometry!.Pages.Select(page => page.Rotation));
        var identity = await PdfPageComposer.ComposeAsync([opened], [new(0, 1), new(0, 2)], "Wrapped original");
        Assert.Equal(bytes, identity.Document.Bytes.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsAnActualUnencryptedClassicIncrementalUpdate(bool physicalOffsets)
    {
        var fixture = Create(prefix: physicalOffsets ? "% Transport wrapper for incremental PDF\n" : "");
        var extension = new StringBuilder("8 0 obj\n<< /Title (Example incremental metadata) >>\nendobj\n");
        int offset = fixture.Bytes.Length + extension.Length;
        extension.Append("xref\n8 1\n").Append(fixture.Bytes.Length.ToString("D10", CultureInfo.InvariantCulture))
            .Append(" 00000 n \ntrailer\n<< /Size 9 /Root 1 0 R /Info 8 0 R /Prev ").Append(fixture.Xref)
            .Append(" >>\nstartxref\n").Append(offset).Append("\n%%EOF\n");
        byte[] updated = [.. fixture.Bytes, .. Encoding.ASCII.GetBytes(extension.ToString())];
        Assert.True(NativePdfStructure.TryReadUnencrypted(updated, out var metadata));
        Assert.Equal(2, metadata!.Pages.Length);
        Assert.Equal(2, await PdfPageComposer.GetPageCountAsync(AsModel(updated)));
    }

    [Fact]
    public async Task AnActualPasswordProtectedPdfContinuesToRequireAuthorization()
    {
        using var file = new PdfFile();
        file.AddPage();
        file.SecuritySettings.UserPassword = "";
        file.SecuritySettings.OwnerPassword = "synthetic-owner-for-test";
        file.SecuritySettings.PermitExtractContent = false;
        using var stream = new MemoryStream();
        file.Save(stream, false);
        byte[] protectedBytes = stream.ToArray();
        Assert.False(NativePdfStructure.TryReadUnencrypted(protectedBytes, out _));
        Assert.False(NativePdfStructure.TryReadPageCount(protectedBytes, out _, default));
        await Assert.ThrowsAsync<NotSupportedException>(() => PdfPageComposer.GetPageCountAsync(AsModel(protectedBytes)));
        var error = await Assert.ThrowsAsync<PdfAccessException>(() =>
            DocumentOutput.RenderPdfAsync(new DocumentSnapshot(0, AsModel(protectedBytes)), "Protected"));
        Assert.Equal(PdfAccessError.PasswordRequired, error.Error);
    }

    [Fact]
    public void CancellationIsNotAReaderFallback()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => NativePdfStructure.TryReadUnencrypted(Create().Bytes, out _, stop.Token));
        Assert.Throws<OperationCanceledException>(() => NativePdfStructure.TryReadPageCount(Create().Bytes, out _, stop.Token));
    }

    private static (byte[] Bytes, int Xref) Create(string root = "/Kids [3 0 R 5 0 R] /Count 2",
        string parent = "2 0 R", int lengthDelta = 0, string trailer = "",
        string geometry = "/MediaBox [10 20 620 800] /CropBox [0 30 610 790] /Rotate -90", string prefix = "")
    {
        const string contents = "% an inert stream comment mentioning trailer << /Encrypt 8 0 R >> and %%EOF\n";
        string[] bodies =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            $"<< /Type /Pages {root} {geometry} >>",
            $"<< /Type /Pages /Parent {parent} /Kids [4 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 3 0 R /Contents 6 0 R >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [-3.5 4 200.5 280] /Rotate 90 >>",
            $"<< /Length 7 0 R >>\nstream\n{contents}endstream",
            (contents.Length + lengthDelta).ToString(CultureInfo.InvariantCulture)
        ];
        var pdf = new StringBuilder(prefix).Append("%PDF-1.7\n");
        var offsets = new int[bodies.Length];
        for (int i = 0; i < bodies.Length; i++)
        {
            offsets[i] = pdf.Length;
            pdf.Append(i + 1).Append(" 0 obj\n").Append(bodies[i]).Append("\nendobj\n");
        }
        int xref = pdf.Length;
        pdf.Append("xref\n0 ").Append(bodies.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            pdf.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        pdf.Append("trailer\n<< /Size ").Append(bodies.Length + 1).Append(" /Root 1 0 R ").Append(trailer)
            .Append(" >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return (Encoding.ASCII.GetBytes(pdf.ToString()), xref);
    }

    private static PdfModel AsModel(byte[] bytes) => new(Guid.NewGuid(), ImmutableArray.Create(bytes));
}
