using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.PowerPoint;
using Jalium.Works.Sdk;
using WorksFormat = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed class OpenDocumentPresentationTests
{
    private const string Mime = "application/vnd.oasis.opendocument.presentation";
    private const string Namespaces = """
        xmlns:office="urn:oasis:names:tc:opendocument:xmlns:office:1.0"
        xmlns:draw="urn:oasis:names:tc:opendocument:xmlns:drawing:1.0"
        xmlns:style="urn:oasis:names:tc:opendocument:xmlns:style:1.0"
        xmlns:presentation="urn:oasis:names:tc:opendocument:xmlns:presentation:1.0"
        xmlns:text="urn:oasis:names:tc:opendocument:xmlns:text:1.0"
        xmlns:table="urn:oasis:names:tc:opendocument:xmlns:table:1.0"
        xmlns:svg="urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0"
        xmlns:fo="urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0"
        xmlns:xlink="http://www.w3.org/1999/xlink"
        xmlns:anim="urn:oasis:names:tc:opendocument:xmlns:animation:1.0"
        xmlns:smil="urn:oasis:names:tc:opendocument:xmlns:smil-compatible:1.0"
        """;
    private static readonly byte[] Picture = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a5ioAAAAASUVORK5CYII=");
    private static readonly byte[] Audio = Convert.FromHexString(
        "524946462800000057415645666D74201000000001000100401F0000803E000002001000646174610400000000000000");

    [Fact]
    public async Task OpensOdpByContentWithEditableObjectsAndNativeStyleInheritance()
    {
        using var input = Source();
        await using var session = await PowerPointSdk.OpenAsync(input, new("slides.pptx"));
        Assert.Equal(WorksFormat.Odp, session.SourceFormat);
        Assert.Equal(WorksFormat.Odp, DocumentStore.FormatForPath("Deck.ODP"));
        Assert.Empty(session.Compatibility);
        var deck = PowerPointSdk.GetDocument(session);
        Assert.Equal(720, deck.Width, 5);
        Assert.Equal(405, deck.Height, 5);
        var first = deck.Slides[0];
        Assert.Equal("#E0EEE8", first.Background);
        Assert.Equal("Presenter note", first.Notes);
        Assert.True(deck.Slides[1].Hidden);
        Assert.Single(first.InheritedArtwork);
        Assert.Equal(new SlideTransition(SlideTransitionKind.Fade, 850, AdvanceOnClick: false, AdvanceAfterMilliseconds: 3200),
            first.Transition);

        var title = first.Objects[0];
        Assert.Equal("方案  2026\tQ4\n新页", title.Text);
        Assert.Equal(new SlideAction(SlideActionKind.Slide, deck.Slides[1].Id), title.ClickAction);
        Assert.Equal(ParagraphAlignment.Center, title.RichText!.Paragraphs[0].Alignment);
        Assert.Contains(title.RichText.Paragraphs[0].Runs, run =>
            run.Text == "2026" && run.Style is { Bold: true, Italic: true, Color: "#415297", PointSize: 28, EastAsianFont: "Noto Sans CJK SC" });
        var group = first.Objects[1].Group!;
        Assert.Equal("Editable pair", group.Name);
        Assert.Equal(SlideObjectKind.Ellipse, group.Children[0].Kind);
        Assert.Equal(24, group.Children[0].Rotation, 4);
        Assert.True(group.Children[1].FlipVertical);
        var table = first.Objects[2].Table!;
        Assert.Equal(new SlideTableRange(0, 0, 0, 1), Assert.Single(table.Merges));
        Assert.Equal("合计", table.Rows[0].Cells[0].Text);
        Assert.Equal("#BAE6D1", table.Rows[0].Cells[0].Fill);
        Assert.Equal(new SlideTableBorder("#165541", .75), table.Rows[0].Cells[0].Borders!.Right);
        Assert.Equal(90, table.ColumnWidths[1], 5);
        var image = deck.Assets[first.Objects[3].AssetId!.Value];
        Assert.Equal(Picture, image.Bytes.ToArray());
        Assert.Equal(.6, first.Objects[3].PictureOpacity);
        Assert.Equal("Cover", first.Objects[3].AlternateText);
        Assert.Equal(Audio, deck.MediaAssets[first.Objects[4].Media!.EmbeddedAssetId!.Value].Bytes.ToArray());
    }

    [Fact]
    public async Task EditedOdpIsAtomicallySavedWithNativePackageAndRemainsEditable()
    {
        string path = Path.Combine(Path.GetTempPath(), $"Works-{Guid.NewGuid():N}.odp");
        try
        {
            using var external = Source();
            await File.WriteAllBytesAsync(path, external.ToArray());
            await using var session = await PowerPointSdk.OpenAsync(path);
            var prior = PowerPointSdk.GetDocument(session).Slides[0];
            ReplaceTitle(session, "Updated  年度计划");
            Assert.False(session.PreviewSave(path).RequiresConfirmation);
            var saved = await session.SaveAsync(path);
            Assert.Equal(WorksFormat.Odp, saved.Format);
            Assert.True(saved.SourceCommitted);
            byte[] native = await File.ReadAllBytesAsync(path);
            Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(native.AsSpan(8, 2)));
            Assert.Equal((ushort)0, BinaryPrimitives.ReadUInt16LittleEndian(native.AsSpan(28, 2)));
            Assert.Equal("mimetype" + Mime, Encoding.ASCII.GetString(native.AsSpan(30, 8 + Mime.Length)));

            using (var archive = new ZipArchive(new MemoryStream(native)))
            {
                Assert.Null(archive.GetEntry("[Content_Types].xml"));
                using var manifest = archive.GetEntry("META-INF/manifest.xml")!.Open();
                var entries = XElement.Load(manifest).Elements().Select(part =>
                    part.Attributes().First(attribute => attribute.Name.LocalName == "full-path").Value).ToArray();
                Assert.Contains("/", entries);
                Assert.Contains("content.xml", entries);
                Assert.Contains("styles.xml", entries);
                Assert.Contains(entries, path => path.EndsWith(".wav", StringComparison.Ordinal));
            }
            await using var opened = await PowerPointSdk.OpenAsync(path);
            var deck = PowerPointSdk.GetDocument(opened);
            var page = deck.Slides[0];
            Assert.Empty(opened.Compatibility);
            Assert.Equal(prior.Id, page.Id);
            Assert.Equal(prior.Objects[0].Id, page.Objects[0].Id);
            Assert.Equal("Updated  年度计划", page.Objects[0].Text);
            Assert.Equal(prior.Objects[0].ClickAction, page.Objects[0].ClickAction);
            Assert.Equal(prior.Transition, page.Transition);
            Assert.Equal(prior.Notes, page.Notes);
            Assert.Single(page.InheritedArtwork);
            Assert.Equal(prior.Objects[2].Table!.Merges.ToArray(), page.Objects[2].Table!.Merges.ToArray());
            Assert.Equal(Audio, deck.MediaAssets[page.Objects[4].Media!.EmbeddedAssetId!.Value].Bytes.ToArray());
            using var notebook = new MemoryStream();
            await opened.SaveCopyAsync(notebook, WorksFormat.Works);
            notebook.Position = 0;
            await using var recovered = await PowerPointSdk.OpenAsync(notebook, new("edit.jwork"));
            Assert.Equal(page.Objects[0].Text, PowerPointSdk.GetDocument(recovered).Slides[0].Objects[0].Text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task UnmappedSourcePartsRequireConfirmationAfterEditingAndArePreservedByVerbatimCopies()
    {
        using var external = Source(extra: """
            <draw:frame svg:width="30pt" svg:height="30pt"><draw:image xlink:href="https://example.invalid/external.png"/></draw:frame>
            <anim:par><anim:animate smil:targetElement="external" smil:attributeName="opacity"/></anim:par>
            """, includeSignature: true);
        await using var session = await PowerPointSdk.OpenAsync(external, new("original.odp"));
        Assert.Contains(session.Compatibility, notice => notice.Code == "ODP-IMAGE");
        Assert.Contains(session.Compatibility, notice => notice.Code == "ODP-ANIMATION");
        Assert.Contains(session.Compatibility, notice => notice.Code == "ODP-SIGNATURE");
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, WorksFormat.Odp);
        Assert.Equal(external.ToArray(), copy.ToArray());
        ReplaceTitle(session, "New source text");
        using var destination = new MemoryStream();
        var unconfirmed = await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveCopyAsync(destination, WorksFormat.Odp));
        Assert.Contains(unconfirmed.Notices, notice => notice.Code == "ODP-ANIMATION");
        Assert.Equal(0, destination.Length);
        await session.SaveCopyAsync(destination, WorksFormat.Odp, allowLoss: true);
        destination.Position = 0;
        await using var exported = await PowerPointSdk.OpenAsync(destination, new("converted.odp"));
        Assert.Equal("New source text", PowerPointSdk.GetDocument(exported).Slides[0].Objects[0].Text);
        Assert.DoesNotContain(exported.Compatibility, notice => notice.Code == "ODP-SIGNATURE");
    }

    [Fact]
    public async Task WarnsAboutVbaAnimationAndMediaSettingsBeforeReturningAnOdpCopy()
    {
        using var external = Source();
        await using var source = await PowerPointSdk.OpenAsync(external, new("source.odp"));
        var deck = PowerPointSdk.GetDocument(source);
        var slide = deck.Slides[0];
        var sound = slide.Objects[^1] with { Media = slide.Objects[^1].Media! with { Loop = true, Volume = .5 } };
        slide = slide with { Objects = slide.Objects.SetItem(slide.Objects.Length - 1, sound), Transition = new(SlideTransitionKind.Morph, 500) };
        byte[] vba = new byte[512];
        new byte[] { 0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1 }.CopyTo(vba, 0);
        await using var session = PowerPointSdk.FromDocument(deck with { Slides = deck.Slides.SetItem(0, slide), VbaProject = new([.. vba]) });
        using var destination = new MemoryStream();
        var rejected = await Assert.ThrowsAsync<WorksSdkException>(() => session.SaveCopyAsync(destination, WorksFormat.Odp));
        Assert.Contains(rejected.Notices, notice => notice.Code == "EXPORT-PPT-VBA");
        Assert.Contains(rejected.Notices, notice => notice.Code == "EXPORT-ODP-ANIMATION");
        Assert.Contains(rejected.Notices, notice => notice.Code == "EXPORT-ODP-MEDIA");
        Assert.Equal(0, destination.Length);
        await session.SaveCopyAsync(destination, WorksFormat.Odp, allowLoss: true);
        destination.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(destination, new("migrated.odp"));
        var actual = PowerPointSdk.GetDocument(reopened);
        Assert.Null(actual.VbaProject);
        Assert.Equal(Audio, actual.MediaAssets[actual.Slides[0].Objects[^1].Media!.EmbeddedAssetId!.Value].Bytes.ToArray());
    }

    [Fact]
    public async Task RejectsAnOdpWithInvalidOrMismatchedMetadata()
    {
        using var dtd = Source(header: "<!DOCTYPE office:document-content [<!ENTITY name 'Unexpected'>]>");
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentStore.OpenAsync(dtd, "has-dtd.odp"));
        using var mismatched = Source(declaredType: "application/vnd.oasis.opendocument.spreadsheet");
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentStore.OpenAsync(mismatched, "wrong-mime.odp"));
    }

    private static void ReplaceTitle(WorksSession session, string text)
    {
        var snapshot = session.GetSnapshot();
        var deck = (PresentationDocument)snapshot.Document;
        var slide = deck.Slides[0];
        var changed = slide with { Objects = slide.Objects.SetItem(0, slide.Objects[0].WithRichText(SlideRichText.FromPlainText(text))) };
        Assert.True(session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "odp-test",
            [new SetSlides(deck.Slides.SetItem(0, changed))])).Changed);
    }

    private static MemoryStream Source(string extra = "", bool includeSignature = false, string header = "", string declaredType = Mime)
    {
        var result = new MemoryStream();
        using (var zip = new ZipArchive(result, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("mimetype", Mime, CompressionLevel.NoCompression);
            Write("META-INF/manifest.xml", $"""
                <manifest:manifest xmlns:manifest="urn:oasis:names:tc:opendocument:xmlns:manifest:1.0" manifest:version="1.3">
                  <manifest:file-entry manifest:full-path="/" manifest:media-type="{declaredType}" manifest:version="1.3"/>
                  <manifest:file-entry manifest:full-path="content.xml" manifest:media-type="text/xml"/>
                  <manifest:file-entry manifest:full-path="styles.xml" manifest:media-type="text/xml"/>
                  <manifest:file-entry manifest:full-path="Pictures/cover.png" manifest:media-type="image/png"/>
                  <manifest:file-entry manifest:full-path="Media/note.wav" manifest:media-type="audio/wav"/>
                </manifest:manifest>
                """);
            Write("styles.xml", $"""
                <office:document-styles {Namespaces} office:version="1.3">
                  <office:font-face-decls><style:font-face style:name="CJK" svg:font-family="'Noto Sans CJK SC'"/></office:font-face-decls>
                  <office:styles>
                    <style:style style:name="Base" style:family="paragraph"><style:text-properties
                      fo:font-size="28pt" fo:color="#415297" style:font-name-asian="CJK"/></style:style>
                    <style:style style:name="Artwork" style:family="graphic"><style:graphic-properties draw:fill="solid" draw:fill-color="#123C56"/></style:style>
                  </office:styles>
                  <office:automatic-styles><style:page-layout style:name="Landscape"><style:page-layout-properties
                    fo:page-width="10in" fo:page-height="5.625in"/></style:page-layout></office:automatic-styles>
                  <office:master-styles><style:master-page style:name="Main" style:page-layout-name="Landscape">
                    <draw:rect draw:style-name="Artwork" svg:width="2cm" svg:height="1cm" svg:x="10pt" svg:y="25pt"/>
                  </style:master-page></office:master-styles>
                </office:document-styles>
                """);
            Write("content.xml", $"""
                {header}<office:document-content {Namespaces} office:version="1.3">
                  <office:automatic-styles>
                    <style:style style:name="Page" style:family="drawing-page"><style:drawing-page-properties
                      draw:fill="solid" draw:fill-color="#E0EEE8" smil:type="fade" smil:subtype="crossfade"
                      presentation:transition-type="automatic" presentation:duration="PT3.2S"/></style:style>
                    <style:style style:name="Hidden" style:family="drawing-page"><style:drawing-page-properties presentation:visibility="hidden"/></style:style>
                    <style:style style:name="Title" style:family="paragraph" style:parent-style-name="Base"><style:paragraph-properties fo:text-align="center"/></style:style>
                    <style:style style:name="Emphasis" style:family="text"><style:text-properties fo:font-style="italic" fo:font-weight="bold"/></style:style>
                    <style:style style:name="Cover" style:family="graphic"><style:graphic-properties draw:opacity="60%"/></style:style>
                    <style:style style:name="Width" style:family="table-column"><style:table-column-properties style:column-width="90pt"/></style:style>
                    <style:style style:name="Total" style:family="table-cell"><style:table-cell-properties fo:background-color="#BAE6D1" fo:border=".75pt solid #165541"/></style:style>
                  </office:automatic-styles>
                  <office:body><office:presentation>
                    <draw:page draw:name="Summary" xml:id="summary" draw:master-page-name="Main" draw:style-name="Page">
                      <draw:a xlink:href="#Details"><draw:frame svg:x="40pt" svg:y="35pt" svg:width="200pt" svg:height="70pt"><draw:text-box>
                        <text:p text:style-name="Title">方案 <text:s/><text:span text:style-name="Emphasis">2026</text:span><text:tab/>Q4<text:line-break/>新页</text:p>
                      </draw:text-box></draw:frame></draw:a>
                      <draw:g draw:name="Editable pair">
                        <draw:custom-shape svg:width="120pt" svg:height="40pt" draw:transform="translate(-60pt -20pt) rotate(-0.41887902) translate(160pt 155pt)">
                          <draw:enhanced-geometry svg:viewBox="0 0 100 100" draw:enhanced-path="M 0 50 A 0 50 0 50 0 50 ?x ?y W 0 0 100 100 0 50 ?x ?y Z N">
                            <draw:equation draw:name="theta" draw:formula="179.5 * pi / 180"/>
                            <draw:equation draw:name="x" draw:formula="50 + 50 * cos(?theta)"/>
                            <draw:equation draw:name="y" draw:formula="50 + 50 * sin(?theta)"/>
                          </draw:enhanced-geometry>
                        </draw:custom-shape>
                        <draw:line svg:x1="40pt" svg:y1="120pt" svg:x2="92pt" svg:y2="103pt"/>
                      </draw:g>
                      <draw:frame svg:x="240pt" svg:y="130pt" svg:width="270pt" svg:height="90pt">
                        <table:table><table:table-column table:style-name="Width" table:number-columns-repeated="3"/>
                          <table:table-row><table:table-cell table:style-name="Total" table:number-columns-spanned="2"><text:p>合计</text:p></table:table-cell>
                            <table:covered-table-cell/><table:table-cell><text:p>24</text:p></table:table-cell></table:table-row>
                          <table:table-row><table:table-cell table:number-columns-repeated="3"><text:p>空</text:p></table:table-cell></table:table-row>
                        </table:table>
                      </draw:frame>
                      <draw:frame draw:style-name="Cover" svg:x="50pt" svg:y="220pt" svg:width="50pt" svg:height="50pt">
                        <draw:image xlink:href="./Pictures/cover.png"/><svg:desc>Cover</svg:desc></draw:frame>
                      <draw:frame svg:x="135pt" svg:y="245pt" svg:width="50pt" svg:height="50pt">
                        <draw:plugin draw:mime-type="audio/wav" xlink:href="Media/note.wav"/></draw:frame>
                      <anim:par smil:begin="summary.begin"><anim:transitionFilter smil:type="fade" smil:subtype="crossfade" smil:dur="0.85s"/></anim:par>
                      <presentation:notes><draw:frame presentation:class="notes"><draw:text-box><text:p>Presenter note</text:p></draw:text-box></draw:frame></presentation:notes>
                      {extra}
                    </draw:page>
                    <draw:page draw:name="Details" draw:style-name="Hidden" draw:master-page-name="Main"/>
                  </office:presentation></office:body>
                </office:document-content>
                """);
            using (var part = zip.CreateEntry("Pictures/cover.png").Open()) part.Write(Picture);
            using (var part = zip.CreateEntry("Media/note.wav").Open()) part.Write(Audio);
            if (includeSignature) Write("META-INF/documentsignatures.xml", "<signatures/>");

            void Write(string name, string content, CompressionLevel compression = CompressionLevel.Optimal)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name, compression).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }
        result.Position = 0;
        return result;
    }
}
