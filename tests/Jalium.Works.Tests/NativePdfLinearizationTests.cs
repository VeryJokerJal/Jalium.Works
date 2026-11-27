using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Jalium.Works.Output;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfLinearizationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadsBothSectionsAndPreservesExactBytesForIdentity(bool useStreams)
    {
        var (bytes, _) = Fixture(useStreams);
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out var metadata));
        Assert.Equal(new NativePdfBox(0, 0, 160, 140), metadata.Pages[0].MediaBox);
        Assert.Equal(new NativePdfBox(0, 0, 210, 230), metadata.Pages[1].MediaBox);
        var source = new PdfModel(Guid.NewGuid(), ImmutableArray.Create(bytes));
        var identity = await PdfPageComposer.ComposeAsync([source], [new(0, 1), new(0, 2)], "Identity");
        Assert.Equal(bytes, identity.Document.Bytes.ToArray());

        Assert.True(NativePdfStructure.TryComposePages([source], [new(0, 2, 1), new(0, 1)], "Reordered", out var managed, default));
        ReadOnlyMemory<byte> output = managed.Document.Bytes.AsMemory();
        Assert.DoesNotContain("/Linearized", Encoding.Latin1.GetString(output.Span), StringComparison.Ordinal);
        Assert.True(NativePdfStructure.TryReadUnencrypted(output, out var reordered));
        Assert.Equal(metadata.Pages[1].MediaBox, reordered.Pages[0].MediaBox);
        Assert.Equal(90, reordered.Pages[0].Rotation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LatestIncrementalRevisionCanReplaceALinearizedPage(bool useStreams)
    {
        var (original, layout) = Fixture(useStreams);
        using var pdf = new MemoryStream();
        pdf.Write(original);
        int pageOffset = (int)pdf.Position;
        Write(pdf, "7 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 320 240] >>\nendobj\n");
        int index = (int)pdf.Position;
        Write(pdf, $"xref\n0 1\n0000000000 65535 f \n7 1\n{Offset(pageOffset)} 00000 n \n" +
            $"trailer\n<< /Size 9 /Root 5 0 R /Prev {Offset(layout.FirstIndex)} >>\nstartxref\n{Offset(index)}\n%%EOF\n");
        Assert.True(NativePdfStructure.TryReadUnencrypted(pdf.ToArray(), out var metadata));
        Assert.Equal(new NativePdfBox(0, 0, 320, 240), metadata.Pages[0].MediaBox);
        Assert.Equal(new NativePdfBox(0, 0, 210, 230), metadata.Pages[1].MediaBox);
    }

    [Theory]
    [InlineData("after-end")]
    [InlineData("wrong-index")]
    [InlineData("false-hint")]
    [InlineData("wrong-first-page")]
    public void RejectsOffsetsOrHintsThatDisagreeWithTheActiveDocument(string fault)
    {
        var (bytes, _) = Fixture(useStreams: false, fault);
        Assert.False(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        var source = new PdfModel(Guid.NewGuid(), ImmutableArray.Create(bytes));
        Assert.False(NativePdfStructure.TryComposePages([source], [new(0, 1)], "Extracted", out _, default));
    }

    private static (byte[] Bytes, Layout Offsets) Fixture(bool useStreams, string fault = "")
    {
        var (_, layout) = Build(default, useStreams, "");
        var result = Build(layout, useStreams, fault);
        Assert.Equal(layout, result.Offsets);
        return result;
    }

    private static (byte[] Bytes, Layout Offsets) Build(Layout layout, bool useStreams, string fault)
    {
        using var pdf = new MemoryStream();
        Write(pdf, "%PDF-1.7\n");
        var numbers = new int[9];
        numbers[4] = (int)pdf.Position;
        Write(pdf, $"4 0 obj\n<< /Linearized 1 /L {Offset(layout.Length + (fault == "after-end" ? 1 : 0))} " +
            $"/H [{Offset(layout.Hint)} {Offset(layout.HintSize + (fault == "false-hint" ? 1 : 0))}] " +
            $"/O {(fault == "wrong-first-page" ? 6 : 7)} /E {Offset(layout.FirstPageEnd)} /N 2 " +
            $"/T {Offset(layout.MainHint)} >>\nendobj\n");
        int front = (int)pdf.Position;
        int mainLink = layout.MainIndex + (fault == "wrong-index" ? 1 : 0);
        int size = useStreams ? 9 : 8;
        string firstTrailer = $"/Size {size} /Root 5 0 R /Prev {Offset(mainLink)}";
        if (useStreams)
            WriteStream(pdf, 8, firstTrailer, 4, [numbers[4], layout.Catalog, layout.Hint, layout.FirstPage, front]);
        else
        {
            Write(pdf, $"xref\n4 4\n{Row(numbers[4])}{Row(layout.Catalog)}{Row(layout.Hint)}{Row(layout.FirstPage)}");
            Write(pdf, $"trailer\n<< {firstTrailer} >>\nstartxref\n0\n%%EOF\n");
        }

        int catalog = (int)pdf.Position;
        Write(pdf, "5 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        int hint = (int)pdf.Position;
        Write(pdf, "6 0 obj\n<< /Length 1 /S 0 >>\nstream\nH\nendstream\nendobj\n");
        int firstPage = (int)pdf.Position;
        Write(pdf, "7 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 160 140] >>\nendobj\n");
        int firstEnd = (int)pdf.Position;
        numbers[1] = firstEnd;
        Write(pdf, "1 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 210 230] >>\nendobj\n");
        numbers[2] = (int)pdf.Position;
        Write(pdf, "2 0 obj\n<< /Type /Pages /Kids [7 0 R 1 0 R] /Count 2 >>\nendobj\n");
        numbers[3] = (int)pdf.Position;
        if (!useStreams) Write(pdf, "3 0 obj\n<< /Creator (Test) >>\nendobj\n");
        int main = (int)pdf.Position;
        int mainHint = main;
        if (useStreams) WriteStream(pdf, 3, "/Size 4", 0, [0, numbers[1], numbers[2], numbers[3]]);
        else
        {
            Write(pdf, "xref\n0 4\n");
            mainHint = (int)pdf.Position;
            Write(pdf, $"0000000000 65535 f \n{Row(numbers[1])}{Row(numbers[2])}{Row(numbers[3])}trailer\n<< /Size 4 >>\n");
        }
        Write(pdf, $"startxref\n{Offset(front)}\n%%EOF\n");
        return (pdf.ToArray(), new((int)pdf.Length, front, catalog, hint, firstPage - hint, firstPage, firstEnd, main, mainHint));
    }

    private static void WriteStream(MemoryStream pdf, int id, string fields, int first, int[] addresses)
    {
        Write(pdf, $"{id} 0 obj\n<< /Type /XRef /W [1 4 2] /Index [{first} {addresses.Length}] " +
            $"/Length {addresses.Length * 7} {fields} >>\nstream\n");
        Span<byte> row = stackalloc byte[7];
        for (int index = 0; index < addresses.Length; index++)
        {
            row[0] = first + index == 0 ? (byte)0 : (byte)1;
            BinaryPrimitives.WriteInt32BigEndian(row[1..], addresses[index]);
            BinaryPrimitives.WriteUInt16BigEndian(row[5..], row[0] == 0 ? ushort.MaxValue : (ushort)0);
            pdf.Write(row);
        }
        Write(pdf, "\nendstream\nendobj\n");
    }

    private static string Row(int address) => Offset(address) + " 00000 n \n";
    private static string Offset(int address) => address.ToString("D10", CultureInfo.InvariantCulture);
    private static void Write(MemoryStream pdf, string text) => pdf.Write(Encoding.ASCII.GetBytes(text));

    private readonly record struct Layout(int Length, int FirstIndex, int Catalog, int Hint, int HintSize,
        int FirstPage, int FirstPageEnd, int MainIndex, int MainHint);
}
