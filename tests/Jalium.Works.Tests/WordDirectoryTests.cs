using System.IO.Compression;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using EngineFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordDirectoryTests
{
    [Fact]
    public async Task IndexAndAuthoritiesUseActualPagesAndKeepMarksOutOfPrintedText()
    {
        var first = TextParagraph.Create("Harvest and Cedar v. North.");
        var second = TextParagraph.Create("Storage and Cedar on appeal.") with { Pagination = new(PageBreakBefore: true) };
        var third = TextParagraph.Create("Interpretation Act.") with { Pagination = new(PageBreakBefore: true) };
        var anchor = TextParagraph.Create("References");
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [first, second, third, anchor], new()));
        var range = new TextBookmarkRange(Guid.NewGuid(), "StoragePages", new(first.Id, 0), new(second.Id, second.Text.Length));
        WordSdk.SetBookmark(session, range);
        Mark(first, new("Apples", "Harvest"));
        Mark(first, new("APPLES", "HARVEST"));
        Mark(second, new("Apples", "Storage", "StoragePages"));
        Mark(second, new("Cider", crossReference: "See Apples"));
        Mark(third, new WordIndexEntry(["PRIVATE_INDEX_MARK"], Identifier: "P"));
        WordSdk.SetAuthorityCitation(session, new(first.Id, 1), new("Cedar", "Cedar v. North, 15 R.3d 4", 1));
        WordSdk.SetAuthorityCitation(session, new(second.Id, 1), new("Cedar"));
        WordSdk.SetAuthorityCitation(session, new(third.Id, 1), new("Interpretation Act", "Interpretation Act, s. 12", 2));
        Assert.Equal(new[] { first.Text, second.Text, third.Text, anchor.Text }, WordSdk.GetDocument(session).Paragraphs.Select(p => p.Text));

        await WordSdk.InsertDirectoryAsync(session, WordDirectoryKind.Index, anchor.Id);
        await WordSdk.InsertDirectoryAsync(session, WordDirectoryKind.TableOfAuthorities, anchor.Id);
        var doc = WordSdk.GetDocument(session);
        var index = Assert.Single(doc.Paragraphs, p => p.Fields.Any(f => f.Definition.Code.Trim().StartsWith("INDEX")));
        Assert.Equal("Apples\n\u2002\u2002Harvest, 1\n\u2002\u2002Storage, 1–2\nCider. See Apples", index.Text);
        Assert.Equal(3, index.Links.Length);
        Assert.Contains(index.Links, link => link.Target == range.Name &&
            index.Text.AsSpan(link.Start, link.Length).SequenceEqual("1–2"));
        Assert.Contains(doc.Paragraphs, paragraph => paragraph.Text == "案例\nCedar v. North, 15 R.3d 4\t1, 2" &&
            paragraph.Links.Length == 2);
        Assert.Contains(doc.Paragraphs, paragraph => paragraph.Text == "法规\nInterpretation Act, s. 12\t3");
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);

        using var pdf = new MemoryStream();
        var result = await session.ExportAsync(pdf, "References");
        Assert.NotEmpty(await DocumentOutput.FindPdfAsync([.. result.Bytes], "Interpretation Act, s. 12"));
        Assert.Empty(await DocumentOutput.FindPdfAsync([.. result.Bytes], "PRIVATE_INDEX_MARK"));

        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var bytes = new MemoryStream();
            await session.SaveCopyAsync(bytes, format);
            if (format == EngineFormat.Docx)
            {
                using (var validation = WordprocessingDocument.Open(new MemoryStream(bytes.ToArray()), false))
                    Assert.Empty(new OpenXmlValidator().Validate(validation));
                bytes.Position = 0;
                using var package = new ZipArchive(bytes, ZipArchiveMode.Read, leaveOpen: true);
                using var payload = package.GetEntry("word/document.xml")!.Open();
                var main = XDocument.Load(payload);
                XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
                Assert.Equal(8, main.Descendants(w + "instrText").Count(node =>
                    node.Value.TrimStart().StartsWith("XE ") || node.Value.TrimStart().StartsWith("TA ")));
                Assert.All(main.Descendants(w + "instrText").Where(node =>
                    node.Value.TrimStart().StartsWith("XE ") || node.Value.TrimStart().StartsWith("TA ")),
                    node => Assert.NotNull(node.Parent!.Element(w + "rPr")?.Element(w + "vanish")));
                Assert.DoesNotContain(main.Descendants(w + "t"), node => node.Value.Contains("PRIVATE_INDEX_MARK", StringComparison.Ordinal));
            }
            bytes.Position = 0;
            await using var restored = await WordSdk.OpenAsync(bytes, new WorksOpenOptions("directories" + DocumentStore.Extension(format)));
            Assert.Equal(WordSdk.GetDirectoryMarks(session).Select(mark => mark.Id), WordSdk.GetDirectoryMarks(restored).Select(mark => mark.Id));
            Assert.Equal(index.Text, WordSdk.GetDocument(restored).Paragraphs.Single(p => p.Id == index.Id).Text);
            Assert.Equal(index.Links, WordSdk.GetDocument(restored).Paragraphs.Single(p => p.Id == index.Id).Links.AsEnumerable());
            Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(restored)).ChangedFields);
        }

        WordSdk.SetBookmark(session, range with { End = new(third.Id, 0) });
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
        WordSdk.SetBookmark(session, range with { End = new(third.Id, third.Text.Length) });
        Assert.Equal(1, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
        Assert.Contains("Storage, 1–3", WordSdk.GetDocument(session).Paragraphs.Single(p => p.Id == index.Id).Text);

        var removed = Assert.Single(WordSdk.GetDirectoryMarks(session), mark => mark.IndexEntry?.CrossReference is not null);
        WordSdk.RemoveDirectoryMark(session, removed.Id);
        await WordSdk.UpdateFieldsAsync(session);
        Assert.DoesNotContain("Cider", WordSdk.GetDocument(session).Paragraphs.Single(p => p.Id == index.Id).Text);
        Assert.True(session.Undo());
        Assert.True(session.Undo());
        Assert.Contains(WordSdk.GetDirectoryMarks(session), mark => mark.Id == removed.Id);
        Assert.Contains("Cider", WordSdk.GetDocument(session).Paragraphs.Single(p => p.Id == index.Id).Text);

        void Mark(TextParagraph paragraph, WordIndexEntry entry) =>
            WordSdk.SetIndexEntry(session, new(paragraph.Id, paragraph.Text.Length), entry);
    }

    [Fact]
    public async Task NativePackagePatchesMarksAndUpdatesAnInsertedDirectoryAcrossSaves()
    {
        string path = Path.Combine(Path.GetTempPath(), $"word-directory-{Guid.NewGuid():N}.docx");
        try
        {
            var paragraph = TextParagraph.Create("Apples and Cedar");
            var anchor = TextParagraph.Create("Appendix");
            await using (var authored = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph, anchor], new())))
                await authored.SaveAsync(path);
            byte[] original = await File.ReadAllBytesAsync(path);
            await using var native = await WordSdk.OpenAsync(path);
            WordSdk.SetIndexEntry(native, new(paragraph.Id, 3), new("Apples"));
            WordSdk.SetAuthorityCitation(native, new(paragraph.Id, 9), new("Cedar", "Cedar v. North", 1));
            await WordSdk.InsertDirectoryAsync(native, WordDirectoryKind.Index, anchor.Id);
            CheckPreview(native);
            await native.SaveAsync(path);
            byte[] first = await File.ReadAllBytesAsync(path);
            Assert.Equal(Part(original, "word/styles.xml"), Part(first, "word/styles.xml"));
            var added = Assert.Single(WordSdk.GetDirectoryMarks(native), mark => mark.IndexEntry is not null);
            WordSdk.SetIndexEntry(native, added.Position, new("Apples", "Harvest"), added.Id);
            Assert.Equal(1, (await WordSdk.UpdateFieldsAsync(native)).ChangedFields);
            CheckPreview(native);
            await native.SaveAsync(path);

            await using var reopened = await WordSdk.OpenAsync(path);
            var restored = WordSdk.GetDocument(reopened);
            Assert.Equal(paragraph.Text, restored.Paragraphs[0].Text);
            Assert.Equal(new[] { 3, 9 }, WordSdk.GetDirectoryMarks(reopened).Select(mark => mark.Position.Offset));
            Assert.Equal(added.Id, WordSdk.GetDirectoryMarks(reopened)[0].Id);
            Assert.Equal("Apples\n\u2002\u2002Harvest, 1", restored.Paragraphs[^1].Text);
            Assert.Single(restored.Paragraphs[^1].Links);
            Assert.Equal(Part(original, "word/styles.xml"), Part(await File.ReadAllBytesAsync(path), "word/styles.xml"));
        }
        finally { File.Delete(path); }

        static void CheckPreview(WorksSession session)
        {
            var preview = session.PreviewSave(EngineFormat.Docx);
            Assert.False(preview.RequiresConfirmation, string.Join(Environment.NewLine, preview.Notices));
            Assert.Contains(preview.Notices, notice => notice.Code == "DOC-PACKAGE-PRESERVED");
        }

        static byte[] Part(byte[] payload, string part)
        {
            using var bytes = new MemoryStream(payload);
            using var zip = new ZipArchive(bytes, ZipArchiveMode.Read);
            using var source = zip.GetEntry(part)!.Open();
            using var result = new MemoryStream();
            source.CopyTo(result);
            return result.ToArray();
        }
    }

    [Fact]
    public async Task EditingTableMarksPreservesOffsetsAndCategoryResults()
    {
        var body = TextParagraph.Create("Body");
        var cell = TextParagraph.Create("Citation text");
        var table = new TextTable(Guid.NewGuid(), body.Id, [180], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cell])])]);
        await using var session = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [body], new()) { Tables = [table] });
        var initial = new WordAuthorityCitation("North", "North v. South", 7);
        WordSdk.SetAuthorityCitation(session, new(cell.Id, 3), initial);
        var mark = Assert.Single(WordSdk.GetDirectoryMarks(session));
        WordSdk.SetAuthorityCitation(session, mark.Position, initial with { FullCitation = "North v. South, 2 Rep. 7" }, mark.Id);
        Assert.Equal(mark.Id, Assert.Single(WordSdk.GetDirectoryMarks(session)).Id);
        Assert.Equal(cell.Text, WordSdk.GetDocument(session).Tables.Single().Rows.Single().Cells.Single().Paragraphs.Single().Text);
        await WordSdk.InsertDirectoryAsync(session, WordDirectoryKind.TableOfAuthorities, body.Id, category: 7);
        var field = Assert.Single(WordSdk.GetFields(session), f => f.Field.Definition.Code.TrimStart().StartsWith("TOA"));
        Assert.Equal("宪法\nNorth v. South, 2 Rep. 7\t1", field.CachedResult);
        Assert.Contains(@"\c 7", field.Field.Definition.Code);
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(session)).ChangedFields);
    }
}
