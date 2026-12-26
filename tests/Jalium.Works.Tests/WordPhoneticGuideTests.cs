using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using OpenXmlValidator = DocumentFormat.OpenXml.Validation.OpenXmlValidator;
using WordPackage = DocumentFormat.OpenXml.Packaging.WordprocessingDocument;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordPhoneticGuideTests
{
    [Fact]
    public Task PublicSdkExampleKeepsTheGuideSeparateAcrossFormats() => WordPhoneticGuideExample.RunAsync(default);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task EarlierNativeBodyAndTableParagraphsCanStillBeOpenedAndAnnotated(int schema)
    {
        var body = TextParagraph.Create("重庆");
        var cell = TextParagraph.Create("银行");
        var table = new TextTable(Guid.NewGuid(), body.Id, [130], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cell])])]);
        var original = new TextDocument(Guid.NewGuid(), [body], new()) { Tables = [table] };
        await using var word = WordSdk.FromDocument(original);
        using var data = new MemoryStream();
        await word.SaveCopyAsync(data, Format.Works);
        const string marker = "JALIUM-WORKS\n";
        var package = JsonNode.Parse(data.ToArray().AsSpan(marker.Length))!.AsObject();
        var model = package["model"]!;
        Assert.True(model["paragraphs"]![0]!.AsObject().Remove("phoneticGuides"));
        Assert.True(model["tables"]![0]!["rows"]![0]!["cells"]![0]!["paragraphs"]![0]!.AsObject().Remove("phoneticGuides"));
        if (schema == 1)
        {
            package.Remove("model");
            package = new JsonObject { ["schemaVersion"] = 1, ["document"] = model };
        }
        using var earlier = new MemoryStream(Encoding.UTF8.GetBytes(marker + package.ToJsonString()));
        await using var copy = await WordSdk.OpenAsync(earlier, new WorksOpenOptions("before.jwork"));
        var text = WordSdk.GetDocument(copy);
        Assert.Empty(text.Paragraphs.Single().PhoneticGuides);
        Assert.Empty(text.Tables.Single().Rows.Single().Cells.Single().Paragraphs.Single().PhoneticGuides);
        var guide = new TextPhoneticGuide(0, 2, "yín háng");
        var updated = (TextDocument)new SetParagraphPhoneticGuides(cell.Id, [guide]).Apply(text);
        Assert.Equal(guide, Assert.Single(updated.Tables.Single().Rows.Single().Cells.Single().Paragraphs.Single().PhoneticGuides));
        Assert.Throws<InvalidDataException>(() => new SetParagraphPhoneticGuides(cell.Id, default).Apply(updated));
    }

    [Theory]
    [InlineData(TextPhoneticAlignment.Center, "center")]
    [InlineData(TextPhoneticAlignment.Left, "left")]
    [InlineData(TextPhoneticAlignment.Right, "right")]
    [InlineData(TextPhoneticAlignment.DistributeLetter, "distributeLetter")]
    [InlineData(TextPhoneticAlignment.DistributeSpace, "distributeSpace")]
    public async Task WordPackageKeepsNativeRubyWithMixedStylesAndEditableReadings(TextPhoneticAlignment alignment, string value)
    {
        var guide = new TextPhoneticGuide(1, 2, "chóng qìng", "zh-CN", 8, alignment) { BasePointSize = 18, Raise = 16.5 };
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("赴重", new(Bold: true)), new("庆开会")])
            { PhoneticGuides = [guide] };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        using var data = new MemoryStream();
        await word.SaveCopyAsync(data, Format.Docx);
        using (var package = WordPackage.Open(new MemoryStream(data.ToArray()), false))
            Assert.Empty(new OpenXmlValidator().Validate(package).Select(item => item.Description));

        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        using (var zip = new ZipArchive(new MemoryStream(data.ToArray()), ZipArchiveMode.Read))
        using (var content = zip.GetEntry("word/document.xml")!.Open())
        {
            var ruby = Assert.Single(XDocument.Load(content).Descendants(w + "ruby"));
            var settings = ruby.Element(w + "rubyPr")!;
            Assert.Equal(value, (string?)settings.Element(w + "rubyAlign")!.Attribute(w + "val"));
            Assert.Equal("16", (string?)settings.Element(w + "hps")!.Attribute(w + "val"));
            Assert.Equal("33", (string?)settings.Element(w + "hpsRaise")!.Attribute(w + "val"));
            Assert.Equal("重庆", ruby.Element(w + "rubyBase")!.Value);
            Assert.Equal("chóng qìng", ruby.Element(w + "rt")!.Value);
        }
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("trip.docx"));
        var row = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
        Assert.Equal(paragraph.Text, row.Text);
        Assert.Equal(guide, Assert.Single(row.PhoneticGuides));
        Assert.DoesNotContain(copy.Compatibility, item => item.Code is "DOC-RUN" or "DOC-PHONETIC-GUIDE");
        Assert.Equal("赴重", string.Concat(row.Runs.Where(run => run.Format.Bold).Select(run => run.Text)));
        var changed = guide with { Reading = "Chóngqìng" };
        WordSdk.SetPhoneticGuide(copy, row.Id, changed);
        Assert.Contains(copy.PreviewSave(Format.Docx).Notices, item => item.Code == "DOC-PACKAGE-PRESERVED");
        using var saved = new MemoryStream();
        await copy.SaveCopyAsync(saved, Format.Docx);
        saved.Position = 0;
        await using var final = await WordSdk.OpenAsync(saved, new WorksOpenOptions("saved.docx"));
        var updated = Assert.Single(WordSdk.GetDocument(final).Paragraphs);
        Assert.Equal(row.Text, updated.Text);
        Assert.Equal(changed, Assert.Single(updated.PhoneticGuides));
    }

    [Fact]
    public async Task ABookmarkAndCommentInsideTheBaseStayAnchoredToTheOriginalCharacters()
    {
        var paragraph = TextParagraph.Create("新幹線") with
        {
            PhoneticGuides = [new(0, 3, "しんかんせん", "ja-JP")],
            Bookmarks = [new(Guid.NewGuid(), "station", 1, 1)]
        };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        WordSdk.AddComment(word, paragraph.Id, 1, 1, "Li", "读音核对");
        using var data = new MemoryStream();
        await word.SaveCopyAsync(data, Format.Docx);
        using (var package = WordPackage.Open(new MemoryStream(data.ToArray()), false))
            Assert.Empty(new OpenXmlValidator().Validate(package).Select(item => item.Description));
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("train.docx"));
        var doc = WordSdk.GetDocument(copy);
        var row = Assert.Single(doc.Paragraphs);
        Assert.Equal("新幹線", row.Text);
        Assert.Equal("しんかんせん", Assert.Single(row.PhoneticGuides).Reading);
        Assert.True(Assert.Single(row.Bookmarks) is { Start: 1, Length: 1 });
        Assert.True(Assert.Single(doc.CommentThreads).Anchor is { Start: 1, Length: 1 });
    }

    [Fact]
    public async Task ReadingsAreIndependentOfTextAndFollowTheSourceAcrossEdits()
    {
        var paragraph = TextParagraph.Create("到重庆看长江");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var river = new TextPhoneticGuide(4, 2, "cháng jiāng", PointSize: 7.5);
        var city = new TextPhoneticGuide(1, 2, "chóng qìng");
        Assert.True(WordSdk.SetPhoneticGuide(word, paragraph.Id, river).Changed);
        Assert.True(WordSdk.SetPhoneticGuide(word, paragraph.Id, city, 1).Changed);
        Assert.False(WordSdk.SetPhoneticGuide(word, paragraph.Id, city).Changed);
        var conflict = Assert.Throws<WorksSdkException>(() => WordSdk.ClearPhoneticGuide(word, paragraph.Id, 1, 2, 1));
        Assert.Equal("REVISION_CONFLICT", conflict.Diagnostic.Code);
        Assert.Equal<TextPhoneticGuide>([city, river], WordSdk.GetPhoneticGuides(word, paragraph.Id));
        var layout = await WordSdk.GetPageTextLayoutAsync(word, 1);
        Assert.Equal(paragraph.Text, layout.GetSelectionText(new(paragraph.Id, 0), new(paragraph.Id, paragraph.Text.Length)));
        Assert.Equal("重庆", layout.GetSelectionText(new(paragraph.Id, 1), new(paragraph.Id, 3)));

        WordSdk.ReplaceText(word, new(paragraph.Id, 0), new(paragraph.Id, 0), "一起");
        var moved = WordSdk.GetPhoneticGuides(word, paragraph.Id);
        Assert.Equal<TextPhoneticGuide>([city with { Start = 3 }, river with { Start = 6 }], moved);
        WordSdk.ReplaceText(word, new(paragraph.Id, 3), new(paragraph.Id, 4), "大");
        Assert.Equal<TextPhoneticGuide>([river with { Start = 6 }], WordSdk.GetPhoneticGuides(word, paragraph.Id));
        Assert.True(word.Undo());
        Assert.Equal<TextPhoneticGuide>(moved, WordSdk.GetPhoneticGuides(word, paragraph.Id));
        Assert.True(WordSdk.ClearPhoneticGuide(word, paragraph.Id, 3, 2).Changed);
        Assert.Equal("一起到重庆看长江", WordSdk.GetDocument(word).Paragraphs[0].Text);
        Assert.True(word.Undo());
        Assert.Equal<TextPhoneticGuide>(moved, WordSdk.GetPhoneticGuides(word, paragraph.Id));
    }

    [Fact]
    public async Task SplitAndRejoinPreserveCompleteReadingsAndTheirOffsets()
    {
        var paragraph = TextParagraph.Create("東京と京都");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var first = new TextPhoneticGuide(0, 2, "とうきょう", "ja-JP");
        var last = new TextPhoneticGuide(3, 2, "きょうと", "ja-JP");
        WordSdk.SetPhoneticGuide(word, paragraph.Id, first);
        WordSdk.SetPhoneticGuide(word, paragraph.Id, last);
        var cut = new TextRangePoint(paragraph.Id, 3);
        WordSdk.ReplaceText(word, cut, cut, "\n");
        var split = WordSdk.GetDocument(word).Paragraphs;
        Assert.Equal(2, split.Length);
        Assert.Equal(first, Assert.Single(split[0].PhoneticGuides));
        Assert.Equal(last with { Start = 0 }, Assert.Single(split[1].PhoneticGuides));
        WordSdk.ReplaceText(word, new(split[0].Id, 3), new(split[1].Id, 0), "");
        var row = Assert.Single(WordSdk.GetDocument(word).Paragraphs);
        Assert.Equal(paragraph.Text, row.Text);
        Assert.Equal<TextPhoneticGuide>([first, last], row.PhoneticGuides);
    }

    [Fact]
    public async Task RejectsPartialGraphemesInvalidReadingsAndOverlapsBeforeChangingTheRevision()
    {
        var paragraph = TextParagraph.Create("e\u0301重庆𠀀");
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        var guide = new TextPhoneticGuide(2, 2, "chóng qìng");
        WordSdk.SetPhoneticGuide(word, paragraph.Id, guide);
        Assert.Throws<InvalidDataException>(() => Set(new(0, 1, "e")));
        Assert.Throws<ArgumentOutOfRangeException>(() => Set(new(4, 1, "hē")));
        Assert.Throws<InvalidOperationException>(() => Set(new(0, 3, "a")));
        Assert.Throws<InvalidOperationException>(() => WordSdk.ClearPhoneticGuide(word, paragraph.Id, 2, 1));
        Assert.Throws<InvalidDataException>(() => Set(guide with { Reading = "  " }));
        Assert.Throws<InvalidDataException>(() => Set(guide with { Reading = "a\nb" }));
        Assert.Throws<InvalidDataException>(() => Set(guide with { Reading = new string('a', 257) }));
        Assert.Throws<InvalidDataException>(() => Set(guide with { PointSize = double.NaN }));
        Assert.Throws<InvalidDataException>(() => Set(guide with { Language = "wrong tag" }));
        Assert.Equal(1, word.GetSnapshot().Revision);
        Set(new(0, 2, "é", "fr"));
        Assert.Equal(2, WordSdk.GetPhoneticGuides(word, paragraph.Id).Length);

        void Set(TextPhoneticGuide item) => WordSdk.SetPhoneticGuide(word, paragraph.Id, item);
    }

    [Fact]
    public async Task EditableNativeDocumentRetainsBaseRunsAndGuideSettings()
    {
        var guide = new TextPhoneticGuide(0, 2, "chóng qìng", "zh-CN", 7.5, TextPhoneticAlignment.DistributeSpace)
            { BasePointSize = 16, Raise = 16 };
        var paragraph = new TextParagraph(Guid.NewGuid(), [new("重", new(Bold: true)), new("庆见")])
            { PhoneticGuides = [guide] };
        await using var word = WordSdk.FromDocument(new(Guid.NewGuid(), [paragraph], new()));
        using var data = new MemoryStream();
        await word.SaveCopyAsync(data, Format.Works);
        data.Position = 0;
        await using var copy = await WordSdk.OpenAsync(data, new WorksOpenOptions("pronunciation.jwork"));
        var row = Assert.Single(WordSdk.GetDocument(copy).Paragraphs);
        Assert.Equal("重庆见", row.Text);
        Assert.True(row.Runs[0].Format.Bold);
        Assert.Equal(guide, Assert.Single(row.PhoneticGuides));
        Assert.True(WordSdk.SetPhoneticGuide(copy, row.Id, guide with { Reading = "Chóngqìng" }).Changed);
        Assert.True(copy.Undo());
        Assert.Equal(guide, Assert.Single(WordSdk.GetPhoneticGuides(copy, row.Id)));
    }
}
