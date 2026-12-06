using System.Collections.Immutable;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class WordNamedNumberingTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly string[] Initial = ["3.", "3.b)", "4.", "7.", "7.d)", "4.b)", "0."];
    private static readonly ImmutableDictionary<Guid, TextListAssignment?> NoAssignments = ImmutableDictionary<Guid, TextListAssignment?>.Empty;

    [Fact]
    public async Task NamedTemplatesKeepOverridesAndIndependentCountersAcrossEditableRoundTrips()
    {
        using var source = LinkedDocument();
        await using var session = await WordSdk.OpenAsync(source, new WorksOpenOptions("linked.docx"));
        var document = WordSdk.GetDocument(session);
        Assert.DoesNotContain(session.Compatibility, notice => notice.Code is "DOC-NUMBERING" or "DOC-STYLESET");
        Assert.Equal(Initial, Markers(document));
        Assert.Equal(new[] { "ChapterNumbers", "BranchNumbers" }, document.NumberingStyles.Select(style => style.Id));
        Assert.Equal(2, document.ListStyles.Count(style => style.NumberingStyleId is not null && style.Levels.IsEmpty));
        Assert.Equal(document.Paragraphs[0].Numbering!.ListId, document.Styles!.ParagraphStyles.Single(style => style.Id == "Heading1").NumberingListId);
        Assert.True(document.Paragraphs[1].Numbering!.FromParagraphStyle);
        Assert.Equal(1, document.Paragraphs[1].Numbering!.Level);
        Assert.True(document.Paragraphs[7].SuppressStyleNumbering);
        Assert.Null(document.Paragraphs[8].Numbering);

        var reference = document.Paragraphs[^1];
        await WordSdk.InsertHeadingReferenceAsync(session, reference.Id, reference.Text.Length,
            document.Paragraphs[0].Id, WordHeadingReferenceKind.Number);
        Assert.Equal("See chapter 3", WordSdk.GetDocument(session).Paragraphs[^1].Text);
        var named = document.NumberingStyles[0];
        var template = document.Lists.Single(list => list.Id == named.ListId);
        var alias = document.Paragraphs[0].Numbering!.ListId;
        long beforeInvalid = session.GetSnapshot().Revision;
        Assert.Throws<WorksSdkException>(() => Apply(new SetTextList(NoAssignments) { NamedStyle = named with { ListId = alias } }));
        Assert.Equal(beforeInvalid, session.GetSnapshot().Revision);

        Apply(new SetTextList(NoAssignments, Instance: template with { Overrides = template.Overrides.SetItem(0, new(0, 5)) }));
        Assert.Equal("See chapter 5", WordSdk.GetDocument(session).Paragraphs[^1].Text);
        string[] edited = ["5.", "5.b)", "6.", "7.", "7.d)", "6.b)", "0."];
        Assert.Equal(edited, Markers(WordSdk.GetDocument(session)));

        foreach (var format in new[] { Format.Docx, Format.Works })
        {
            using var copy = new MemoryStream();
            await session.SaveCopyAsync(copy, format);
            if (format == Format.Docx)
            {
                using var package = WordprocessingDocument.Open(new MemoryStream(copy.ToArray()), false);
                var main = package.MainDocumentPart!;
                Assert.Empty(new OpenXmlValidator().Validate(main.StyleDefinitionsPart!));
                Assert.Empty(new OpenXmlValidator().Validate(main.NumberingDefinitionsPart!));
                var styles = Xml(main.StyleDefinitionsPart!);
                Assert.Equal(new[] { "ChapterNumbers", "BranchNumbers" }, styles.Descendants(W + "style")
                    .Where(style => (string?)style.Attribute(W + "type") == "numbering").Select(style => (string?)style.Attribute(W + "styleId")));
                Assert.Equal(new[] { "ChapterNumbers", "BranchNumbers", "ChapterNumbers" },
                    Xml(main.NumberingDefinitionsPart!).Descendants(W + "numStyleLink").Select(link => (string?)link.Attribute(W + "val")));
                Assert.Equal(2, Xml(main.NumberingDefinitionsPart!).Descendants(W + "styleLink").Count());
                var body = Xml(main).Descendants(W + "p").ToArray();
                Assert.Null(body[0].Element(W + "pPr")?.Element(W + "numPr"));
                Assert.Equal("0", (string?)body[7].Element(W + "pPr")?.Element(W + "numPr")?.Element(W + "numId")?.Attribute(W + "val"));
            }
            copy.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("copy" + DocumentStore.Extension(format)));
            var saved = WordSdk.GetDocument(reopened);
            Assert.Equal<TextNamedNumberingStyle>(document.NumberingStyles, saved.NumberingStyles);
            Assert.Equal(edited, Markers(saved));
            Assert.Equal("See chapter 5", saved.Paragraphs[^1].Text);
            Assert.True(saved.Paragraphs[1].Numbering!.FromParagraphStyle);
            Assert.True(saved.Paragraphs[7].SuppressStyleNumbering);
            Assert.DoesNotContain(reopened.Compatibility, notice => notice.Code is "DOC-NUMBERING" or "DOC-STYLESET");
        }

        void Apply(DocumentEdit edit) => session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision,
            Guid.NewGuid(), "numbering-style", [edit]));
    }

    [Fact]
    public async Task ApplyingOrUpdatingParagraphStylesRebindsNumberingWhileDirectSuppressionRemains()
    {
        using var source = LinkedDocument();
        await using var session = await WordSdk.OpenAsync(source, new WorksOpenOptions("linked.docx"));
        var document = WordSdk.GetDocument(session);
        Guid paragraphId = document.Paragraphs[^1].Id;
        WordSdk.ApplyParagraphStyle(session, paragraphId, "Heading2");
        Assert.Equal(Initial.Append("4.c)"), Markers(WordSdk.GetDocument(session)));
        session.Undo();
        Assert.Equal(Initial, Markers(WordSdk.GetDocument(session)));
        session.Redo();
        Assert.Equal(Initial.Append("4.c)"), Markers(WordSdk.GetDocument(session)));

        var rootStyle = WordSdk.GetParagraphStyles(session).ParagraphStyles.Single(style => style.Id == "Heading1");
        WordSdk.SetParagraphStyle(session, rootStyle with { NumberingListId = Guid.Empty });
        Assert.Equal(new[] { "7.", "7.d)", "0." }, Markers(WordSdk.GetDocument(session)));
        session.Undo();
        Assert.Equal(Initial.Append("4.c)"), Markers(WordSdk.GetDocument(session)));
        session.ApplyCommands(new(session.DocumentId, session.GetSnapshot().Revision, Guid.NewGuid(), "clear-numbering",
            [new SetTextList(NoAssignments.Add(paragraphId, null))]));
        var cleared = WordSdk.GetDocument(session).Paragraphs[^1];
        Assert.Equal("Heading2", cleared.StyleId);
        Assert.True(cleared.SuppressStyleNumbering);
        Assert.Null(cleared.Numbering);

        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, Format.Docx);
        copy.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("copy.docx"));
        Assert.Equal(Initial, Markers(WordSdk.GetDocument(reopened)));
        Assert.True(WordSdk.GetDocument(reopened).Paragraphs[^1].SuppressStyleNumbering);
    }

    [Fact]
    public async Task BrokenLinkedBranchDoesNotRemoveValidNumberedLists()
    {
        using var source = LinkedDocument(cyclic: true);
        await using var session = await WordSdk.OpenAsync(source, new WorksOpenOptions("invalid.docx"));
        Assert.Contains(session.Compatibility, notice => notice.Code == "DOC-NUMBERING");
        Assert.Equal(Initial[..^1], Markers(WordSdk.GetDocument(session)));
        Assert.Equal("ChapterNumbers", Assert.Single(WordSdk.GetDocument(session).NumberingStyles).Id);
    }

    [Theory]
    [InlineData(Format.Rtf, "EXPORT-RTF-NUMBERING-STYLE")]
    [InlineData(Format.Odt, "EXPORT-ODT-NUMBERING-STYLE")]
    public async Task OtherEditableFormatsRetainResolvedMarkers(Format format, string noticeCode)
    {
        using var source = LinkedDocument();
        await using var session = await WordSdk.OpenAsync(source, new WorksOpenOptions("linked.docx"));
        using var copy = new MemoryStream();
        Assert.Contains(session.PreviewSave(format).Notices, notice => notice.Code == noticeCode);
        await session.SaveCopyAsync(copy, format, allowLoss: true);
        copy.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(copy, new WorksOpenOptions("copy" + DocumentStore.Extension(format)));
        Assert.Equal(Initial, Markers(WordSdk.GetDocument(reopened)));
    }

    private static string[] Markers(TextDocument document)
    {
        var markers = TextNumbering.Resolve(document);
        return document.Paragraphs.Where(paragraph => markers.ContainsKey(paragraph.Id)).Select(paragraph => markers[paragraph.Id].Text).ToArray();
    }

    private static XDocument Xml(OpenXmlPart part)
    {
        using var stream = part.GetStream();
        return XDocument.Load(stream);
    }

    private static MemoryStream LinkedDocument(bool cyclic = false)
    {
        var data = new MemoryStream();
        using (var package = WordprocessingDocument.Create(data, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = package.AddMainDocumentPart();
            Feed(main, """
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
                  <w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>Project scope</w:t></w:r></w:p>
                  <w:p><w:pPr><w:pStyle w:val="Heading2"/></w:pPr><w:r><w:t>Objectives</w:t></w:r></w:p>
                  <w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>Delivery</w:t></w:r></w:p>
                  <w:p><w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="9"/></w:numPr></w:pPr><w:r><w:t>Other series</w:t></w:r></w:p>
                  <w:p><w:pPr><w:numPr><w:ilvl w:val="1"/><w:numId w:val="9"/></w:numPr></w:pPr><w:r><w:t>Other detail</w:t></w:r></w:p>
                  <w:p><w:pPr><w:pStyle w:val="Heading2"/></w:pPr><w:r><w:t>Milestones</w:t></w:r></w:p>
                  <w:p><w:pPr><w:numPr><w:ilvl w:val="0"/><w:numId w:val="12"/></w:numPr></w:pPr><w:r><w:t>Nested link</w:t></w:r></w:p>
                  <w:p><w:pPr><w:pStyle w:val="Heading2"/><w:numPr><w:numId w:val="0"/></w:numPr></w:pPr><w:r><w:t>Direct suppression</w:t></w:r></w:p>
                  <w:p><w:pPr><w:pStyle w:val="UnnumberedHeading"/></w:pPr><w:r><w:t>Style suppression</w:t></w:r></w:p>
                  <w:p><w:r><w:t xml:space="preserve">See chapter </w:t></w:r></w:p>
                </w:body></w:document>
                """);
            Feed(main.AddNewPart<StyleDefinitionsPart>(), $$"""
                <w:styles xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:style w:type="paragraph" w:styleId="Normal" w:default="1"><w:name w:val="Normal"/></w:style>
                  <w:style w:type="paragraph" w:styleId="Heading1"><w:name w:val="Outline chapter"/><w:basedOn w:val="Normal"/>
                    <w:pPr><w:numPr><w:numId w:val="8"/></w:numPr><w:outlineLvl w:val="0"/></w:pPr></w:style>
                  <w:style w:type="paragraph" w:styleId="Heading2"><w:name w:val="Outline detail"/><w:basedOn w:val="Heading1"/>
                    <w:pPr><w:outlineLvl w:val="1"/></w:pPr></w:style>
                  <w:style w:type="paragraph" w:styleId="UnnumberedHeading"><w:name w:val="Outline note"/><w:basedOn w:val="Heading1"/>
                    <w:pPr><w:numPr><w:numId w:val="0"/></w:numPr></w:pPr></w:style>
                  <w:style w:type="numbering" w:styleId="ChapterNumbers"><w:name w:val="Chapter outline"/>
                    <w:pPr><w:numPr><w:numId w:val="21"/></w:numPr></w:pPr></w:style>
                  <w:style w:type="numbering" w:styleId="BranchNumbers"><w:name w:val="Branch outline"/>
                    <w:pPr><w:numPr><w:numId w:val="{{(cyclic ? 12 : 8)}}"/></w:numPr></w:pPr></w:style>
                </w:styles>
                """);
            Feed(main.AddNewPart<NumberingDefinitionsPart>(), """
                <w:numbering xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:abstractNum w:abstractNumId="7"><w:styleLink w:val="BranchNumbers"/><w:numStyleLink w:val="ChapterNumbers"/></w:abstractNum>
                  <w:abstractNum w:abstractNumId="10"><w:multiLevelType w:val="multilevel"/><w:styleLink w:val="ChapterNumbers"/>
                    <w:lvl w:ilvl="0"><w:start w:val="2"/><w:numFmt w:val="decimal"/><w:pStyle w:val="Heading1"/><w:lvlText w:val="%1."/></w:lvl>
                    <w:lvl w:ilvl="1"><w:start w:val="1"/><w:numFmt w:val="lowerLetter"/><w:pStyle w:val="Heading2"/><w:lvlText w:val="%1.%2)"/></w:lvl>
                  </w:abstractNum>
                  <w:abstractNum w:abstractNumId="11"><w:numStyleLink w:val="BranchNumbers"/></w:abstractNum>
                  <w:num w:numId="8"><w:abstractNumId w:val="7"/></w:num>
                  <w:num w:numId="9"><w:abstractNumId w:val="7"/>
                    <w:lvlOverride w:ilvl="0"><w:startOverride w:val="7"/></w:lvlOverride>
                    <w:lvlOverride w:ilvl="1"><w:startOverride w:val="4"/></w:lvlOverride></w:num>
                  <w:num w:numId="12"><w:abstractNumId w:val="11"/><w:lvlOverride w:ilvl="0"><w:startOverride w:val="0"/></w:lvlOverride></w:num>
                  <w:num w:numId="21"><w:abstractNumId w:val="10"/>
                    <w:lvlOverride w:ilvl="0"><w:startOverride w:val="3"/></w:lvlOverride>
                    <w:lvlOverride w:ilvl="1"><w:lvl w:ilvl="1"><w:start w:val="2"/><w:numFmt w:val="lowerLetter"/>
                      <w:pStyle w:val="Heading2"/><w:lvlText w:val="%1.%2)"/></w:lvl></w:lvlOverride></w:num>
                </w:numbering>
                """);
        }
        data.Position = 0;
        return data;

        static void Feed(OpenXmlPart part, string markup)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(markup));
            part.FeedData(stream);
        }
    }
}
