using System.Text;
using Jalium.Works.Output;
using UglyToad.PdfPig;

namespace Jalium.Works.Tests;

public sealed class NativePdfOcrCopyTests
{
    [Fact]
    public void CopyUpdatesOnlySelectedPageAndKeepsInheritedResourcesAndOrderedOriginalStreams()
    {
        byte[] source = Scan();
        string original = Encoding.Latin1.GetString(source);
        Assert.True(NativePdfStructure.TryWriteOcrCopy(source, new HashSet<int> { 1 }, (number, geometry, names, writer) =>
        {
            Assert.Equal(1, number);
            Assert.Equal(new NativePdfBox(10, 12, 240, 290), geometry.CropBox);
            Assert.Equal(90, geometry.Rotation);
            Assert.Equal("WorksOCR0", Assert.Single(names));
            return InvisibleLayer(writer);
        }, out var written, default));
        string copy = Encoding.Latin1.GetString(written!);
        Assert.StartsWith("%PDF-1.4\n", copy);
        Assert.Equal(original, Encoding.Latin1.GetString(source));
        Assert.Equal(Body(original, 2), Body(copy, 2));
        Assert.Equal(Body(original, 4), Body(copy, 4));
        Assert.Equal(Body(original, 5), Body(copy, 5));
        Assert.Equal(Body(original, 6), Body(copy, 6));
        Assert.Equal(Body(original, 7), Body(copy, 7));
        Assert.Equal(Body(original, 8), Body(copy, 8));
        Assert.Equal(Body(original, 9), Body(copy, 9));
        Assert.Equal(Body(original, 10), Body(copy, 10));
        Assert.Equal(Body(original, 12), Body(copy, 12));
        Assert.Contains("/Contents [14 0 R 8 0 R 9 0 R]", Body(copy, 3), StringComparison.Ordinal);
        Assert.Contains("/Resources 16 0 R", Body(copy, 3), StringComparison.Ordinal);
        Assert.Contains("/Font 15 0 R", Body(copy, 16), StringComparison.Ordinal);
        Assert.Contains("/XObject << /Im0 10 0 R >>", Body(copy, 16), StringComparison.Ordinal);
        Assert.Contains("/WorksOCR0 11 0 R /WorksOCR1 13 0 R", Body(copy, 15), StringComparison.Ordinal);
        using var input = PdfDocument.Open(source);
        using var output = PdfDocument.Open(written!);
        Assert.Equal(2, output.NumberOfPages);
        foreach (int page in new[] { 1, 2 })
        {
            Assert.Equal(input.GetPage(page).CropBox.Bounds, output.GetPage(page).CropBox.Bounds);
            Assert.Equal(input.GetPage(page).GetImages().Single().RawBytes.ToArray(),
                output.GetPage(page).GetImages().Single().RawBytes.ToArray());
        }
    }

    [Fact]
    public void ActualTextAndSignatureChecksRunBeforeCallingLayerWriter()
    {
        var selected = new HashSet<int> { 1 };
        Assert.Throws<InvalidOperationException>(() => NativePdfStructure.TryWriteOcrCopy(Scan(hiddenText: true),
            selected, NeverRender, out _, default));
        Assert.Throws<NotSupportedException>(() => NativePdfStructure.TryWriteOcrCopy(Scan(signed: true),
            selected, NeverRender, out _, default));
        Assert.False(NativePdfStructure.TryWriteOcrCopy(Scan(cropOutsideMedia: true),
            selected, NeverRender, out var output, default));
        Assert.Null(output);
    }

    [Fact]
    public void AppendingObjectsCannotResolvePreviouslyDanglingReferences()
    {
        Assert.False(NativePdfStructure.TryWriteOcrCopy(Scan(dangling: true), new HashSet<int> { 1 },
            (_, _, _, writer) => InvisibleLayer(writer), out var output, default));
        Assert.Null(output);
    }

    private static NativePdfOcrPageLayer NeverRender(int number, NativePdfPageMetadata geometry,
        IReadOnlySet<string> names, NativePdfOcrObjects writer) => throw new Xunit.Sdk.XunitException("Unexpected OCR callback.");

    private static NativePdfOcrPageLayer InvisibleLayer(NativePdfOcrObjects writer)
    {
        int font = writer.AddObject("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        int content = writer.AddStream("q\nBT /WorksOCR1 8 Tf 3 Tr 20 20 Td (copied) Tj ET\nQ\n");
        return new(content, new Dictionary<string, int> { ["WorksOCR1"] = font });
    }

    private static string Body(string pdf, int id)
    {
        string header = $"\n{id} 0 obj\n";
        int start = pdf.IndexOf(header, StringComparison.Ordinal);
        Assert.True(start >= 0);
        start += header.Length;
        int end = pdf.IndexOf("\nendobj\n", start, StringComparison.Ordinal);
        Assert.True(end > start);
        return pdf[start..end].TrimEnd('\r', '\n');
    }

    private static byte[] Scan(bool signed = false, bool hiddenText = false, bool cropOutsideMedia = false, bool dangling = false)
    {
        using var output = new MemoryStream();
        var pdf = new NativePdfObjects(output, default);
        for (int number = 1; number <= (signed ? 13 : 12); number++) pdf.Reserve();
        pdf.Begin("1.3");
        string extra = dangling ? " /WorksGraphProbe 13 0 R" : "";
        pdf.Object(1, $"<< /Type /Catalog /Pages 2 0 R /Lang (en){extra} >>");
        int cropLeft = cropOutsideMedia ? -10 : 10;
        pdf.Object(2, $"<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] /MediaBox [0 0 250 300] /CropBox [{cropLeft} 12 240 290] /Resources 5 0 R >>");
        pdf.Object(3, "<< /Type /Page /Parent 2 0 R /Rotate 90 /Contents 7 0 R >>");
        pdf.Object(4, "<< /Type /Page /Parent 2 0 R /Contents 7 0 R >>");
        pdf.Object(5, "<< /Font 6 0 R /XObject << /Im0 10 0 R >> >>");
        pdf.Object(6, "<< /Works#4fCR0 11 0 R >>");
        pdf.Object(7, "[8 0 R 9 0 R]");
        pdf.Stream(8, "", "q 50 0 0 50 20 30 cm /Im0 Do Q\n"u8);
        pdf.Stream(9, "", hiddenText
            ? "/Span << /ActualText (already there) >> BDC BT /WorksOCR0 12 Tf 3 Tr 30 30 Td ( ) Tj ET EMC\n"u8
            : "q 0.5 g 10 10 10 10 re f Q\n"u8);
        pdf.RawObject(10, "<< /Type /XObject /Subtype /Image /Width 1 /Height 1 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Length 3 >>"u8,
            [0x18, 0x51, 0xBA], stream: true);
        pdf.Object(11, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        pdf.Object(12, "<< /Title (Original scan) /Author (Archive) >>");
        if (signed) pdf.Object(13, "<< /Type /DocTimeStamp /ByteRange [0 5 12 2] /Contents <0000> >>");
        pdf.Finish(1, 12);
        return output.ToArray();
    }
}
