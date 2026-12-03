using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class OpenDocumentTextTests
{
    [Fact]
    public async Task ReadsOdtByPackageAndSavesBodyTablesPicturesAndNativeNumbering()
    {
        string path = Path.Combine(Path.GetTempPath(), $"works-odt-{Guid.NewGuid():N}.odt");
        try
        {
            await File.WriteAllBytesAsync(path, Fixture());
            await using var session = await WordSdk.OpenAsync(path);
            var source = WordSdk.GetDocument(session);
            Assert.Equal(Format.Odt, session.SourceFormat);
            Assert.Equal(1, source.Paragraphs[0].OutlineLevel);
            Assert.Equal("Quarterly budget", source.Paragraphs[1].Text);
            Assert.True(source.Paragraphs[1].Runs[0].Format.Bold);
            Assert.Equal("https://example.test/source", Assert.Single(source.Paragraphs[1].Links).Target);
            Assert.Equal("Page 3", source.HeaderFooter!.Header!.Resolve(3, 8));
            Assert.Equal(72, source.Page.Top);
            Assert.Equal("1.", TextNumbering.Resolve(source)[source.Paragraphs[2].Id].Text);
            Assert.Equal("2.", TextNumbering.Resolve(source)[source.Paragraphs[3].Id].Text);
            var outer = source.Tables.Single(table => table.ParentCellId is null);
            var nested = source.Tables.Single(table => table.ParentCellId is not null);
            Assert.Single(outer.VerticalMerges);
            Assert.Equal(2, outer.Rows[0].Cells[0].ColumnSpan);
            Assert.Equal("Data", nested.Rows[0].Cells[0].Paragraphs[0].Text);
            var picture = source.Paragraphs.SelectMany(p => p.Runs).Single(r => r.Picture is not null).Picture!;
            Assert.Equal("Review picture", picture.AlternateText);

            Assert.True(WordSdk.ApplyReplace(session, WordSdk.PreviewReplace(session, new("budget"), "forecast")).Changed);
            Assert.True(WordSdk.SetTableCellText(session, nested.Id, new(0, 0), "Reviewed").Changed);
            Assert.False(session.PreviewSave(path).RequiresConfirmation);
            await session.SaveAsync(path);
            Assert.Contains(session.PreviewSave(Format.Docx).Notices, item => item.Code == "ODT-METADATA");
            using var encoded = new MemoryStream(await File.ReadAllBytesAsync(path));
            await using var reopened = await WordSdk.OpenAsync(encoded, new WorksOpenOptions("renamed.docx"));
            var saved = WordSdk.GetDocument(reopened);
            Assert.Equal(Format.Odt, reopened.SourceFormat);
            Assert.Equal(source.Id, saved.Id);
            Assert.Equal(source.Paragraphs.Select(p => p.Id), saved.Paragraphs.Select(p => p.Id));
            Assert.Equal("Quarterly forecast", saved.Paragraphs[1].Text);
            Assert.Equal("Reviewed", WordSdk.GetTable(reopened, nested.Id).Rows[0].Cells[0].Paragraphs[0].Text);
            Assert.Equal(source.Assets[picture.AssetId].Bytes.ToArray(), saved.Assets[picture.AssetId].Bytes.ToArray());
            Assert.Equal("2.", TextNumbering.Resolve(saved)[source.Paragraphs[3].Id].Text);
            using var archive = ZipFile.OpenRead(path);
            Assert.Equal("mimetype", archive.Entries[0].FullName);
            using var metadataStream = archive.GetEntry("meta.xml")!.Open();
            Assert.Contains(XElement.Load(metadataStream).Descendants(),
                element => element.Name.LocalName == "title" && element.Value == "Original metadata title");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task AnUnmodeledOdtPartRemainsInOriginalAndEditedCopyRequiresConfirmation()
    {
        string path = Path.Combine(Path.GetTempPath(), $"works-odt-{Guid.NewGuid():N}.odt");
        try
        {
            byte[] original = Fixture(withOpaquePart: true);
            await File.WriteAllBytesAsync(path, original);
            await using var session = await WordSdk.OpenAsync(path);
            Assert.Contains(session.Compatibility, item => item.Code == "ODT-PART" && item.Location == "META-INF/extra.xml");
            using var unchanged = new MemoryStream();
            await session.SaveCopyAsync(unchanged, Format.Odt);
            Assert.Equal(original, unchanged.ToArray());

            Assert.True(WordSdk.ApplyReplace(session, WordSdk.PreviewReplace(session, new("budget"), "forecast")).Changed);
            Assert.True(session.PreviewSave(path).RequiresConfirmation);
            await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveAsync(path, new Jalium.Works.Engine.SaveOptions(AllowLoss: true)));
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            using var confirmed = new MemoryStream();
            await session.SaveCopyAsync(confirmed, Format.Odt, allowLoss: true);
            confirmed.Position = 0;
            await using var reopened = await WordSdk.OpenAsync(confirmed, new WorksOpenOptions("edited.odt"));
            Assert.Equal("Quarterly forecast", WordSdk.GetDocument(reopened).Paragraphs[1].Text);
        }
        finally { File.Delete(path); }
    }

    private static byte[] Fixture(bool withOpaquePart = false)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("mimetype", "application/vnd.oasis.opendocument.text");
            Add("META-INF/manifest.xml", """
                <manifest:manifest xmlns:manifest="urn:oasis:names:tc:opendocument:xmlns:manifest:1.0" manifest:version="1.3">
                  <manifest:file-entry manifest:full-path="/" manifest:media-type="application/vnd.oasis.opendocument.text"/>
                  <manifest:file-entry manifest:full-path="content.xml" manifest:media-type="text/xml"/>
                  <manifest:file-entry manifest:full-path="styles.xml" manifest:media-type="text/xml"/>
                  <manifest:file-entry manifest:full-path="meta.xml" manifest:media-type="text/xml"/>
                  <manifest:file-entry manifest:full-path="Pictures/review.png" manifest:media-type="image/png"/>
                </manifest:manifest>
                """);
            Add("content.xml", """
                <office:document-content xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                    xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0" xmlns:style="urn:oasis:names:tc:opendocument:xmlns:style:1.0"
                    xmlns:fo="urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0" xmlns:table="urn:oasis:names:tc:opendocument:xmlns:table:1.0"
                    xmlns:draw="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0" xmlns:svg="urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0"
                    xmlns:xlink="http://www.w3.org/1999/xlink" office:version="1.3">
                  <office:automatic-styles>
                    <style:style style:name="Strong" style:family="text"><style:text-properties fo:font-weight="bold"/></style:style>
                    <style:style style:name="Column" style:family="table-column"><style:table-column-properties style:column-width="2in"/></style:style>
                    <text:list-style style:name="Sequence"><text:list-level-style-number text:level="1" style:num-format="1" style:num-suffix="."/></text:list-style>
                  </office:automatic-styles>
                  <office:body><office:text>
                    <text:h text:outline-level="1">Review</text:h>
                    <text:p><text:span text:style-name="Strong">Quarterly</text:span><text:s/><text:a xlink:href="https://example.test/source">budget</text:a></text:p>
                    <text:list text:style-name="Sequence"><text:list-item><text:p>First</text:p></text:list-item><text:list-item><text:p>Second</text:p></text:list-item></text:list>
                    <table:table table:name="Projects">
                      <table:table-column table:style-name="Column" table:number-columns-repeated="2"/>
                      <table:table-header-rows><table:table-row>
                        <table:table-cell table:number-columns-spanned="2" table:number-rows-spanned="2"><text:p>Plan</text:p>
                          <table:table table:name="Details"><table:table-column table:style-name="Column"/>
                            <table:table-row><table:table-cell><text:p>Data</text:p></table:table-cell></table:table-row>
                          </table:table>
                        </table:table-cell><table:covered-table-cell/>
                      </table:table-row></table:table-header-rows>
                      <table:table-row><table:covered-table-cell table:number-columns-repeated="2"/></table:table-row>
                    </table:table>
                    <text:p><draw:frame text:anchor-type="as-char" svg:width="1in" svg:height="1in">
                      <draw:image xlink:href="Pictures/review.png"/><svg:desc>Review picture</svg:desc>
                    </draw:frame></text:p>
                  </office:text></office:body>
                </office:document-content>
                """);
            Add("styles.xml", """
                <office:document-styles xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                    xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0" xmlns:style="urn:oasis:names:tc:opendocument:xmlns:style:1.0"
                    xmlns:fo="urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0" office:version="1.3">
                  <office:automatic-styles>
                    <style:page-layout style:name="Page"><style:page-layout-properties fo:page-width="8in" fo:page-height="11in"
                        fo:margin-top="0.75in" fo:margin-left="0.75in" fo:margin-right="0.75in" fo:margin-bottom="0.75in"/>
                      <style:header-style><style:header-footer-properties fo:min-height="0.25in"/></style:header-style>
                    </style:page-layout>
                  </office:automatic-styles>
                  <office:master-styles><style:master-page style:name="Master" style:page-layout-name="Page">
                    <style:header><text:p>Page<text:s/><text:page-number text:select-page="current">1</text:page-number></text:p></style:header>
                  </style:master-page></office:master-styles>
                </office:document-styles>
                """);
            Add("meta.xml", """
                <office:document-meta xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
                    xmlns:dc="http://purl.org/dc/elements/1.1/" office:version="1.3">
                  <office:meta><dc:title>Original metadata title</dc:title></office:meta>
                </office:document-meta>
                """);
            using (var image = zip.CreateEntry("Pictures/review.png").Open())
                image.Write(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5ioAAAAASUVORK5CYII="));
            if (withOpaquePart) Add("META-INF/extra.xml", "<custom xmlns=\"urn:works:test\">Original opaque data</custom>");

            void Add(string name, string value)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(Encoding.UTF8.GetBytes(value));
            }
        }
        return output.ToArray();
    }
}
