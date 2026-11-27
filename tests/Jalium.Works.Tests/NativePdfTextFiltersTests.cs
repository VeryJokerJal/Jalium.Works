using System.IO.Compression;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using PdfFile = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfTextFiltersTests
{
    private const string ReportLabFilters = "/Filter [ /ASCII85Decode /FlateDecode ]";
    private const string ExpectedText = "Café shipping ledger";

    // Encoded by ReportLab with its default page compression.
    private static ReadOnlySpan<byte> ReportLabContent =>
        """Gaq4GYmQ+;'L:&/?ZF-?_<,G?c4ulihq4d4)C&G(r]c2Rl#MO]=0Pfff@LFTjjj^#TfqC5LUP]I:+ph;,kZXOB#,5ChP)fmlIeDm6MM%1=lLe_Fmm\Z#s+g4rPNG>C`Fi~>"""u8;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportLabFilterChainPreservesCopySearchAndRecovery(bool indirect)
    {
        byte[] reference = Fixture(ReportLabFilters, ReportLabContent);
        byte[] bytes = indirect ? IndirectReportLabFixture() : reference;
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Equal(ExpectedText, text);
        Assert.Equal(text, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 1, out var searchPages, default));
        using var legacy = PdfFile.Open(reference);
        NativePdfExternalTextTests.AssertGlyphs(legacy.GetPage(1), Assert.Single(searchPages));
        Assert.Single((await DocumentOutput.SearchPdfTextAsync([.. bytes], "shipping ledger")).Hits);

        Assert.True(DocumentOutput.TryRecoverNativePdf(bytes, 7, null, null, default, out var native));
        var expected = LegacyPdfOracle.Recover(reference, 7, null, null, null, default);
        var recovered = await DocumentOutput.RecoverPdfTextAsync(new(7, new PdfDocument(Guid.NewGuid(), [.. bytes])));
        Assert.Equal(expected.Pages.ToArray(), recovered.Pages.ToArray());
        Assert.Equal(expected.Notices.ToArray(), recovered.Notices.ToArray());
        Assert.Equal(native.Document!.Paragraphs[0].Runs.ToArray(), recovered.Document!.Paragraphs[0].Runs.ToArray());
        Assert.Equal(expected.Document!.Paragraphs[0].Runs.ToArray(), recovered.Document.Paragraphs[0].Runs.ToArray());
        Assert.Equal(ExpectedText, Assert.Single(recovered.Document.Paragraphs).Text);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ProtectedFilterChainDecodesAfterAuthentication(bool aes256, bool indirect)
    {
        ReadOnlyMemory<char> viewer = "reader".AsMemory();
        byte[] reference = Fixture(ReportLabFilters, ReportLabContent);
        byte[] bytes = indirect ? IndirectReportLabFixture() : reference;
        Assert.True(NativePdfStructure.TryWriteProtectedCopy(bytes, viewer.Span, "owner", aes256, -4, default, out var secured));
        Assert.False(NativePdfStructure.TryReadPageText(secured, 1, out _, default));
        Assert.True(NativePdfStructure.TryReadAuthorizedPageText(secured, viewer, 1, out var text, default));
        Assert.Equal(ExpectedText, text);
        Assert.True(NativePdfStructure.TryReadAuthorizedSearchPages(secured, viewer, 1, out var pages, default));
        using var legacy = PdfFile.Open(reference);
        NativePdfExternalTextTests.AssertGlyphs(legacy.GetPage(1), Assert.Single(pages));
        Assert.True(DocumentOutput.TryRecoverAuthorizedNativePdf(secured, viewer, 0, null, null, default, out var recovery));
        Assert.Equal(ExpectedText, Assert.Single(recovery.Document!.Paragraphs).Text);
    }

    [Theory]
    [InlineData("z~>", "00000000")]
    [InlineData("87cUR\nD]j7BEbo80~> \r\n", "48656C6C6F20776F726C6421")]
    [InlineData("rr~>", "FF")]
    [InlineData("s8N~>", "FFFF")]
    [InlineData("s8W*~>", "FFFFFF")]
    public void Ascii85DecodesWhitespaceZeroGroupsAndEveryPartialLength(string encoded, string expectedHex)
    {
        byte[] output = new byte[64];
        int written = NativePdfAscii85.Decode(Encoding.ASCII.GetBytes(encoded), output, default);
        Assert.Equal(expectedHex, Convert.ToHexString(output.AsSpan(0, written)));
    }

    [Theory]
    [InlineData("!z~>")]
    [InlineData("uuuuu~>")]
    [InlineData("!~>")]
    [InlineData("~ >")]
    [InlineData("~> x")]
    [InlineData("!!!!")]
    [InlineData("v~>")]
    public void MalformedAscii85DeclinesNativeText(string encoded)
    {
        byte[] source = Encoding.ASCII.GetBytes(encoded);
        Assert.Throws<InvalidDataException>(() => NativePdfAscii85.Decode(source, new byte[32], default));
        Assert.False(NativePdfStructure.TryReadPageText(Fixture(ReportLabFilters, source), 1, out _, default));
    }

    [Fact]
    public void FiltersKeepOutputLimitsAndHonorCancellation()
    {
        Assert.Throws<InvalidDataException>(() => NativePdfAscii85.Decode("zzz~>"u8, new byte[8], default));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => NativePdfAscii85.Decode("~>"u8, Span<byte>.Empty, cancel.Token));

        byte[] oversized = Compress(new byte[8 * 1024 * 1024 + 1]);
        Assert.False(NativePdfStructure.TryReadPageText(Fixture("/Filter [ /FlateDecode ]", oversized), 1, out _, default));
    }

    [Fact]
    public void SingletonFlateAndDefaultParametersPreserveText()
    {
        byte[] payload = Compress("BT /F1 18 Tf 45 360 Td (Shipping ledger) Tj ET"u8);
        Assert.True(NativePdfStructure.TryReadPageText(Fixture("/Filter [ /FlateDecode ]", payload), 1, out var text, default));
        Assert.Equal("Shipping ledger", text);
        Assert.True(NativePdfStructure.TryReadPageText(Fixture(ReportLabFilters + " /DecodeParms [null null]", ReportLabContent),
            1, out text, default));
        Assert.Equal(ExpectedText, text);
        Assert.True(NativePdfStructure.TryReadPageText(
            Fixture("/Filter /FlateDecode /DecodeParms << /Predictor 1 /Colors 1 /BitsPerComponent 8 /Columns 1 >>", payload),
            1, out text, default));
        Assert.Equal("Shipping ledger", text);
    }

    [Theory]
    [InlineData("/Filter [/FlateDecode /ASCII85Decode]")]
    [InlineData(ReportLabFilters + " /DecodeParms [null]")]
    [InlineData(ReportLabFilters + " /DecodeParms [null null null]")]
    [InlineData(ReportLabFilters + " /DecodeParms [null << /Predictor 12 >>]")]
    [InlineData(ReportLabFilters + " /DecodeParms [<< /Predictor 1 >> null]")]
    [InlineData(ReportLabFilters + " /DecodeParms [null << /Other 1 >>]")]
    [InlineData(ReportLabFilters + " /DecodeParms [null 99 0 R]")]
    public void DeclinesUnsupportedFiltersAndParameterShapes(string dictionary)
    {
        Assert.False(NativePdfStructure.TryReadPageText(Fixture(dictionary, ReportLabContent), 1, out _, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AsciiHexStreamsPreservePublicTextSearchAndRecovery(bool flate)
    {
        ReadOnlySpan<byte> program = "BT /F1 18 Tf 45 360 Td (Shipping ledger) Tj ET"u8;
        string filter = flate ? "[ /ASCIIHexDecode /FlateDecode ]" : "/ASCIIHexDecode";
        byte[] encoded = Encoding.ASCII.GetBytes(Convert.ToHexString(flate ? Compress(program) : program) + ">\n");
        byte[] bytes = Fixture($"/Filter {filter}", encoded);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Equal("Shipping ledger", text);
        Assert.Equal(text, await DocumentOutput.ReadPdfTextAsync([.. bytes], 1));
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 1, out var searchPages, default));
        using var legacy = PdfFile.Open(bytes);
        NativePdfExternalTextTests.AssertGlyphs(legacy.GetPage(1), Assert.Single(searchPages));
        Assert.Single((await DocumentOutput.SearchPdfTextAsync([.. bytes], "shipping ledger")).Hits);
        Assert.True(DocumentOutput.TryRecoverNativePdf(bytes, 0, null, null, default, out var recovery));
        Assert.Equal(text, Assert.Single(recovery.Document!.Paragraphs).Text);
    }

    [Fact]
    public void AsciiHexHonorsWhitespaceAndOddDigitsWhileRejectingBadData()
    {
        byte[] output = new byte[3];
        Assert.Equal(output.Length, NativePdfAsciiHex.DecodeStream("4a \n61\0F> \r\n"u8, output, default));
        Assert.Equal("4A61F0", Convert.ToHexString(output));
        Assert.Throws<InvalidDataException>(() => NativePdfAsciiHex.DecodeStream("ABC"u8, output, default));
        Assert.Throws<InvalidDataException>(() => NativePdfAsciiHex.DecodeStream("G>"u8, output, default));
        Assert.Throws<InvalidDataException>(() => NativePdfAsciiHex.DecodeStream("A> B"u8, output, default));
        Assert.Throws<InvalidDataException>(() => NativePdfAsciiHex.DecodeStream("000000F>"u8, output, default));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => NativePdfAsciiHex.DecodeStream(">"u8, output, stop.Token));
    }

    private static byte[] Compress(ReadOnlySpan<byte> bytes)
    {
        using var output = new MemoryStream();
        using (var encoder = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) encoder.Write(bytes);
        return output.ToArray();
    }

    private static byte[] IndirectReportLabFixture() => Fixture("/Filter 6 0 R /DecodeParms 7 0 R", ReportLabContent,
        "[/ASCII85Decode 8 0 R]", "[9 0 R 10 0 R]", "/FlateDecode", "null", "<< /Predictor 11 0 R >>", "1");

    private static byte[] Fixture(string filters, ReadOnlySpan<byte> content, params string[] indirectValues)
    {
        using var output = new MemoryStream();
        var writer = new NativePdfObjects(output, default);
        int catalog = writer.Reserve(), pages = writer.Reserve(), page = writer.Reserve(), font = writer.Reserve();
        int stream = writer.Reserve();
        int[] ids = new int[indirectValues.Length];
        for (int index = 0; index < ids.Length; index++) ids[index] = writer.Reserve();
        writer.Begin();
        writer.Object(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        writer.Object(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        writer.Object(page, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 360 480] " +
            $"/Resources << /Font << /F1 {font} 0 R >> >> /Contents {stream} 0 R >>");
        writer.Object(font, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        writer.RawObject(stream, Encoding.ASCII.GetBytes($"<< {filters} /Length {content.Length} >>"), content, stream: true);
        for (int index = 0; index < ids.Length; index++) writer.Object(ids[index], indirectValues[index]);
        writer.Finish(catalog, 0);
        return output.ToArray();
    }
}
