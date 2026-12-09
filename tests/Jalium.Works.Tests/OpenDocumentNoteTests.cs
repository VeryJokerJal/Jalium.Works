using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class OpenDocumentNoteTests
{
    private static readonly XNamespace Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0",
        Style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";

    [Fact]
    public async Task NativeNotesKeepTheirAnchorsNumberingAndEditableBodies()
    {
        var start = TextParagraph.Create("条目😀 link") with
        {
            Links = [new(Guid.NewGuid(), 5, 4, TextLinkKind.External, "https://example.test/notes")]
        };
        var next = TextParagraph.Create("Next section");
        var cell = TextParagraph.Create("Source table");
        var table = new TextTable(Guid.NewGuid(), start.Id, [160], [new(Guid.NewGuid(), [new(Guid.NewGuid(), [cell])])]);
        var numbering = new TextNoteSettings(new(TextNoteRestart.EachSection, TextListFormat.DecimalZero, 3),
            new(Format: TextListFormat.LowerRoman, Start: 4), ShowFootnoteSeparator: false);
        Guid first = start.Id;
        await using var source = WordSdk.FromDocument(new TextDocument(Guid.NewGuid(), [start, next], new())
        {
            Tables = [table], SectionBreaks = [new(start.Id)], NoteSettings = numbering,
            Notes = [new(first, TextNoteKind.Footnote, start.Id, 7, "Introduction\n\nSecond\tline  ")]
        });
        WordSdk.AddNote(source, TextNoteKind.Endnote, start.Id, 7, "Endnote at the same anchor");
        Guid inTable = WordSdk.AddNote(source, TextNoteKind.Footnote, cell.Id, 0, "Table source");
        WordSdk.AddNote(source, TextNoteKind.Footnote, next.Id, next.Text.Length, "Section source");

        var preview = source.PreviewSave(Format.Odt);
        Assert.False(preview.RequiresConfirmation);
        Assert.Contains(preview.Notices, notice => notice.Code == "EXPORT-ODT-NOTE-RESTART");
        Assert.Contains(preview.Notices, notice => notice.Code == "EXPORT-ODT-NOTE-SEPARATOR");
        using var output = new MemoryStream();
        await source.SaveCopyAsync(output, Format.Odt);
        output.Position = 0;
        using (var zip = new ZipArchive(output, ZipArchiveMode.Read, leaveOpen: true))
        {
            using var content = zip.GetEntry("content.xml")!.Open();
            var native = XElement.Load(content).Descendants(Text + "note").ToArray();
            Assert.Equal(new[] { "03", "iv", "03", "04" }, native.Select(note => note.Element(Text + "note-citation")!.Value));
            Assert.Equal($"works-{first:N}", (string?)native[0].Attribute(Text + "id"));
            Assert.Equal("a", native[0].Parent?.Name.LocalName);
            Assert.Equal(3, native[0].Element(Text + "note-body")!.Elements(Text + "p").Count());
            using var styles = zip.GetEntry("styles.xml")!.Open();
            var settings = XElement.Load(styles);
            Assert.Equal(new[] { 2, 3 }, settings.Descendants(Text + "notes-configuration").Select(item => (int)item.Attribute(Text + "start-value")!));
            Assert.All(settings.Descendants(Style + "footnote-sep"), item => Assert.Equal("0pt", (string?)item.Attribute(Style + "width")));
        }
        output.Position = 0;
        await using var reopened = await WordSdk.OpenAsync(output, new("notes.odt"));
        Assert.Empty(reopened.Compatibility);
        Assert.Equal(numbering, WordSdk.GetDocument(reopened).NoteSettings);
        Assert.Equal(WordSdk.GetNotes(source).ToArray(), WordSdk.GetNotes(reopened).ToArray());
        Assert.Equal(start.Text, WordSdk.GetDocument(reopened).Paragraphs[0].Text);
        var link = Assert.Single(WordSdk.GetDocument(reopened).Paragraphs[0].Links);
        Assert.Equal((5, 4), (link.Start, link.Length));
        Assert.Equal(2, (await WordSdk.LocateNoteAsync(reopened, inTable))?.ReferencePage);

        Assert.True(WordSdk.UpdateNote(reopened, first, "Revised after opening").Changed);
        Assert.True(WordSdk.DeleteNote(reopened, inTable).Changed);
        Assert.True(reopened.Undo());
        using var docx = new MemoryStream();
        await reopened.SaveCopyAsync(docx, Format.Docx);
        docx.Position = 0;
        await using var converted = await WordSdk.OpenAsync(docx, new("notes.docx"));
        Assert.Equal(WordSdk.GetNotes(reopened).ToArray(), WordSdk.GetNotes(converted).ToArray());
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReadsExternalStartValuesAndReportsUnmodeledNoteFormatting(int nativeStart)
    {
        using var file = ForeignNotes(nativeStart);
        await using var opened = await WordSdk.OpenAsync(file, new("external.odt"));
        var document = WordSdk.GetDocument(opened);
        var notes = WordSdk.GetNotes(opened);
        Assert.Equal("待办😀完成", Assert.Single(document.Paragraphs).Text);
        Assert.Equal(new[] { "3", "iv" }, notes.Select(item => item.Label));
        Assert.All(notes, note => Assert.Equal(4, note.Note.Offset));
        Assert.Equal("Source  reviewed\tline\nSecond line", notes[0].Note.Body);
        Assert.Equal("Additional source", notes[1].Note.Body);
        Assert.Contains(opened.Compatibility, notice => notice.Code == "ODT-NOTE-BODY");
        Assert.DoesNotContain(opened.Compatibility, notice => notice.Code == "ODT-INLINE");
        Assert.False(opened.PreviewSave(Format.Odt).RequiresConfirmation);
        Assert.True(WordSdk.UpdateNote(opened, notes[0].Note.Id, "Revised source").Changed);
        Assert.True(opened.PreviewSave(Format.Odt).RequiresConfirmation);
    }

    private static MemoryStream ForeignNotes(int start)
    {
        var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("mimetype", "application/vnd.oasis.opendocument.text");
            Add("META-INF/manifest.xml", """
                <manifest:manifest xmlns:manifest="urn:oasis:names:tc:opendocument:xmlns:manifest:1.0" manifest:version="1.3">
                  <manifest:file-entry manifest:full-path="/" manifest:media-type="application/vnd.oasis.opendocument.text"/>
                  <manifest:file-entry manifest:full-path="content.xml" manifest:media-type="text/xml"/>
                  <manifest:file-entry manifest:full-path="styles.xml" manifest:media-type="text/xml"/>
                </manifest:manifest>
                """);
            Add("content.xml", """
                <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                    xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0" office:version="1.3">
                  <office:body><office:text>
                    <text:p>待办😀<text:note text:note-class="footnote" text:id="_ftn0"><text:note-citation>3</text:note-citation><text:note-body><text:p>Source<text:s text:c="2"/><text:span text:style-name="Strong">reviewed</text:span><text:tab/>line</text:p><text:p>Second line</text:p></text:note-body></text:note><text:note text:note-class="endnote" text:id="_edn0"><text:note-citation>4</text:note-citation><text:note-body><text:p>Additional source</text:p></text:note-body></text:note>完成</text:p>
                  </office:text></office:body>
                </office:document-content>
                """);
            Add("styles.xml", FormattableString.Invariant($"""
                <office:document-styles xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                    xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0" xmlns:style="urn:oasis:names:tc:opendocument:xmlns:style:1.0"
                    xmlns:fo="urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0" office:version="1.3">
                  <office:styles>
                    <style:style style:family="text" style:name="Strong"><style:text-properties fo:font-weight="bold"/></style:style>
                    <text:notes-configuration text:note-class="footnote" text:start-value="{start}" style:num-format="1" text:footnotes-position="page"/>
                    <text:notes-configuration text:note-class="endnote" text:start-value="3" style:num-format="i" text:footnotes-position="document"/>
                  </office:styles>
                </office:document-styles>
                """));

            void Add(string path, string value)
            {
                using var entry = zip.CreateEntry(path, CompressionLevel.NoCompression).Open();
                entry.Write(Encoding.UTF8.GetBytes(value));
            }
        }
        output.Position = 0;
        return output;
    }
}
