using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using static System.Buffers.Binary.BinaryPrimitives;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class BinaryWordTests
{
    [Theory]
    [InlineData(512, false)]
    [InlineData(4096, true)]
    public async Task LoadsMixedEncodingPiecesInLogicalOrderAndMapsDirectFormatting(int sectorSize, bool useSecondTable)
    {
        using var stream = new MemoryStream(WordFile(sectorSize, useSecondTable));
        await using var session = await WordSdk.OpenAsync(stream, new("word.data"));
        Assert.Equal(WorksFormat.Doc, session.SourceFormat);
        Assert.Equal(WorksFormat.Doc, DocumentStore.FormatForPath("Notes.DOC"));
        var document = WordSdk.GetDocument(session);
        Assert.Equal(["Café – 审批 😀", "Second"], document.Paragraphs.Select(item => item.Text));
        Assert.Collection(document.Paragraphs[0].Runs,
            run => { Assert.Equal("Café – ", run.Text); Assert.True(run.Format.Bold); },
            run => { Assert.Equal("审批 😀", run.Text); Assert.False(run.Format.Bold); });
    }

    [Fact]
    public async Task LegacyFileRemainsIdenticalWhileEditedContentMigrates()
    {
        var original = WordFile(512, true);
        string source = Path.Combine(Path.GetTempPath(), $"Works-{Guid.NewGuid():N}.doc");
        string target = Path.ChangeExtension(source, ".docx");
        try
        {
            await File.WriteAllBytesAsync(source, original);
            await using var session = await WordSdk.OpenAsync(source);
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, WorksFormat.Doc);
            Assert.Equal(original, copy.ToArray());
            Assert.True(WordSdk.ApplyReplace(session, WordSdk.PreviewReplace(session, new("Second"), "Revision")).Changed);

            Assert.True(session.PreviewSave(source).RequiresNewDestination);
            using var blocked = new MemoryStream();
            var streamError = await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveCopyAsync(blocked, WorksFormat.Doc, allowLoss: true));
            Assert.Contains(streamError.Notices, notice => notice.Code == "DOC-BINARY-CONVERT");
            Assert.Empty(blocked.ToArray());
            var fileError = await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveAsync(source, new SaveOptions(AllowLoss: true)));
            Assert.Contains(fileError.Notices, notice => notice.Code == "DOC-BINARY-CONVERT");

            Assert.Equal(WorksFormat.Docx, (await session.SaveAsync(target)).Format);
            await using var reopened = await WordSdk.OpenAsync(target);
            Assert.Equal("Revision", WordSdk.GetDocument(reopened).Paragraphs[1].Text);
            Assert.Equal(original, await File.ReadAllBytesAsync(source));
        }
        finally { File.Delete(source); File.Delete(target); }
    }

    [Fact]
    public async Task LegacyTemplateCreatesASeparateDocument()
    {
        using var input = new MemoryStream(WordFile(512, true, flags: 1));
        await using var template = await WordSdk.OpenAsync(input, new("Planning.dot"));
        Assert.Equal(WorksFormat.Dot, template.SourceFormat);
        Assert.Equal(WorksFormat.Dot, DocumentStore.FormatForPath("Planning.DOT"));
        await using var newDocument = WordSdk.CreateFromTemplate(template);
        Assert.NotEqual(template.DocumentId, newDocument.DocumentId);
        Assert.Null(newDocument.SourceFormat);
        Assert.Equal("Café – 审批 😀", WordSdk.GetDocument(newDocument).Paragraphs[0].Text);
    }

    [Theory]
    [InlineData(0x0100)]
    [InlineData(0x8100)]
    public async Task EncryptedLegacyFilesFailBeforeReadingText(int flags)
    {
        using var input = new MemoryStream(WordFile(512, true, (ushort)flags));
        await Assert.ThrowsAsync<WorksSdkException>(() => WordSdk.OpenAsync(input, new("Locked.doc")));
    }

    private static byte[] WordFile(int sectorSize, bool useSecondTable, ushort flags = 0)
    {
        const int firstOffset = 1600, secondOffset = 1400, formattingPage = 4;
        const int fibLongs = 64, directory = 154;
        byte[] western = [0x43, 0x61, 0x66, 0xe9, 0x20, 0x96, 0x20];
        const string unicode = "审批 😀\rSecond\r";
        var word = new byte[2560];
        WriteUInt16LittleEndian(word, 0xa5ec);
        WriteUInt16LittleEndian(word.AsSpan(2), 0x00c1);
        WriteUInt16LittleEndian(word.AsSpan(10), (ushort)(flags | (useSecondTable ? 0x0200 : 0)));
        WriteInt32LittleEndian(word.AsSpan(24), int.MinValue); // The reserved FibBase field is ignored.
        WriteUInt16LittleEndian(word.AsSpan(32), 14);
        WriteUInt16LittleEndian(word.AsSpan(62), 22);
        WriteInt32LittleEndian(word.AsSpan(fibLongs + 3 * 4), western.Length + unicode.Length);
        WriteUInt16LittleEndian(word.AsSpan(152), 93);
        western.CopyTo(word, firstOffset);
        Encoding.Unicode.GetBytes(unicode).CopyTo(word, secondOffset);

        var table = new byte[45];
        table[0] = 2;
        WriteInt32LittleEndian(table.AsSpan(1), 28);
        WriteInt32LittleEndian(table.AsSpan(9), western.Length);
        WriteInt32LittleEndian(table.AsSpan(13), western.Length + unicode.Length);
        WriteUInt32LittleEndian(table.AsSpan(19), 0x4000_0000 | (firstOffset * 2));
        WriteInt32LittleEndian(table.AsSpan(27), secondOffset);
        WriteInt32LittleEndian(word.AsSpan(directory + 33 * 8 + 4), 33);

        WriteInt32LittleEndian(word.AsSpan(directory + 12 * 8), 33);
        WriteInt32LittleEndian(word.AsSpan(directory + 12 * 8 + 4), 12);
        WriteInt32LittleEndian(table.AsSpan(33), firstOffset);
        WriteInt32LittleEndian(table.AsSpan(37), firstOffset + western.Length);
        WriteInt32LittleEndian(table.AsSpan(41), formattingPage);
        var page = word.AsSpan(formattingPage * 512);
        WriteInt32LittleEndian(page, firstOffset);
        WriteInt32LittleEndian(page[4..], firstOffset + western.Length);
        page[8] = 7;
        page[14] = 3;
        WriteUInt16LittleEndian(page[15..], 0x0835);
        page[17] = 1;
        page[^1] = 1;

        return MiniCompoundFixture.Create("WordDocument", word, useSecondTable ? "1Table" : "0Table", table, sectorSize);
    }
}
