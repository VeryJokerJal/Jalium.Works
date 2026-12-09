using System.Collections.Immutable;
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

public sealed class WordFieldTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    [Fact]
    public async Task NativeUnknownAndNestedFieldsRetainCodesCachesAndFlagsAfterAnEdit()
    {
        using var native = await NativeFixture(new XElement(W + "p",
            Run("prefix "), new XElement(W + "fldSimple", new XAttribute(W + "instr", " INCLUDETEXT \"external.docx\" "),
                new XAttribute(W + "fldLock", "1"), new XAttribute(W + "dirty", "1"), Run("locked-cache")), Run(" / "),
            Marker("begin", dirty: true), Code(" IF "), Marker("begin"), Code(" REF Hidden "), Marker("separate"), Run("condition"),
            Marker("end"), Code(" = \"value\" "), Marker("separate"), Run("outer-cache:"),
            Marker("begin"), Code(" PAGE "), Marker("separate"), Run("ninety"), Marker("end"), Marker("end")));
        await using var opened = await WordSdk.OpenAsync(native, new WorksOpenOptions("nested.docx"));
        Assert.Empty(opened.Compatibility);
        var paragraph = Assert.Single(WordSdk.GetDocument(opened).Paragraphs);
        Assert.Equal("prefix locked-cache / outer-cache:ninety", paragraph.Text);
        AssertFields(paragraph);
        Assert.Contains(WordSdk.GetFields(opened), field => field.Field.Definition.Code.Trim() == "PAGE" && field.CachedResult == "ninety");
        Assert.Equal(0, (await WordSdk.UpdateFieldsAsync(opened)).ChangedFields);

        Edit(opened, new ReplaceParagraphs([paragraph with { Runs = [new TextRun("new " + paragraph.Text)] }]));
        var shifted = WordSdk.GetDocument(opened).Paragraphs[0];
        Assert.Equal(paragraph.Fields[0].Start + 4, shifted.Fields[0].Start);
        Assert.Equal(paragraph.Fields[1].ResultFields[0].Start + 4, shifted.Fields[1].ResultFields[0].Start);
        foreach (var format in new[] { EngineFormat.Docx, EngineFormat.Works })
        {
            using var output = new MemoryStream();
            await opened.SaveCopyAsync(output, format);
            if (format == EngineFormat.Docx)
            {
                using var validation = WordprocessingDocument.Open(new MemoryStream(output.ToArray()), false);
                Assert.Empty(new OpenXmlValidator().Validate(validation));
            }
            output.Position = 0;
            await using var copy = await WordSdk.OpenAsync(output, new WorksOpenOptions("edited" + DocumentStore.Extension(format)));
            Assert.Empty(copy.Compatibility);
            var restored = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
            Assert.Equal(shifted.Text, restored.Text);
            Assert.Equal(shifted.Fields.Select(field => field.Id), restored.Fields.Select(field => field.Id));
            AssertFields(restored);
        }

        string changed = shifted.Text.Replace("locked-cache", "manual edit", StringComparison.Ordinal);
        Edit(opened, new ReplaceParagraphs([shifted with { Runs = [new TextRun(changed)] }]));
        var surviving = Assert.Single(WordSdk.GetDocument(opened).Paragraphs[0].Fields);
        Assert.Equal(shifted.Fields[1].Id, surviving.Id);

        static void AssertFields(TextParagraph paragraph)
        {
            Assert.Equal(2, paragraph.Fields.Length);
            var simple = paragraph.Fields[0];
            Assert.Equal(" INCLUDETEXT \"external.docx\" ", simple.Definition.Code);
            Assert.True(simple.Definition.Locked && simple.Definition.Dirty);
            Assert.Equal("locked-cache", paragraph.Text.Substring(simple.Start, simple.Length));
            var outer = paragraph.Fields[1];
            Assert.Equal(" IF  = \"value\" ", outer.Definition.Code);
            Assert.True(outer.Definition.Dirty);
            var argument = Assert.Single(outer.Definition.Arguments);
            Assert.Equal(4, argument.CodeOffset);
            Assert.Equal(" REF Hidden ", argument.Field.Definition.Code);
            Assert.Equal("condition", argument.CachedResult);
            Assert.Equal("outer-cache:ninety", paragraph.Text.Substring(outer.Start, outer.Length));
            var inner = Assert.Single(outer.ResultFields);
            Assert.Equal(" PAGE ", inner.Definition.Code);
            Assert.Equal("ninety", paragraph.Text.Substring(inner.Start, inner.Length));
        }
    }

    [Fact]
    public async Task WhitelistedFieldsAndDynamicContentsRecalculateFromRealPages()
    {
        var first = TextParagraph.Create("ALPHA", ParagraphRole.Heading);
        var filler = TextParagraph.Create(string.Concat(Enumerable.Repeat("Page filler line\n", 14)));
        var bookmark = new ParagraphBookmark(Guid.NewGuid(), "Later", 0, 4);
        var custom = new TextField(Guid.NewGuid(), 4, 0, new TextFieldDefinition(" TC \"CUSTOM ENTRY\" \\l 2 \\f C ", HasResult: false));
        var second = TextParagraph.Create("BETA section", ParagraphRole.Subheading) with { Bookmarks = [bookmark], Fields = [custom] };
        var instructions = new[] { "PAGE", "NUMPAGES", "DATE", "TIME", "PAGEREF Later", "REF Later", "UNKNOWN", "PAGE" };
        var paragraphs = instructions.Select((code, index) => TextParagraph.Create("old-cache") with
        {
            Fields = [new TextField(Guid.NewGuid(), 0, 9, new TextFieldDefinition(code, Locked: index == 7, Dirty: true))]
        }).ToImmutableArray();
        var document = new TextDocument(Guid.NewGuid(), [first, filler, second, .. paragraphs], new PageSetup(314, 145, 24, 24, 24, 24))
        {
            SectionBreaks = [new TextSectionBreak(filler.Id, PageNumberStart: 17)]
        };
        await using var session = WordSdk.FromDocument(document);
        await WordSdk.InsertTableOfContentsAsync(session, "CONTENTS");
        var inserted = WordSdk.GetDocument(session);
        var toc = Assert.Single(WordSdk.GetFields(session), item => item.ResultEnd is not null);
        Assert.Contains(@"\f", toc.Field.Definition.Code);
        Assert.Equal(3, inserted.Paragraphs.TakeWhile(paragraph => paragraph.Id != toc.ResultEnd!.ParagraphId).Sum(paragraph => paragraph.Links.Length));
        Assert.Contains("BETA section\t17", toc.CachedResult);
        Assert.Contains("CUSTOM ENTRY\t17", toc.CachedResult);
        var customEntry = Assert.Single((await WordSdk.GetOutlineAsync(session)).Entries, item => item.Id == custom.Id);
        Assert.Equal(WordOutlineEntryKind.ContentsMark, customEntry.Kind);
        Assert.Equal(17, customEntry.PageLabel);

        var altered = inserted.Paragraphs.Select(item => item.Id == second.Id ? item with { Runs = [new TextRun("BETA renamed")] } : item).ToImmutableArray();
        Edit(session, new ReplaceParagraphs(altered), new SetPageSetup(document.Page with { Height = 220 }));
        var time = new DateTimeOffset(2031, 4, 9, 13, 27, 0, TimeSpan.Zero);
        var report = await WordSdk.UpdateFieldsAsync(session, time);
        Assert.True(report.ChangedFields >= 3);
        var current = WordSdk.GetDocument(session);
        var updatedContents = Assert.Single(WordSdk.GetFields(session), item => item.ResultEnd is not null);
        Assert.Equal(toc.Field.Id, updatedContents.Field.Id);
        Assert.Contains("BETA renamed\t17", updatedContents.CachedResult);
        Assert.DoesNotContain("BETA section", updatedContents.CachedResult);
        var fields = WordSdk.GetFields(session).ToDictionary(item => item.Field.Id);
        var caches = paragraphs.Select(p => fields[p.Fields[0].Id]).ToArray();
        var outline = await WordSdk.GetOutlineAsync(session);
        Assert.Equal(outline.PageCount.ToString(System.Globalization.CultureInfo.InvariantCulture), caches[1].CachedResult);
        Assert.Equal(new[] { "2031-04-09", "13:27", "17", "BETA", "old-cache", "old-cache" }, caches[2..].Select(item => item.CachedResult));
        Assert.All(caches[..6], item => Assert.False(item.Field.Definition.Dirty));
        Assert.All(caches[6..], item => Assert.True(item.Field.Definition.Dirty));
        var stable = await WordSdk.UpdateFieldsAsync(session, time);
        var drift = WordSdk.GetDocument(session).Paragraphs.Zip(current.Paragraphs)
            .Where(pair => pair.First != pair.Second).Select(pair => $"{pair.Second.Text} → {pair.First.Text} / " +
                $"links {string.Join(';', pair.Second.Links)} → {string.Join(';', pair.First.Links)}");
        Assert.True(stable.ChangedFields == 0, string.Join('\n', drift));

        using var pdf = new MemoryStream();
        var rendered = await session.ExportAsync(pdf, "Live fields");
        Assert.NotEmpty(await DocumentOutput.FindPdfAsync([.. rendered.Bytes], "CUSTOM ENTRY"));
        using var docx = new MemoryStream();
        await session.SaveCopyAsync(docx, EngineFormat.Docx);
        using var word = WordprocessingDocument.Open(new MemoryStream(docx.ToArray()), false);
        Assert.Empty(new OpenXmlValidator().Validate(word));
        docx.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(docx, new WorksOpenOptions("dynamic.docx"));
        Assert.Equal(updatedContents, Assert.Single(WordSdk.GetFields(reopened), info => info.Field.Id == toc.Field.Id));
    }

    private static void Edit(WorksSession session, params DocumentEdit[] edits) => session.ApplyCommands(new ApplyRequest(session.DocumentId,
        session.GetSnapshot().Revision, Guid.NewGuid(), "test", [.. edits]));

    private static XElement Run(string value) => new(W + "r", new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), value));
    private static XElement Code(string value) => new(W + "r", new XElement(W + "instrText", new XAttribute(XNamespace.Xml + "space", "preserve"), value));
    private static XElement Marker(string type, bool dirty = false) => new(W + "r", new XElement(W + "fldChar",
        new XAttribute(W + "fldCharType", type), dirty ? new XAttribute(W + "dirty", "1") : null));

    private static async Task<MemoryStream> NativeFixture(XElement paragraph)
    {
        var file = new MemoryStream();
        await using (var seed = WordSdk.Create()) await seed.SaveCopyAsync(file, EngineFormat.Docx);
        using (var package = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = package.GetEntry("word/document.xml")!;
            using var xml = entry.Open();
            var document = XDocument.Load(xml);
            document.Descendants(W + "p").First().ReplaceWith(paragraph);
            xml.Position = 0;
            xml.SetLength(0);
            document.Save(xml);
        }
        file.Position = 0;
        return file;
    }
}
