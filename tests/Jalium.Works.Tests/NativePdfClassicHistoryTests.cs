using System.Collections.Immutable;
using System.Text;
using Jalium.Works.Output;
using PdfModel = Jalium.Works.Engine.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NativePdfClassicHistoryTests
{
    private static byte[] Classic => NativePdfXrefStreamTests.ClassicDocument();
    private static readonly Lazy<ReadOnlyMemory<byte>[]> Bodies = new(() => NativePdfXrefStreamTests.ReadClassicBodies(Classic));

    [Fact]
    public async Task LatestPageDictionaryReplacesTextAndGeometryWithoutRewritingHistory()
    {
        byte[] revised = Append(Classic,
            new Change(5, 0, TextBody(6)), new Change(6, 0, InheritedOffset: OriginalOffset(6)));
        var source = AsModel(revised);
        Assert.True(NativePdfStructure.TryReadUnencrypted(revised, out var frames));
        Assert.Equal(new NativePdfBox(0, 0, 260, 210), frames!.Pages[0].MediaBox);
        Assert.True(NativePdfStructure.TryReadPageText(revised, 1, out var visible, default));
        Assert.Equal("Second page 2026", visible);
        Assert.True(NativePdfStructure.TryReadSearchPages(revised, 2, out var searchable, default));
        Assert.Equal(2, searchable.Length);
        Assert.Equal(2, await PdfPageComposer.GetPageCountAsync(source));
        Assert.Equal(2, (await DocumentOutput.FindPdfAsync(source.Bytes, "Second page")).Length);

        var identity = await PdfPageComposer.ComposeAsync([source], [new(0, 1), new(0, 2)], "Unchanged");
        Assert.Equal(revised, identity.Document.Bytes.ToArray());
        Assert.True(NativePdfStructure.TryComposePages([source], [new(0, 1, 1)], "Rotation", out var managed, default));
        var rotated = await PdfPageComposer.ComposeAsync([source], [new(0, 1, 1)], "Rotation");
        Assert.True(managed!.Document.Bytes.AsSpan().SequenceEqual(rotated.Document.Bytes.AsSpan()));
        Assert.Equal("Second page 2026", await DocumentOutput.ReadPdfTextAsync(rotated.Document.Bytes, 1));
    }

    [Fact]
    public void DeletedObjectCannotBeRevivedByAnOldAddress()
    {
        byte[] deleted = DeleteFirstPage();
        Assert.True(NativePdfStructure.TryReadUnencrypted(deleted, out var frames));
        Assert.Single(frames!.Pages);
        Assert.True(NativePdfStructure.TryReadPageText(deleted, 1, out var remaining, default));
        Assert.Equal("Second page 2026", remaining);
        byte[] stale = Append(deleted,
            new Change(2, 0, PageTree("5 0 R 6 0 R", 2)), new Change(5, 0, InheritedOffset: OriginalOffset(5)));
        Assert.False(NativePdfStructure.TryReadUnencrypted(stale, out _));

        byte[] dangling = Append(deleted, new Change(2, 0, PageTree("5 0 R", 1)));
        Assert.False(NativePdfStructure.TryReadUnencrypted(dangling, out _));
    }

    [Fact]
    public void ReusingAnObjectNumberRequiresTheLiveGenerationAndNewObjectBytes()
    {
        byte[] deleted = DeleteFirstPage();
        byte[] rebound = Append(deleted, new Change(2, 0, PageTree("5 1 R 6 0 R", 2)), new Change(5, 1, TextBody(6)));
        Assert.True(NativePdfStructure.TryReadUnencrypted(rebound, out var frames));
        Assert.Equal(2, frames!.Pages.Length);
        Assert.True(NativePdfStructure.TryReadPageText(rebound, 1, out var first, default));
        Assert.Equal("Second page 2026", first);

        byte[] staleGeneration = Append(rebound, new Change(2, 0, PageTree("5 0 R 6 0 R", 2)));
        Assert.False(NativePdfStructure.TryReadUnencrypted(staleGeneration, out _));
        byte[] staleBytes = Append(deleted, new Change(2, 0, PageTree("5 1 R 6 0 R", 2)),
            new Change(5, 1, InheritedOffset: OriginalOffset(5)));
        Assert.False(NativePdfStructure.TryReadUnencrypted(staleBytes, out _));
    }

    [Theory]
    [InlineData(" /En#63rypt 7 0 R")]
    [InlineData(" /En#63rypt null")]
    [InlineData(" /XRefStm 99")]
    public void RefusesEncryptionAndHybridKeysAnywhereInTheRevisionHistory(string key)
    {
        byte[] initial = AddToTrailer(Classic, key);
        byte[] latest = Append(initial, new Change(5, 0, TextBody(6)));
        Assert.False(NativePdfStructure.TryReadUnencrypted(latest, out _));
        Assert.False(NativePdfStructure.TryReadPageText(latest, 1, out _, default));
        Assert.False(NativePdfStructure.TryComposePages([AsModel(latest)], [new(0, 1), new(0, 2)], "Unsafe history", out _, default));
    }

    [Fact]
    public async Task CertificationStillBlocksMutationAndIdentityKeepsSignatureBytes()
    {
        byte[] certified = Append(Classic, new Change(1, 0, "<< /Type /Catalog /Pages 2 0 R /Pe#72ms << >> >>"));
        Assert.True(NativePdfStructure.TryReadUnencrypted(certified, out _));
        var source = AsModel(certified);
        var identity = await PdfPageComposer.ComposeAsync([source], [new(0, 1), new(0, 2)], "Unchanged certification");
        Assert.Equal(certified, identity.Document.Bytes.ToArray());
        Assert.Throws<NotSupportedException>(() =>
            NativePdfStructure.TryComposePages([source], [new(0, 1, 1), new(0, 2)], "Rotate", out _, default));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([source], [new(0, 1, 1), new(0, 2)], "Rotate", allowLoss: true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(80)]
    [InlineData(254)]
    public async Task HistoricalCertificationCannotBeStrippedByAnUnsignedCatalogReplacement(int trailingUpdates)
    {
        byte[] certified = Append(Classic, new Change(1, 0, "<< /Type /Catalog /Pages 2 0 R /Perms << >> >>"));
        byte[] edited = Append(certified, new Change(1, 0, "<< /Type /Catalog /Pages 2 0 R >>"));
        for (int index = 0; index < trailingUpdates; index++)
            edited = Append(edited, new Change(3, 0, $"<< /Title (Later revision {index}) >>"));
        Assert.Equal(trailingUpdates < 254, NativePdfStructure.TryReadUnencrypted(edited, out _));
        Assert.True(NativePdfStructure.TryReadPageCount(edited, out int count, out _, out bool signed, default));
        Assert.Equal(2, count);
        Assert.True(signed);
        var source = AsModel(edited);
        var identity = await PdfPageComposer.ComposeAsync([source], [new(0, 1), new(0, 2)], "Immutable");
        Assert.Equal(edited, identity.Document.Bytes.ToArray());
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([source], [new(0, 2)], "Excerpt", allowLoss: true));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            PdfPageComposer.ComposeAsync([source], [new(0, 2), new(0, 1)], "Order", allowLoss: true));
    }

    [Fact]
    public void BoundsRevisionChainAndValidatesHistoricalTailOffsets()
    {
        byte[] revised = Classic;
        for (int update = 0; update < 255; update++)
            revised = Append(revised, new Change(3, 0, $"<< /Title (Update {update}) >>"));
        Assert.True(NativePdfStructure.TryReadUnencrypted(revised, out _));
        byte[] overflow = Append(revised, new Change(3, 0, "<< /Title (Outside budget) >>"));
        Assert.False(NativePdfStructure.TryReadUnencrypted(overflow, out _));

        byte[] wrongTail = Classic.ToArray();
        int marker = wrongTail.AsSpan().LastIndexOf("\nstartxref\n"u8) + "\nstartxref\n"u8.Length;
        wrongTail[marker] = wrongTail[marker] == '9' ? (byte)'8' : (byte)(wrongTail[marker] + 1);
        Assert.False(NativePdfStructure.TryReadUnencrypted(Append(wrongTail, new Change(5, 0, TextBody(6))), out _));
    }

    [Theory]
    [InlineData(17)]
    [InlineData(240)]
    [InlineData(300)]
    public async Task ReadsAndOrganizesUnsignedExtendedHistoriesNatively(int updates)
    {
        byte[] revised = Classic;
        for (int index = 0; index < updates; index++)
            revised = Append(revised, new Change(3, 0, $"<< /Title (Revision {index}) >>"));
        var source = AsModel(revised);
        bool withinTextBudget = updates < 256;
        Assert.Equal(withinTextBudget, NativePdfStructure.TryReadUnencrypted(revised, out _));
        Assert.Equal(withinTextBudget, NativePdfStructure.TryReadPageText(revised, 2, out var second, default));
        if (withinTextBudget) Assert.Equal("Second page 2026", second);
        Assert.Equal(2, await PdfPageComposer.GetPageCountAsync(source));
        ImmutableArray<PdfPagePlacement> pages = [new(0, 2), new(0, 1)];
        Assert.True(NativePdfStructure.TryComposePages([source], pages, "Order", out var native, default));
        var changed = await PdfPageComposer.ComposeAsync([source], pages, "Order");
        Assert.Equal(native.Document.Bytes.ToArray(), changed.Document.Bytes.ToArray());
        Assert.Equal("Second page 2026", await DocumentOutput.ReadPdfTextAsync(changed.Document.Bytes, 1));
        using var oracle = PdfSharp.Pdf.IO.PdfReader.Open(new MemoryStream(changed.Document.Bytes.ToArray()),
            PdfSharp.Pdf.IO.PdfDocumentOpenMode.Import);
        Assert.Equal($"Revision {updates - 1}", oracle.Info.Title);
    }

    private static byte[] DeleteFirstPage() => Append(Classic, new Change(2, 0, PageTree("6 0 R", 1)), new Change(5, 1));

    private static string PageTree(string kids, int count) => $"<< /Type /Pages /Count {count} /Kids [{kids}] >>";

    private static string TextBody(int number) => Encoding.ASCII.GetString(Bodies.Value[number].Span);

    private static int OriginalOffset(int number)
    {
        var cursor = new NativePdfStructureCursor(Classic, XrefOffset(Classic), Classic.Length, new(default));
        cursor.ExpectKeyword("xref"u8);
        Assert.Equal(0, cursor.ReadUnsigned());
        Assert.True(cursor.ReadUnsigned() > number);
        for (int index = 0; index < number; index++) cursor.ReadXrefLine();
        return cursor.ReadXrefLine().Address;
    }

    private static byte[] AddToTrailer(byte[] original, string entry)
    {
        int marker = original.AsSpan().LastIndexOf(" >>\nstartxref\n"u8);
        Assert.True(marker > 0);
        return [.. original.AsSpan(0, marker), .. Encoding.ASCII.GetBytes(entry), .. original.AsSpan(marker)];
    }

    private sealed record Change(int Number, int Generation, string? Body = null, int? InheritedOffset = null);

    private static byte[] Append(byte[] original, params Change[] changes)
    {
        using var output = new MemoryStream();
        output.Write(original);
        var rows = new List<(int Object, int Generation, int Address, bool InUse)>();
        foreach (var change in changes.OrderBy(change => change.Number))
        {
            int offset = change.InheritedOffset ?? 0;
            if (change.Body is { } body)
            {
                offset = (int)output.Position;
                Write(FormattableString.Invariant($"{change.Number} {change.Generation} obj\n{body}\nendobj\n"));
            }
            rows.Add((change.Number, change.Generation, offset, offset != 0));
        }
        int xref = (int)output.Position;
        Write("xref\n");
        foreach (var item in rows)
            Write(FormattableString.Invariant($"{item.Object} 1\n{item.Address:D10} {item.Generation:D5} {(item.InUse ? 'n' : 'f')} \n"));
        Write(FormattableString.Invariant($"trailer\n<< /Size {Bodies.Value.Length} /Root 1 0 R /Info 3 0 R /Prev {XrefOffset(original)} >>\nstartxref\n{xref}\n%%EOF\n"));
        return output.ToArray();

        void Write(string value) => output.Write(Encoding.ASCII.GetBytes(value));
    }

    private static int XrefOffset(byte[] bytes) => bytes.AsSpan().LastIndexOf("\nxref\n"u8) + 1;
    private static PdfModel AsModel(byte[] bytes) => new(Guid.NewGuid(), ImmutableArray.Create(bytes));
}
