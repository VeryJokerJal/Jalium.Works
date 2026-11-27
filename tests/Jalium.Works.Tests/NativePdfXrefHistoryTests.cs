using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using Jalium.Works.Output;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfXrefHistoryTests
{
    private static readonly Lazy<byte[]> Classic = new(NativePdfXrefStreamTests.ClassicDocument);
    private static readonly Lazy<ReadOnlyMemory<byte>[]> Original = new(() => NativePdfXrefStreamTests.ReadClassicBodies(Classic.Value));

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task NewCompressedPageOverridesPriorRevisionAndCanBeReordered(bool streamBase, bool hybrid)
    {
        byte[] original = streamBase ? NativePdfXrefStreamTests.RepackNativeDocument(2) : Classic.Value;
        byte[] bytes = AppendPackedPage(original, hybrid);
        var source = AsModel(bytes);
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out var frames));
        Assert.Equal(new NativePdfBox(0, 0, 260, 210), frames.Pages[0].MediaBox);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 1, out var text, default));
        Assert.Equal("Second page 2026", text);
        Assert.Equal(2, (await DocumentOutput.FindPdfAsync(source.Bytes, "Second page")).Length);

        Assert.True(NativePdfStructure.TryComposePages([source], [new(0, 2, 1), new(0, 1)], "Reorder", out var native, default));
        var composed = await PdfPageComposer.ComposeAsync([source], [new(0, 2, 1), new(0, 1)], "Reorder");
        Assert.True(native.Document.Bytes.AsSpan().SequenceEqual(composed.Document.Bytes.AsSpan()));
        Assert.True(NativePdfStructure.TryReadUnencrypted(composed.Document.Bytes.AsMemory(), out var transformed));
        Assert.Equal(90, transformed.Pages[0].Rotation);
        Assert.Equal("Second page 2026", await DocumentOutput.ReadPdfTextAsync(composed.Document.Bytes, 2));
    }

    [Fact]
    public async Task HistoricCompressedCertificationStillRefusesMutationAfterClassicCatalogReplacement()
    {
        byte[] original = NativePdfXrefStreamTests.RepackNativeDocument(1, "compressed-catalog-certified");
        byte[] latest = AppendClassicObject(original, 1, Original.Value[1].Span);
        Assert.True(NativePdfStructure.TryReadUnencrypted(latest, out _));
        var source = AsModel(latest);
        var identity = await PdfPageComposer.ComposeAsync([source], [new(0, 1), new(0, 2)], "Same document");
        Assert.Equal(latest, identity.Document.Bytes.ToArray());
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([source], [new(0, 2), new(0, 1)], "Reorder", allowLoss: true));
    }

    [Fact]
    public async Task ClassicMetadataUpdatesReuseValidatedCompressedContent()
    {
        byte[] current = NativePdfXrefStreamTests.RepackNativeDocument(2);
        for (int index = 0; index < 96; index++)
            current = AppendClassicObject(current, 3, Encoding.ASCII.GetBytes($"<< /Title (Metadata revision {index}) >>"));

        Assert.True(NativePdfStructure.TryReadUnencrypted(current, out _));
        Assert.True(NativePdfStructure.TryReadPageText(current, 2, out var text, default));
        Assert.Equal("Second page 2026", text);
        var model = AsModel(current);
        Assert.Equal(2, await PdfPageComposer.GetPageCountAsync(model));
        Assert.True(NativePdfStructure.TryComposePages([model], [new(0, 2), new(0, 1)], "Ignored",
            out var rewritten, default));
        Assert.Equal(text, await DocumentOutput.ReadPdfTextAsync(rewritten.Document.Bytes, 1));
        Assert.Contains("(Metadata revision 95)", Encoding.Latin1.GetString(rewritten.Document.Bytes.AsSpan()));

        int streamNumber = Original.Value.Length;
        byte[] replaced = AppendClassicObject(current, streamNumber, "<< /Type /Unrelated >>"u8);
        Assert.False(NativePdfStructure.TryReadUnencrypted(replaced, out _));
        Assert.False(NativePdfStructure.TryReadPageText(replaced, 2, out _, default));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("history")]
    [InlineData("supplement")]
    [InlineData("encryption")]
    public void RejectsAnInvalidCompressedIndexOrRevisionPointer(string fault)
    {
        byte[] bytes = AppendPackedPage(NativePdfXrefStreamTests.RepackNativeDocument(0), hybrid: true, fault);
        Assert.False(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out _, default));
    }

    private static byte[] AppendPackedPage(byte[] original, bool hybrid, string fault = "")
    {
        using var output = new MemoryStream();
        output.Write(original);
        int stream = Original.Value.Length + 2, xref = stream + 1, size = xref + 1;
        int bodyOffset = checked((int)output.Position);
        byte[] header = "5 0 "u8.ToArray();
        byte[] body = [.. header, .. Original.Value[6].Span, (byte)'\n'];
        WriteStream(output, stream, $"/Type /ObjStm /N 1 /First {header.Length}", body);
        int index = checked((int)output.Position);
        int previous = LastXref(original);
        byte[] rows = hybrid
            ? Entry(2, stream, fault == "index" ? 1 : 0)
            : [.. Entry(2, stream, 0), .. Entry(1, bodyOffset, 0), .. Entry(1, index, 0)];
        string changed = hybrid ? "5 1" : $"5 1 {stream} 2";
        string trailer = $"/Size {size} /Root 1 0 R /Info 3 0 R /Prev {(fault == "history" ? previous + 1 : previous)}";
        if (!hybrid && fault == "encryption") trailer += " /Encrypt null";
        byte[] encoded = Compress(rows);
        WriteStream(output, xref, $"/Type /XRef /W [1 4 2] /Index [{changed}] /Filter /FlateDecode " +
            (hybrid ? $"/Size {size}" : trailer), encoded);
        if (!hybrid)
        {
            Write(output, $"startxref\n{index}\n%%EOF\n");
            return output.ToArray();
        }
        int table = checked((int)output.Position);
        Write(output, $"xref\n5 1\n0000000000 65535 f \n{stream} 2\n{bodyOffset:D10} 00000 n \n{index:D10} 00000 n \n");
        if (fault == "encryption") trailer += " /Encrypt null";
        Write(output, $"trailer\n<< {trailer} /XRefStm {(fault == "supplement" ? index + 1 : index)} >>\nstartxref\n{table}\n%%EOF\n");
        return output.ToArray();
    }

    private static byte[] AppendClassicObject(byte[] original, int number, ReadOnlySpan<byte> body)
    {
        using var output = new MemoryStream();
        output.Write(original);
        int address = checked((int)output.Position);
        Write(output, $"{number} 0 obj\n");
        output.Write(body);
        Write(output, "\nendobj\n");
        int table = checked((int)output.Position);
        Write(output, $"xref\n{number} 1\n{address:D10} 00000 n \ntrailer\n" +
            $"<< /Size {Original.Value.Length + 2} /Root 1 0 R /Info 3 0 R /Prev {LastXref(original)} >>\nstartxref\n{table}\n%%EOF\n");
        return output.ToArray();
    }

    private static byte[] Entry(byte type, int address, int detail)
    {
        byte[] row = new byte[7];
        row[0] = type;
        BinaryPrimitives.WriteInt32BigEndian(row.AsSpan(1), address);
        BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(5), (ushort)detail);
        return row;
    }

    private static void WriteStream(MemoryStream output, int number, string fields, byte[] data)
    {
        Write(output, $"{number} 0 obj\n<< {fields} /Length {data.Length} >>\nstream\n");
        output.Write(data);
        Write(output, "\nendstream\nendobj\n");
    }

    private static int LastXref(byte[] source)
    {
        int marker = source.AsSpan().LastIndexOf("\nstartxref\n"u8) + "\nstartxref\n"u8.Length;
        var cursor = new NativePdfStructureCursor(source, marker, source.Length, new(default));
        return cursor.ReadUnsigned();
    }

    private static byte[] Compress(byte[] input)
    {
        using var output = new MemoryStream();
        using (var stream = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
            stream.Write(input);
        return output.ToArray();
    }

    private static void Write(MemoryStream output, string text) => output.Write(Encoding.ASCII.GetBytes(text));
    private static PdfModel AsModel(byte[] bytes) => new(Guid.NewGuid(), ImmutableArray.Create(bytes));
}
