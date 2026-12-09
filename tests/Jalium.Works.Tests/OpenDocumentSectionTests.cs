using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class OpenDocumentSectionTests
{
    private static readonly XNamespace Style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0",
        Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0",
        Fo = "urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0";

    [Fact]
    public async Task NativeSectionsRoundTripWithColumnsParityIndependentBandsAndCurrentPageFields()
    {
        var source = CreateDocument();
        await using var session = WordSdk.FromDocument(source);
        Assert.False(session.PreviewSave(Format.Odt).RequiresConfirmation);
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, Format.Odt);
        file.Position = 0;
        using (var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true))
        {
            var styles = ReadPart(zip, "styles.xml");
            var text = ReadPart(zip, "content.xml");
            Assert.Contains(styles.Descendants(Style + "page-layout"), item => (string?)item.Attribute(Style + "page-usage") == "right");
            Assert.Contains(styles.Descendants(Style + "page-layout"), item => (string?)item.Attribute(Style + "page-usage") == "left");
            Assert.Contains(styles.Descendants(Style + "master-page"), item => item.Attribute(Style + "next-style-name") is not null &&
                item.Element(Style + "header")?.Value.Contains("Opening", StringComparison.Ordinal) == true);
            Assert.Contains(text.Descendants(Style + "paragraph-properties"), item => (int?)item.Attribute(Style + "page-number") == 9);
            Assert.Contains(text.Descendants(Style + "paragraph-properties"), item => (string?)item.Attribute(Fo + "break-before") == "column");
            var region = Assert.Single(text.Descendants(Text + "section"));
            Assert.Equal(new[] { "Samepage", "Rightcolumn" }, region.Elements(Text + "p").Select(item => item.Value));
        }
        file.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(file, new("sections.odt"));
        Assert.Empty(reopened.Compatibility);
        var document = WordSdk.GetDocument(reopened);
        Assert.Equal(source.Paragraphs.Select(p => (p.Id, p.Text)), document.Paragraphs.Select(p => (p.Id, p.Text)));
        Assert.Equal(source.SectionBreaks.Select(s => (s.AfterParagraphId, s.Start, s.PageNumberStart)),
            document.SectionBreaks.Select(s => (s.AfterParagraphId, s.Start, s.PageNumberStart)));
        Assert.Null(document.SectionBreaks[1].Columns);
        Assert.Null(document.SectionBreaks[3].Page);
        var layouts = document.GetSectionLayouts();
        Assert.Equal(new TextColumnLayout(2, 18, true), layouts[1].Columns);
        Assert.Equal(layouts[1].Columns, layouts[2].Columns);
        Assert.Equal(source.SectionBreaks[2].Page, layouts[3].Page);
        Assert.Equal(new[] { new TextColumn(220, 24), new TextColumn(348) }, layouts[3].Columns.GetColumns(layouts[3].Page));
        Assert.Equal(layouts[3].Page, layouts[4].Page);
        Assert.Equal("Opening {PAGE} of {NUMPAGES}", layouts[3].HeaderFooter!.FirstHeader!.Template);
        Assert.Equal("Even {PAGE} of {NUMPAGES}", layouts[4].HeaderFooter!.EvenHeader!.Template);
        Assert.True(WordSdk.GetPageBand(reopened, source.Paragraphs[2].Id, true, TextPageVariant.Even).IsLinked);
        Assert.False(WordSdk.GetPageBand(reopened, source.Paragraphs[3].Id, true, TextPageVariant.Regular).IsLinked);
        Assert.Equal("", WordSdk.GetPageBand(reopened, source.Paragraphs[3].Id, false, TextPageVariant.Regular).Content!.Template);
        Assert.True(WordSdk.GetPageBand(reopened, source.Paragraphs[4].Id, true, TextPageVariant.Regular).IsLinked);

        var pdf = await DocumentOutput.RenderPdfAsync(reopened.GetSnapshot(), "ODT sections");
        Assert.Equal(6, pdf.PageCount);
        var bytes = ImmutableArray.Create(pdf.Bytes);
        Assert.Contains("Same page", await DocumentOutput.ReadPdfTextAsync(bytes, 1));
        Assert.Contains("Right column", await DocumentOutput.ReadPdfTextAsync(bytes, 1));
        Assert.True(string.IsNullOrWhiteSpace(await DocumentOutput.ReadPdfTextAsync(bytes, 2)));
        Assert.Contains("Opening 9 of 6", await DocumentOutput.ReadPdfTextAsync(bytes, 3));
        Assert.Contains("Even 10 of 6", await DocumentOutput.ReadPdfTextAsync(bytes, 4));
        Assert.Contains("Even 12 of 6", await DocumentOutput.ReadPdfTextAsync(bytes, 6));
    }

    [Fact]
    public async Task ReadsIndependentPageStylesOnTablesAndSectionsFromNativeOdf()
    {
        using var file = ForeignDocument();
        await using var session = await WordSdk.OpenAsync(file, new("native.odt"));
        Assert.Empty(session.Compatibility);
        var document = WordSdk.GetDocument(session);
        Assert.Equal(new[] { "Cover", "In columns", "", "Back to portrait" }, document.Paragraphs.Select(p => p.Text));
        var sections = document.SectionBreaks;
        Assert.Collection(sections,
            first => Assert.Equal(TextSectionStart.Continuous, first.Start),
            second =>
            {
                Assert.Equal(TextSectionStart.EvenPage, second.Start);
                Assert.Equal(8, second.PageNumberStart);
            },
            third => Assert.Equal(TextSectionStart.NextPage, third.Start));
        Assert.Equal(document.Paragraphs[1].Id, document.Tables[0].AfterParagraphId);
        Assert.Equal(document.Paragraphs[2].Id, sections[2].AfterParagraphId);
        var layouts = document.GetSectionLayouts();
        Assert.Equal(new TextColumnLayout(2, 20), layouts[1].Columns);
        Assert.Equal(780, layouts[2].Page.Width);
        Assert.Equal("Opening {PAGE}", layouts[2].HeaderFooter!.FirstHeader!.Template);
        Assert.Equal("Landscape", layouts[2].HeaderFooter!.Header!.Template);
        Assert.Equal(600, layouts[3].Page.Width);
        Assert.Equal("Portrait", layouts[3].HeaderFooter!.Header!.Template);

        Assert.True(WordSdk.RemoveSectionBreak(session, sections[2].AfterParagraphId).Changed);
        Assert.Equal(600, WordSdk.GetDocument(session).GetSectionLayouts()[2].Page.Width);
        Assert.True(session.Undo());
        await using var edit = WordSdk.FromDocument(WordSdk.GetDocument(session));
        using var rewritten = new MemoryStream();
        await edit.SaveCopyAsync(rewritten, Format.Odt);
        rewritten.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(rewritten, new("tables.odt"));
        var saved = WordSdk.GetDocument(reopened);
        Assert.Equal(document.Tables[0].Id, saved.Tables[0].Id);
        Assert.Equal(document.Tables[0].AfterParagraphId, saved.Tables[0].AfterParagraphId);
        Assert.Equal(document.Paragraphs.Select(p => p.Id), saved.Paragraphs.Select(p => p.Id));
        Assert.Equal(sections.Select(s => s.AfterParagraphId), saved.SectionBreaks.Select(s => s.AfterParagraphId));
    }

    [Fact]
    public async Task EditedNativeMasterContentTakesPrecedenceOverRetainedLinkMetadata()
    {
        var paragraph = TextParagraph.Create("Start");
        var source = new TextDocument(Guid.NewGuid(), [paragraph, TextParagraph.Create("Next")], new())
        {
            HeaderFooter = new(Header: new("Shared")),
            SectionBreaks = [new(paragraph.Id)]
        };
        await using var session = WordSdk.FromDocument(source);
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, Format.Odt);
        file.Position = 0;
        using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true))
        {
            var styles = ReadPart(zip, "styles.xml");
            var body = ReadPart(zip, "content.xml");
            var blocks = body.Descendants(Text + "p").ToArray();
            var name = (string?)blocks[^1].Attribute(Text + "style-name");
            var declaration = Assert.Single(body.Descendants(Style + "style"), item => (string?)item.Attribute(Style + "name") == name);
            var master = (string?)declaration.Attribute(Style + "master-page-name");
            Assert.Single(styles.Descendants(Style + "master-page"), item => (string?)item.Attribute(Style + "name") == master)
                .Element(Style + "header")!.Element(Text + "p")!.Value = "Changed independently";
            zip.GetEntry("styles.xml")!.Delete();
            using var entry = zip.CreateEntry("styles.xml").Open();
            styles.Save(entry);
        }
        file.Position = 0;
        await using var result = await WordSdk.OpenAsync(file, new("modified-master.odt"));
        var band = WordSdk.GetPageBand(result, paragraph.Id, true, TextPageVariant.Regular);
        Assert.False(band.IsLinked);
        Assert.Equal("Changed independently", band.Content!.Template);
    }

    [Fact]
    public async Task KeepsAnEmptyFinalSectionWithoutInsertingEditablePlaceholderText()
    {
        var first = TextParagraph.Create("End of content");
        var source = new TextDocument(Guid.NewGuid(), [first], new())
        {
            SectionBreaks = [new(first.Id, TextSectionStart.NextPage, new(700, 500, 45, 48, 45, 48))]
        };
        await using var session = WordSdk.FromDocument(source);
        using var file = new MemoryStream();
        await session.SaveCopyAsync(file, Format.Odt);
        file.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(file, new("empty-section.odt"));
        var document = WordSdk.GetDocument(reopened);
        Assert.Equal(first.Id, Assert.Single(document.Paragraphs).Id);
        Assert.Equal(first.Id, Assert.Single(document.SectionBreaks).AfterParagraphId);
        Assert.Equal(source.GetSectionLayouts()[1].Page, document.GetSectionLayouts()[1].Page);
    }

    private static TextDocument CreateDocument()
    {
        ImmutableArray<TextParagraph> paragraphs =
        [
            TextParagraph.Create("Introduction"), TextParagraph.Create("Same page"), TextParagraph.Create("Right column"),
            TextParagraph.Create("Wide opening"), TextParagraph.Create("Wide continuation"), TextParagraph.Create("Even appendix")
        ];
        var portrait = new PageSetup(520, 640, 40, 64, 42, 56);
        var landscape = new PageSetup(680, 460, 48, 62, 40, 55);
        var header = new RunningPageText("Landscape {PAGE} of {NUMPAGES}");
        return new(Guid.NewGuid(), paragraphs, portrait)
        {
            HeaderFooter = new(Header: new("Common {PAGE} of {NUMPAGES}"), Footer: new("Shared footer"),
                EvenHeader: new("Even {PAGE} of {NUMPAGES}"), DifferentEvenPages: true),
            SectionBreaks =
            [
                new(paragraphs[0].Id, TextSectionStart.Continuous) { Columns = new(2, 18, true) },
                new(paragraphs[1].Id, TextSectionStart.NextColumn),
                new(paragraphs[2].Id, TextSectionStart.OddPage, landscape,
                    new(Header: header, Footer: new(""), FirstHeader: new("Opening {PAGE} of {NUMPAGES}"),
                        DifferentFirstPage: true, HeaderDistance: 23), 9)
                { Columns = new(2, 24) { CustomColumns = [new(220, 24), new(348)] } },
                new(paragraphs[3].Id, TextSectionStart.NextPage, HeaderFooter: new(Header: header, HeaderDistance: 23)),
                new(paragraphs[4].Id, TextSectionStart.EvenPage, portrait) { Columns = new() }
            ]
        };
    }

    private static XElement ReadPart(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        return XElement.Load(stream);
    }

    private static MemoryStream ForeignDocument()
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("mimetype", "application/vnd.oasis.opendocument.text");
            Add("META-INF/manifest.xml", """
                <manifest:manifest xmlns:manifest="urn:oasis:names:tc:opendocument:xmlns:manifest:1.0" manifest:version="1.3">
                  <manifest:file-entry manifest:full-path="/" manifest:media-type="application/vnd.oasis.opendocument.text"/>
                  <manifest:file-entry manifest:full-path="content.xml" manifest:media-type="text/xml"/>
                  <manifest:file-entry manifest:full-path="styles.xml" manifest:media-type="text/xml"/>
                </manifest:manifest>
                """);
            Add("styles.xml", """
                <office:document-styles xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                  xmlns:style="urn:oasis:names:tc:opendocument:xmlns:style:1.0" xmlns:fo="urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0"
                  xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0" office:version="1.3">
                  <office:automatic-styles>
                    <style:page-layout style:name="A"><style:page-layout-properties fo:page-width="600pt" fo:page-height="780pt" fo:margin="42pt"/></style:page-layout>
                    <style:page-layout style:name="B"><style:page-layout-properties fo:page-width="780pt" fo:page-height="600pt" fo:margin="40pt"/></style:page-layout>
                    <style:page-layout style:name="BE" style:page-usage="left"><style:page-layout-properties fo:page-width="780pt" fo:page-height="600pt" fo:margin="40pt"/></style:page-layout>
                  </office:automatic-styles>
                  <office:master-styles>
                    <style:master-page style:name="Portrait" style:page-layout-name="A"><style:header><text:p>Portrait</text:p></style:header></style:master-page>
                    <style:master-page style:name="Landscape" style:page-layout-name="B"><style:header><text:p>Landscape</text:p></style:header></style:master-page>
                    <style:master-page style:name="Opening" style:page-layout-name="BE" style:next-style-name="Landscape">
                      <style:header><text:p>Opening <text:page-number text:select-page="current">8</text:page-number></text:p></style:header>
                    </style:master-page>
                  </office:master-styles>
                </office:document-styles>
                """);
            Add("content.xml", """
                <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                  xmlns:style="urn:oasis:names:tc:opendocument:xmlns:style:1.0" xmlns:fo="urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0"
                  xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0" xmlns:table="urn:oasis:names:tc:opendocument:xmlns:table:1.0"
                  office:version="1.3">
                  <office:automatic-styles>
                    <style:style style:name="Cover" style:family="paragraph" style:master-page-name="Portrait"/>
                    <style:style style:name="Columns" style:family="section"><style:section-properties>
                      <style:columns fo:column-count="2" fo:column-gap="20pt"/>
                    </style:section-properties></style:style>
                    <style:style style:name="Open" style:family="table" style:master-page-name="Opening">
                      <style:table-properties style:page-number="8"/>
                    </style:style>
                  </office:automatic-styles>
                  <office:body><office:text>
                    <text:p text:style-name="Cover">Cover</text:p>
                    <text:section text:name="Body columns" text:style-name="Columns"><text:p>In columns</text:p></text:section>
                    <table:table table:name="Landscape table" table:style-name="Open">
                      <table:table-column/><table:table-row><table:table-cell><text:p>Table opening</text:p></table:table-cell></table:table-row>
                    </table:table>
                    <text:p text:style-name="Cover">Back to portrait</text:p>
                  </office:text></office:body>
                </office:document-content>
                """);

            void Add(string name, string value)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(Encoding.UTF8.GetBytes(value));
            }
        }
        stream.Position = 0;
        return stream;
    }
}
