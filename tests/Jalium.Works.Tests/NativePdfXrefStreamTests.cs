using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfXrefStreamTests
{
    private static readonly Lazy<byte[]> Classic = new(CreateNativeDocument);
    internal static byte[] ClassicDocument() => Classic.Value;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ReadsStreamPageTreeAndMakesCompressedFontsAvailableToTextAndComposition(int encoding)
    {
        byte[] bytes = RepackNativeDocument(encoding);
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out var original));
        Assert.Equal(new[]
        {
            new NativePdfPageMetadata(new(0, 0, 280, 220), new(0, 0, 280, 220), 0),
            new NativePdfPageMetadata(new(0, 0, 260, 210), new(0, 0, 260, 210), 0)
        }, original!.Pages.ToArray());
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 2, out var second, default));
        Assert.Equal("Second page 2026", second);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 2, out var searchable, default));
        Assert.Equal(2, searchable.Length);

        var model = AsModel(bytes);
        Assert.Equal(2, await PdfPageComposer.GetPageCountAsync(model));
        var selection = ImmutableArray.Create(new PdfPagePlacement(0, 2, 1, new(12, 20, 16, 21)));
        Assert.True(NativePdfStructure.TryComposePages([model], selection, "Native extraction", out var extracted, default));
        byte[] output = extracted!.Document.Bytes.ToArray();
        Assert.True(NativePdfStructure.TryReadUnencrypted(output, out var geometry));
        Assert.Equal(new NativePdfPageMetadata(new(0, 0, 260, 210), new(12, 21, 244, 190), 90), Assert.Single(geometry!.Pages));
        Assert.True(NativePdfStructure.TryReadPageText(output, 1, out var text, default));
        Assert.Equal(second, text);
        Assert.False(extracted.Compatibility.RequiresConfirmation);
        var publicComposition = await PdfPageComposer.ComposeAsync([model], selection, "Native extraction");
        Assert.Equal(output, publicComposition.Document.Bytes.ToArray());

        var identity = await PdfPageComposer.ComposeAsync([model], [new(0, 1), new(0, 2)], "Unchanged");
        Assert.Equal(bytes, identity.Document.Bytes.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsSparseIndexAndValidZeroWidths(bool physicalOffsetsWithWrapper)
    {
        using var stream = new MemoryStream();
        if (physicalOffsetsWithWrapper)
            Write(stream, "% Transport wrapper for a file indexed from byte zero\n");
        Write(stream, "%PDF-1.5\n");
        int[] offsets =
        [
            WriteObject(stream, 1, "<< /Type /Catalog /Pages 2 0 R >>"u8),
            WriteObject(stream, 2, "<< /Type /Pages /Kids [3 0 R] /Count 1 /MediaBox [-20 10 235 205] /Rotate -90 >>"u8),
            WriteObject(stream, 3, "<< /Type /Page /Parent 2 0 R /Resources << >> >>"u8),
            (int)stream.Position
        ];
        var rows = new byte[offsets.Length * 4];
        for (int index = 0; index < offsets.Length; index++)
            BinaryPrimitives.WriteInt32BigEndian(rows.AsSpan(index * 4), offsets[index]);
        WriteStream(stream, 4, "/Type /XRef /Root 1 0 R /Size 5 /Index [1 2 3 2] /W [0 4 0]", rows);
        WriteTail(stream, offsets[^1]);
        Assert.True(NativePdfStructure.TryReadUnencrypted(stream.ToArray(), out var metadata));
        Assert.Equal(new NativePdfPageMetadata(new(-20, 10, 235, 205), new(-20, 10, 235, 205), 270), Assert.Single(metadata!.Pages));
    }

    [Theory]
    [InlineData("encrypted")]
    [InlineData("incremental")]
    [InlineData("hybrid")]
    [InlineData("external")]
    [InlineData("unknown-filter")]
    [InlineData("overlapping-sections")]
    [InlineData("bad-width")]
    [InlineData("invalid-self")]
    [InlineData("short-data")]
    [InlineData("bad-checksum")]
    [InlineData("incorrect-predictor")]
    [InlineData("unsupported-type")]
    [InlineData("invalid-object-index")]
    [InlineData("invalid-first")]
    [InlineData("nested-stream")]
    [InlineData("indirect-body")]
    [InlineData("extends")]
    public void RejectsUnsupportedAndInconsistentStreamGraphs(string variation)
    {
        byte[] bytes = RepackNativeDocument(encoding: 2, variation);
        Assert.False(NativePdfStructure.TryReadUnencrypted(bytes, out var metadata));
        Assert.Null(metadata);
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 1, out _, default));
        Assert.False(NativePdfStructure.TryComposePages([AsModel(bytes)], [new(0, 1, 1)], "Selection", out _, default));
    }

    [Fact]
    public void CancellationStillInterruptsTheNativeProbe()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var bytes = RepackNativeDocument(encoding: 2);
        Assert.Throws<OperationCanceledException>(() => NativePdfStructure.TryReadUnencrypted(bytes, out _, cancelled.Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData("unused-base")]
    public async Task ReadsLinkedObjectStreamsAndRequiresConsentBeforeFlatteningTheirCollection(string variant)
    {
        byte[] bytes = CreateObjectStreamCollection(variant);
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out var metadata));
        Assert.Equal(2, metadata!.Pages.Length);
        Assert.True(NativePdfStructure.TryReadPageText(bytes, 2, out string? text, default));
        Assert.Equal("Second page 2026", text);
        Assert.True(NativePdfStructure.TryReadSearchPages(bytes, 2, out var search, default));
        Assert.Equal(2, search.Length);
        var model = AsModel(bytes);
        Assert.Equal(2, await PdfPageComposer.GetPageCountAsync(model));
        var identity = await PdfPageComposer.ComposeAsync([model], [new(0, 1), new(0, 2)], "Collection identity");
        Assert.Equal(bytes, identity.Document.Bytes.ToArray());
        foreach (ImmutableArray<PdfPagePlacement> plan in new[]
        {
            ImmutableArray.Create(new PdfPagePlacement(0, 2, 1, new(12, 20, 16, 21))),
            ImmutableArray.Create(new PdfPagePlacement(0, 2), new PdfPagePlacement(0, 1)),
        })
        {
            var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
                PdfPageComposer.ComposeAsync([model], plan, "Flatten object stream collection"));
            var notice = Assert.Single(warning.Preview.Notices);
            Assert.Equal("PDF-OBJECT-STREAM-COLLECTIONS", notice.Code);
            Assert.Equal("源文件 1", notice.Location);
            Assert.Equal(CompatibilityImpact.PotentialLoss, notice.Impact);
            Assert.True(NativePdfStructure.TryComposePages([model], plan, "Flatten object stream collection",
                out var managed, default, allowLoss: true));
            var result = await PdfPageComposer.ComposeAsync([model], plan, "Flatten object stream collection", allowLoss: true);
            Assert.Equal<CompatibilityNotice>(warning.Preview.Notices, result.Compatibility.Notices);
            Assert.Equal(managed!.Document.Bytes.ToArray(), result.Document.Bytes.ToArray());
            Assert.Equal(plan.Length, result.PageCount);
            Assert.DoesNotContain("/Extends", Encoding.Latin1.GetString(result.Document.Bytes.AsSpan()));
            Assert.True(NativePdfStructure.TryReadPageText(result.Document.Bytes.AsMemory(), 1, out string? kept, default));
            Assert.Equal("Second page 2026", kept);
        }
    }

    [Fact]
    public async Task MergingACollectionOnlyWarnsForTheSourceWhoseLinksWouldBeRemoved()
    {
        var linked = AsModel(CreateObjectStreamCollection());
        var ordinary = AsModel(Classic.Value);
        ImmutableArray<PdfPagePlacement> plan = [new(1, 1), new(0, 2)];
        var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([linked, ordinary], plan, "Merged source"));
        Assert.Equal("源文件 1", Assert.Single(warning.Preview.Notices).Location);
        Assert.True(NativePdfStructure.TryComposePages([linked, ordinary], plan, "Merged source", out var managed,
            default, allowLoss: true));
        Assert.Equal("PDF-OBJECT-STREAM-COLLECTIONS", Assert.Single(managed!.Compatibility.Notices).Code);
        var unused = await PdfPageComposer.ComposeAsync([linked, ordinary], [new(1, 2)], "Unselected linked source");
        Assert.Empty(unused.Compatibility.Notices);
    }

    [Fact]
    public async Task ExcerptOmitsACatalogAliasToDocumentInfoAfterCollectionLossConsent()
    {
        var source = AsModel(CreateObjectStreamCollection("compatibility-catalog"));
        ImmutableArray<PdfPagePlacement> plan = [new(0, 2)];
        var warning = await Assert.ThrowsAsync<CompatibilityException>(() =>
            PdfPageComposer.ComposeAsync([source], plan, "Collection excerpt"));
        Assert.Equal("PDF-OBJECT-STREAM-COLLECTIONS", Assert.Single(warning.Preview.Notices).Code);
        Assert.True(NativePdfStructure.TryComposePages([source], plan, "Collection excerpt", out var managed,
            default, allowLoss: true));
        var excerpt = await PdfPageComposer.ComposeAsync([source], plan, "Collection excerpt", allowLoss: true);
        Assert.Equal<CompatibilityNotice>(warning.Preview.Notices, excerpt.Compatibility.Notices);
        Assert.Equal(managed!.Document.Bytes.ToArray(), excerpt.Document.Bytes.ToArray());
        Assert.Equal(1, excerpt.PageCount);
        string bytes = Encoding.Latin1.GetString(excerpt.Document.Bytes.AsSpan());
        Assert.DoesNotContain("/Extends", bytes);
        Assert.DoesNotContain("/JL_IndirectState", bytes);
        Assert.Equal("Second page 2026", await DocumentOutput.ReadPdfTextAsync(excerpt.Document.Bytes, 1));
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("external-base")]
    [InlineData("nonzero-generation")]
    [InlineData("wrong-xref-owner")]
    public void DeclinesInvalidObjectStreamCollectionLinks(string variant)
    {
        byte[] bytes = CreateObjectStreamCollection(variant);
        Assert.False(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        Assert.False(NativePdfStructure.TryReadPageText(bytes, 2, out _, default));
    }

    [Theory]
    [InlineData("base-signature")]
    [InlineData("unused-signature-base")]
    public async Task ObservesSignatureBodiesInReachableAndUnindexedObjectStreamAncestors(string variant)
    {
        byte[] bytes = CreateObjectStreamCollection(variant);
        Assert.True(NativePdfStructure.TryReadUnencrypted(bytes, out _));
        Assert.True(NativePdfStructure.TryReadPageCount(bytes, out int count, out _, out bool signed, default));
        Assert.Equal(2, count);
        Assert.True(signed);
        var model = AsModel(bytes);
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([model], [new(0, 1, 1)], "Signed source"));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([model], [new(0, 1, 1)], "Signed source", allowLoss: true));
        var identity = await PdfPageComposer.ComposeAsync([model], [new(0, 1), new(0, 2)], "Preserve signature");
        Assert.Equal(bytes, identity.Document.Bytes.ToArray());
    }

    internal static byte[] CreateObjectStreamCollection(string variant = "")
    {
        var originals = ReadClassicBodies(Classic.Value);
        int baseStream = originals.Length, extension = baseStream + 1, xref = extension + 1, dormant = xref + 1, size = dormant + 1;
        bool unused = variant is "unused-base" or "external-base" or "unused-signature-base";
        bool signature = variant is "base-signature" or "unused-signature-base";
        using var pdf = new MemoryStream();
        Write(pdf, "%PDF-1.7\n");
        var entries = new (int Kind, int Address, int Detail)[size];
        entries[0] = (0, 0, 65_535);
        int[] packed = Enumerable.Range(1, originals.Length - 1)
            .Where(number => number <= 6 || originals[number].Span.IndexOf("/Type /Font"u8) >= 0 &&
                originals[number].Span.IndexOf("\nstream\n"u8) < 0).ToArray();
        var compressed = packed.ToHashSet();
        for (int number = 1; number < baseStream; number++)
            if (!compressed.Contains(number))
                entries[number] = (1, WriteObject(pdf, number, originals[number].Span), 0);
        WriteCollectionMember(baseStream, unused ? [] : packed[..3], unused || signature,
            variant == "cycle" ? $" /Extends {extension} 0 R" :
            variant == "external-base" ? " /FDecodeParms << >>" : "");
        WriteCollectionMember(extension, unused ? packed : packed[3..], includeDormant: false,
            $" /Extends {baseStream} {(variant == "nonzero-generation" ? 1 : 0)} R");
        if (variant == "wrong-xref-owner") entries[packed[0]] = (2, extension, 0);
        int startxref = (int)pdf.Position;
        entries[xref] = (1, startxref, 0);
        byte[] rows = new byte[size * 7];
        for (int number = 0; number < size; number++)
        {
            int start = number * 7;
            var item = entries[number];
            rows[start] = (byte)item.Kind;
            BinaryPrimitives.WriteInt32BigEndian(rows.AsSpan(start + 1, 4), item.Address);
            BinaryPrimitives.WriteUInt16BigEndian(rows.AsSpan(start + 5, 2), (ushort)item.Detail);
        }
        WriteStream(pdf, xref, $"/Type /XRef /Size {size} /Root 1 0 R /Info 3 0 R /W [1 4 2] /Filter /FlateDecode", Compress(rows));
        WriteTail(pdf, startxref);
        return pdf.ToArray();

        void WriteCollectionMember(int container, int[] members, bool includeDormant, string extra)
        {
            using var offsets = new MemoryStream();
            using var bodies = new MemoryStream();
            for (int index = 0; index < members.Length; index++)
            {
                int number = members[index];
                entries[number] = (2, container, index);
                Write(offsets, $"{number} {bodies.Position} ");
                bodies.Write(number == 1 && variant == "compatibility-catalog"
                    ? "<< /Type /Catalog /Pages 2 0 R /JL_IndirectState 3 0 R >>"u8 : originals[number].Span);
                bodies.WriteByte((byte)'\n');
            }
            if (includeDormant)
            {
                if (variant == "base-signature") entries[dormant] = (2, container, members.Length);
                Write(offsets, $"{dormant} {bodies.Position} ");
                Write(bodies, signature ? "<< /Type /Sig /ByteRange [0 20 30 40] /Contents <00> >>" : "(Unused collection member)");
            }
            int count = members.Length + (includeDormant ? 1 : 0);
            int first = (int)offsets.Length;
            entries[container] = (1, WriteStream(pdf, container, $"/Type /ObjStm /N {count} /First {first} /Filter /FlateDecode{extra}",
                Compress([.. offsets.ToArray(), .. bodies.ToArray()])), 0);
        }
    }

    internal static byte[] RepackNativeDocument(int encoding, string variation = "")
    {
        var originals = ReadClassicBodies(Classic.Value);
        int objectStream = originals.Length, xref = objectStream + 1, size = xref + 1;
        using var pdf = new MemoryStream();
        Write(pdf, "%PDF-1.7\n");
        var entries = new (int Type, int Address, int Detail)[size];
        entries[0] = (0, 0, 65_535);
        int[] packed = Enumerable.Range(1, originals.Length - 1).Where(IsPacked).Reverse().ToArray();
        using var offsets = new MemoryStream();
        using var bodies = new MemoryStream();
        for (int index = 0; index < packed.Length; index++)
        {
            int number = packed[index];
            entries[number] = (2, objectStream, index);
            Write(offsets, $"{number} {bodies.Position} ");
            var body = index == 0 && variation == "nested-stream" ? "<< /Length 3 >>\nstream\nabc\nendstream"u8 :
                index == 0 && variation == "indirect-body" ? "1 0 R"u8 :
                number == 1 && variation == "compressed-catalog-certified" ? "<< /Type /Catalog /Pages 2 0 R /Perms << >> >>"u8 :
                originals[number].Span;
            bodies.Write(body);
            bodies.WriteByte((byte)'\n');
        }
        for (int number = 1; number < objectStream; number++)
            if (entries[number].Type == 0)
                entries[number] = (1, WriteObject(pdf, number, originals[number].Span), 0);

        int first = (int)offsets.Length;
        byte[] encodedObjects = Compress([.. offsets.ToArray(), .. bodies.ToArray()]);
        string objectFields = $"/Type /ObjStm /N {packed.Length} /First {(variation == "invalid-first" ? first + 1 : first)} /Filter [/FlateDecode] /DecodeParms [null]";
        if (variation == "extends") objectFields += " /Extends 1 0 R";
        entries[objectStream] = (1, WriteStream(pdf, objectStream, objectFields, encodedObjects), 0);
        int startxref = (int)pdf.Position;
        entries[xref] = (variation == "unsupported-type" ? 3 : 1, startxref + (variation == "invalid-self" ? 1 : 0), 0);
        if (variation == "invalid-object-index") entries[packed[0]].Detail = packed.Length;

        const int columns = 7;
        var rows = new byte[(columns + (encoding == 2 ? 1 : 0)) * size];
        Span<byte> previous = stackalloc byte[columns], current = stackalloc byte[columns];
        previous.Clear();
        int position = 0;
        foreach (var entry in entries)
        {
            current[0] = (byte)entry.Type;
            BinaryPrimitives.WriteInt32BigEndian(current[1..], entry.Address);
            BinaryPrimitives.WriteUInt16BigEndian(current[5..], (ushort)entry.Detail);
            if (encoding == 2)
            {
                rows[position++] = (byte)(variation == "incorrect-predictor" ? 5 : 2);
                for (int column = 0; column < columns; column++)
                    rows[position++] = unchecked((byte)(current[column] - previous[column]));
                current.CopyTo(previous);
            }
            else
            {
                current.CopyTo(rows.AsSpan(position));
                position += columns;
            }
        }
        if (variation == "short-data") rows = rows[..^1];
        byte[] payload = encoding == 0 ? rows : Compress(rows);
        if (variation == "bad-checksum") payload[^1] ^= 1;
        string fields = $"/Type /XRef /Size {size} /Root 1 0 R /Info 3 0 R /W {(variation == "bad-width" ? "[1 9 2]" : "[1 4 2]")}" +
            " /ID [<ABCDEF0123456789ABCDEF0123456789> <ABCDEF0123456789ABCDEF0123456789>]";
        if (encoding > 0) fields += variation == "unknown-filter" ? " /Filter /RunLengthDecode" : " /Filter /FlateDecode";
        if (encoding == 2) fields += $" /DecodeParms << /Columns {columns} /Predictor 12 >>";
        fields += variation switch
        {
            "encrypted" => " /En#63rypt null",
            "incremental" => " /Prev 10",
            "hybrid" => " /XRefStm 10",
            "external" => " /FDecodeParms << >>",
            "overlapping-sections" => $" /Index [0 {size} 1 1]",
            _ => ""
        };
        WriteStream(pdf, xref, fields, payload);
        WriteTail(pdf, startxref);
        return pdf.ToArray();

        bool IsPacked(int number)
        {
            var body = originals[number].Span;
            return number <= 6 || body.IndexOf("/Type /Font"u8) >= 0 && body.IndexOf("\nstream\n"u8) < 0;
        }
    }

    internal static ReadOnlyMemory<byte>[] ReadClassicBodies(byte[] bytes)
    {
        int indexOffset = bytes.AsSpan().LastIndexOf("\nxref\n"u8) + 1;
        var cursor = new NativePdfStructureCursor(bytes, indexOffset, bytes.Length, new(default));
        cursor.ExpectKeyword("xref"u8);
        Assert.Equal(0, cursor.ReadUnsigned());
        int count = cursor.ReadUnsigned();
        Assert.False(cursor.ReadXrefLine().InUse);
        var offsets = new (int Object, int Offset)[count - 1];
        for (int number = 1; number < count; number++)
        {
            var row = cursor.ReadXrefLine();
            Assert.True(row.InUse && row.Generation == 0);
            offsets[number - 1] = (number, row.Address);
        }
        var byOffset = offsets.OrderBy(entry => entry.Offset).ToArray();
        var output = new ReadOnlyMemory<byte>[count];
        for (int index = 0; index < byOffset.Length; index++)
        {
            var entry = byOffset[index];
            int end = index + 1 == byOffset.Length ? indexOffset : byOffset[index + 1].Offset;
            var value = new NativePdfStructureCursor(bytes, entry.Offset, end, new(default));
            Assert.Equal(entry.Object, value.ReadUnsigned());
            Assert.Equal(0, value.ReadUnsigned());
            value.ExpectKeyword("obj"u8);
            value.SkipTrivia();
            int start = value.Position;
            int length = bytes.AsSpan(start, end - start).LastIndexOf("\nendobj\n"u8);
            output[entry.Object] = bytes.AsMemory(start, length);
        }
        return output;
    }

    private static byte[] CreateNativeDocument()
    {
        string fontPath = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf") :
            new[] { "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/truetype/liberation2/LiberationSans-Regular.ttf" }
                .First(File.Exists);
        Assert.True(ManagedOpenTypeFace.TryOpen(File.ReadAllBytes(fontPath), 0, out var face));
        var font = new NativePdfFont(face!);
        var file = new NativePdfWriter("Compressed objects");
        Draw(file.AddPage(280, 220), "First page");
        Draw(file.AddPage(260, 210), "Second page 2026");
        using var result = new MemoryStream();
        file.Write(result);
        return result.ToArray();

        void Draw(NativePdfPage page, string text)
        {
            double x = 30;
            var glyphs = new List<NativePdfGlyph>();
            foreach (char character in text)
            {
                ushort glyph = face!.FindGlyph(character);
                glyphs.Add(new(glyph, x, 60, character.ToString()));
                x += face.GetAdvance(glyph) * 12d / face.UnitsPerEm;
            }
            page.DrawGlyphRun(font, 12, [.. glyphs], new(0, 0, 0));
        }
    }

    private static int WriteObject(MemoryStream output, int number, ReadOnlySpan<byte> body)
    {
        int address = (int)output.Position;
        Write(output, $"{number} 0 obj\n");
        output.Write(body);
        Write(output, "\nendobj\n");
        return address;
    }

    private static int WriteStream(MemoryStream output, int number, string fields, ReadOnlySpan<byte> payload)
    {
        int address = (int)output.Position;
        Write(output, $"{number} 0 obj\n<< {fields} /Length {payload.Length} >>\nstream\n");
        output.Write(payload);
        Write(output, "\nendstream\nendobj\n");
        return address;
    }

    private static byte[] Compress(ReadOnlySpan<byte> input)
    {
        using var output = new MemoryStream();
        using (var encoder = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true)) encoder.Write(input);
        return output.ToArray();
    }

    private static void WriteTail(MemoryStream output, int address) =>
        Write(output, $"startxref\n{address.ToString(CultureInfo.InvariantCulture)}\n%%EOF\n");

    private static void Write(MemoryStream output, string value) => output.Write(Encoding.ASCII.GetBytes(value));
    private static PdfModel AsModel(byte[] bytes) => new(Guid.NewGuid(), ImmutableArray.Create(bytes));
}
