using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using static System.Buffers.Binary.BinaryPrimitives;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class BinaryPresentationTests
{
    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public async Task LoadsTheCurrentRevisionInCompoundFilesWithEitherSectorSize(int sectorSize)
    {
        using var input = new MemoryStream(Presentation(sectorSize));
        await using var session = await PowerPointSdk.OpenAsync(input, new("presentation.data"));
        Assert.Equal(WorksFormat.Ppt, session.SourceFormat);
        Assert.Equal(WorksFormat.Ppt, DocumentStore.FormatForPath("Presentation.PPT"));
        var deck = PowerPointSdk.GetDocument(session);
        Assert.Equal(720, deck.Width);
        Assert.Equal(405, deck.Height);
        var first = Assert.Single(deck.Slides);
        Assert.True(first.Hidden);
        Assert.Equal(new SlideTransition(SlideTransitionKind.Fade, 500, AdvanceOnClick: false, AdvanceAfterMilliseconds: 3250),
            first.Transition);
        Assert.Equal("会议纪要", first.Notes);
        var title = Assert.Single(first.Objects);
        Assert.Equal("年度计划", title.Text);
        Assert.Equal(new LogicalBounds(34, 26, 120, 42), title.Bounds);
        var paragraph = Assert.Single(title.RichText!.Paragraphs);
        Assert.Equal(ParagraphAlignment.Center, paragraph.Alignment);
        Assert.Equal(10, paragraph.LeftIndent);
        Assert.Equal(-5, paragraph.FirstLineIndent);
        var style = Assert.Single(paragraph.Runs).Style;
        Assert.Equal((true, 18d, "#20408C"), (style!.Bold, style.PointSize, style.Color));
    }

    [Fact]
    public async Task ProtectsEditedPptSourcesAndSupportsEditablePptxCopies()
    {
        string source = Path.Combine(Path.GetTempPath(), $"Works-{Guid.NewGuid():N}.ppt");
        string target = Path.ChangeExtension(source, ".pptx");
        try
        {
            byte[] original = Presentation();
            await File.WriteAllBytesAsync(source, original);
            await using var session = await PowerPointSdk.OpenAsync(source);
            using var untouched = new MemoryStream();
            await session.SaveCopyAsync(untouched, WorksFormat.Ppt);
            Assert.Equal(original, untouched.ToArray());
            var snapshot = session.GetSnapshot();
            var deck = PowerPointSdk.GetDocument(session);
            var slide = deck.Slides[0];
            var changed = slide with { Objects = [slide.Objects[0].WithRichText(SlideRichText.FromPlainText("保存后的文稿"))] };
            Assert.True(session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "ppt-test",
                [new SetSlides([changed])])).Changed);

            Assert.True(session.PreviewSave(source).RequiresNewDestination);
            using var blocked = new MemoryStream();
            var streamError = await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveCopyAsync(blocked, WorksFormat.Ppt, allowLoss: true));
            Assert.Contains(streamError.Notices, notice => notice.Code == "PPT-BINARY-CONVERT");
            Assert.Equal(0, blocked.Length);
            var fileError = await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveAsync(source, new SaveOptions(AllowLoss: true)));
            Assert.Contains(fileError.Notices, notice => notice.Code == "PPT-BINARY-CONVERT");
            Assert.Equal(original, await File.ReadAllBytesAsync(source));

            var saved = await session.SaveAsync(target, new SaveOptions(AllowLoss: true));
            Assert.Equal(WorksFormat.Pptx, saved.Format);
            Assert.True(saved.SourceCommitted);
            await using var reopened = await PowerPointSdk.OpenAsync(target);
            var actual = Assert.Single(PowerPointSdk.GetDocument(reopened).Slides);
            Assert.Equal("保存后的文稿", Assert.Single(actual.Objects).Text);
            Assert.Equal("会议纪要", actual.Notes);
            Assert.True(actual.Hidden);
            Assert.Equal(original, await File.ReadAllBytesAsync(source));
        }
        finally { File.Delete(source); File.Delete(target); }
    }

    [Fact]
    public async Task RejectsEncryptedPresentationsAndCyclicMiniStreams()
    {
        using var encrypted = new MemoryStream(Presentation(encrypted: true));
        await Assert.ThrowsAsync<NotSupportedException>(() => DocumentStore.OpenAsync(encrypted, "encrypted.ppt"));
        var corrupt = Presentation();
        // Sector 2 is the mini FAT. The PowerPoint stream starts in mini-sector 0.
        WriteUInt32LittleEndian(corrupt.AsSpan(3 * 512), 0);
        using var loop = new MemoryStream(corrupt);
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentStore.OpenAsync(loop, "broken.ppt"));
    }

    [Fact]
    public async Task KeepsEmbeddedWaveBytesAndReportsLegacyAnimationLossBeforeConversion()
    {
        using var input = new MemoryStream(Presentation(wave: true));
        await using var session = await PowerPointSdk.OpenAsync(input, new("narration.ppt"));
        var deck = PowerPointSdk.GetDocument(session);
        var player = Assert.Single(deck.Slides[0].Objects, item => item.Kind == SlideObjectKind.Media);
        Assert.True(player.Media!.Loop);
        Assert.Equal(Wave(), deck.MediaAssets[player.Media.EmbeddedAssetId!.Value].Bytes.ToArray());
        Assert.Contains(session.PreviewSave(WorksFormat.Pptx).Notices, notice => notice.Code == "PPT-BINARY-ANIMATION");
        Assert.DoesNotContain(session.Compatibility, notice => notice.Code is "PPT-BINARY-MEDIA" or "PPT-BINARY-ACTION");

        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, WorksFormat.Pptx, allowLoss: true);
        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new("narration.pptx"));
        var result = PowerPointSdk.GetDocument(reopened);
        Assert.Equal(Wave(), Assert.Single(result.MediaAssets).Value.Bytes.ToArray());
    }

    private static byte[] Presentation(int sectorSize = 512, bool encrypted = false, bool wave = false)
    {
        const uint slideId = 256, notesId = 257;
        using var presentation = new MemoryStream();
        uint document = Add(Container(1000,
            Record(1001, Integers(5760, 3240)),
            Container(4080, 0, Record(1011, Integers(2, 4, 0, slideId, 0))),
            Container(4080, 2, Record(1011, Integers(3, 4, 0, notesId, 0))),
            wave ? Container(1033, Record(1034, Integers(2)),
                Container(4111, Record(4100, Integers(2, 1)), Record(4115, Integers(1, 1)))) : [],
            wave ? Container(2020, Record(2021, Integers(1)), Container(2022,
                Record(4026, Encoding.Unicode.GetBytes("narration.wav")),
                Record(4026, Encoding.Unicode.GetBytes(".wav"), 1),
                Record(4026, Encoding.Unicode.GetBytes("1"), 2),
                Record(2023, Wave()))) : []));
        uint obsolete = Add(Slide("被替换的内容", false, false));
        uint notes = Add(Container(1008, Record(1009, Integers(slideId, 0)), Art("会议纪要", 2, format: false)));
        uint oldIndex = Add(Record(6002, Integers(0x0030_0001, document, obsolete, notes)));
        uint oldEdit = Add(Record(4085, Integers(0, 0x0300_0000, 0, oldIndex, 1, 3, 1)));
        uint current = Add(Slide("年度计划", true, wave));
        uint latestIndex = Add(Record(6002, Integers(0x0010_0002, current)));
        uint latestEdit = Add(Record(4085, Integers(0, 0x0300_0000, oldEdit, latestIndex, 1, 3, 1)));
        byte[] user = Record(4086, Integers(20, encrypted ? 0xf3d1_c4dfu : 0xe391_c05fu, latestEdit, 0x03f4_0000, 3, 8));
        return Compound(presentation.ToArray(), user, sectorSize);

        uint Add(byte[] record)
        {
            uint position = (uint)presentation.Position;
            presentation.Write(record);
            return position;
        }

        static byte[] Slide(string text, bool hidden, bool wave) => Container(1006,
            Record(1007, Integers(16, 0, 0, 0, notesId, 0)),
            Record(1017, Integers(3250, 0, hidden ? 0x0404_1700u : 0x0400_1700u, 1)),
            Art(text, 4, format: true, wave),
            wave ? Container(5000, Container(5002, Record(4026, Encoding.Unicode.GetBytes("___PPT10")),
                Record(5003, Container(0xf144)))) : []);
    }

    private static byte[] Art(string text, uint kind, bool format, bool wave = false)
    {
        int count = text.Length + 1;
        var runs = new List<byte>();
        runs.AddRange(Integers((uint)count));
        runs.AddRange(Shorts(0));
        runs.AddRange(Integers(0x0d00));
        runs.AddRange(Shorts(1, 80, 40));
        runs.AddRange(Integers((uint)count, 0x0006_0001));
        runs.AddRange(Shorts(1, 18));
        runs.AddRange(Integers(0xfe8c_4020));
        var shape = Container(0xf004,
            Record(0xf00a, Integers(1025, 0x0a00), 202, 2),
            Record(0xf010, Shorts(208, 272, 1232, 544)),
            Container(0xf00d, Record(3999, Integers(kind)), Record(4000, Encoding.Unicode.GetBytes(text)),
                format ? Record(4001, [.. runs]) : []));
        var player = wave ? Container(0xf004,
            Record(0xf00a, Integers(1026, 0x0a00), 75, 2),
            Record(0xf010, Shorts(560, 272, 560, 848)),
            Container(0xf011, Record(3009, Integers(2)), Container(4082, Record(4083, Integers(0, 0, 6, 0))))) : [];
        var group = Container(0xf003, Container(0xf004, Record(0xf00a, Integers(1024, 5), version: 2)), shape, player);
        return Container(1036, Container(0xf002, group));
    }

    private static byte[] Wave() =>
        [.. "RIFF"u8, .. Integers(40), .. "WAVEfmt "u8, .. Integers(16), .. Shorts(1, 1),
         .. Integers(8_000, 16_000), .. Shorts(2, 16), .. "data"u8, .. Integers(4), .. Shorts(0, 100)];

    private static byte[] Compound(byte[] document, byte[] user, int unit)
    {
        const uint End = 0xffff_fffe, Free = 0xffff_ffff;
        int docMiniCount = (document.Length + 63) / 64, userMiniCount = (user.Length + 63) / 64;
        int miniLength = (docMiniCount + userMiniCount) * 64, rootSectors = (miniLength + unit - 1) / unit;
        var file = new byte[(4 + rootSectors) * unit];
        new byte[] { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 }.CopyTo(file, 0);
        Put16(24, 0x3e);
        Put16(26, unit == 512 ? (ushort)3 : (ushort)4);
        Put16(28, 0xfffe);
        Put16(30, unit == 512 ? (ushort)9 : (ushort)12);
        Put16(32, 6);
        Put32(40, unit == 512 ? 0u : 1u);
        Put32(44, 1);
        Put32(48, 1);
        Put32(56, 4096);
        Put32(60, 2);
        Put32(64, 1);
        Put32(68, End);
        file.AsSpan(76, 436).Fill(255);
        Put32(76, 0);
        file.AsSpan(unit, unit).Fill(255);
        Put32(unit, 0xffff_fffd);
        Put32(unit + 4, End);
        Put32(unit + 8, End);
        for (int index = 0; index < rootSectors; index++)
            Put32(unit + 4 * (index + 3), index == rootSectors - 1 ? End : (uint)(index + 4));

        Entry(0, "Root Entry", 5, Free, Free, 1, 3, miniLength);
        Entry(1, "PowerPoint Document", 2, 2, Free, Free, 0, document.Length);
        Entry(2, "Current User", 2, Free, Free, Free, (uint)docMiniCount, user.Length);
        file.AsSpan(3 * unit, unit).Fill(255);
        for (int index = 0; index < docMiniCount + userMiniCount; index++)
            Put32(3 * unit + 4 * index, index == docMiniCount - 1 || index == docMiniCount + userMiniCount - 1 ? End : (uint)(index + 1));
        document.CopyTo(file, 4 * unit);
        user.CopyTo(file, 4 * unit + docMiniCount * 64);
        return file;

        void Entry(int index, string name, byte type, uint left, uint right, uint child, uint start, int size)
        {
            int offset = 2 * unit + index * 128;
            var label = Encoding.Unicode.GetBytes(name);
            label.CopyTo(file, offset);
            Put16(offset + 64, (ushort)(label.Length + 2));
            file[offset + 66] = type;
            file[offset + 67] = 1;
            Put32(offset + 68, left);
            Put32(offset + 72, right);
            Put32(offset + 76, child);
            Put32(offset + 116, start);
            Put32(offset + 120, (uint)size);
        }
        void Put32(int offset, uint value) => WriteUInt32LittleEndian(file.AsSpan(offset), value);
        void Put16(int offset, ushort value) => WriteUInt16LittleEndian(file.AsSpan(offset), value);
    }

    private static byte[] Container(ushort type, params byte[][] items) => Container(type, 0, items);

    private static byte[] Container(ushort type, ushort instance, params byte[][] items) =>
        Record(type, items.SelectMany(item => item).ToArray(), instance, 15);

    private static byte[] Record(ushort type, byte[] data, ushort instance = 0, byte version = 0)
    {
        var result = new byte[data.Length + 8];
        WriteUInt16LittleEndian(result, (ushort)((instance << 4) | version));
        WriteUInt16LittleEndian(result.AsSpan(2), type);
        WriteUInt32LittleEndian(result.AsSpan(4), (uint)data.Length);
        data.CopyTo(result, 8);
        return result;
    }

    private static byte[] Integers(params uint[] values)
    {
        var bytes = new byte[values.Length * sizeof(uint)];
        for (int index = 0; index < values.Length; index++) WriteUInt32LittleEndian(bytes.AsSpan(index * 4), values[index]);
        return bytes;
    }

    private static byte[] Shorts(params ushort[] values)
    {
        var bytes = new byte[values.Length * sizeof(ushort)];
        for (int index = 0; index < values.Length; index++) WriteUInt16LittleEndian(bytes.AsSpan(index * 2), values[index]);
        return bytes;
    }
}
