using System.Buffers.Binary;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Jalium.Works.Engine;
using Jalium.Works.Output;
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

    [Fact]
    public async Task NativePrintMastersKeepIndependentPaperEditableFieldsAndThumbnailOrder()
    {
        using var input = PrintSource();
        await using var session = await PowerPointSdk.OpenAsync(input, new("print-master.odp"));
        Assert.Empty(session.Compatibility);
        var deck = PowerPointSdk.GetDocument(session);
        Assert.Equal(new PresentationPageSize(600, 900), deck.NotesPaper);
        Assert.Equal(new PresentationPageSize(800, 600), deck.HandoutPaper);
        var notes = Assert.IsType<PresentationPrintMaster>(deck.NotesMaster);
        Assert.Equal("Speaker copy", notes.Header!.Text);
        Assert.True(notes.Date!.AutomaticDate);
        Assert.Equal(new LogicalBounds(42, 72, 510, 280), notes.SlideFrame);
        Assert.Equal(new LogicalBounds(54, 408, 460, 396), notes.NotesBody!.Bounds);
        Assert.Equal(14, notes.NotesBody.PointSize);
        Assert.Equal("Cue one\nLook left", deck.Slides[0].Notes);
        Assert.Equal("Cue two", deck.Slides[1].Notes);
        var master = Assert.IsType<PresentationPrintMaster>(PowerPointSdk.GetHandoutMaster(session));
        Assert.Equal("Reviewed handout", master.Header!.Text);
        Assert.True(master.Header.Bold);
        Assert.True(master.Header.Italic);
        Assert.Equal("Noto Sans CJK SC", master.Header.EastAsianFont);
        Assert.Equal("#27394C", master.Header.Color);
        Assert.Equal(ParagraphAlignment.Center, master.Header.Alignment);
        Assert.False(master.Footer!.Visible);
        Assert.Equal("Office preview", master.Date!.Text);
        Assert.False(master.Date.AutomaticDate);
        Assert.True(master.PageNumber!.Visible);
        Assert.Equal("#F3F5F9", master.Background);
        Assert.Equal(4, master.HandoutFrames.Length);
        Assert.Equal(2, master.Artwork.Length);
        Assert.True(deck.Assets.ContainsKey(master.Artwork[1].AssetId!.Value));

        var handoutOptions = new PresentationPrintOptions
        {
            Layout = PresentationPrintLayout.Handouts, SlidesPerHandout = 4, ShowSlideNumbers = false
        };
        var rows = PowerPointSdk.PreparePrint(session, handoutOptions);
        var columns = PowerPointSdk.PreparePrint(session, handoutOptions with { HandoutOrder = PresentationHandoutOrder.Columns });
        Assert.Equal(new PresentationPrintPaper(800, 600), rows.Paper);
        Assert.Collection(Assert.Single(rows.Pages).Slides,
            placement => Assert.Equal(new(1, master.HandoutFrames[0]), placement),
            placement => Assert.Equal(new(2, master.HandoutFrames[2]), placement));
        Assert.Equal(master.HandoutFrames[1], Assert.Single(columns.Pages).Slides[1].Bounds);
        var notesJob = PowerPointSdk.PreparePrint(session, new() { Layout = PresentationPrintLayout.Notes, ShowSlideNumbers = false });
        Assert.Equal(new PresentationPrintPaper(600, 900), notesJob.Paper);
        Assert.Equal(notes.SlideFrame, notesJob.Pages[1].Slides[0].Bounds);
        var pdf = await notesJob.RenderPdfAsync("Speaker packet");
        using (var rendered = UglyToad.PdfPig.PdfDocument.Open(pdf.Bytes))
        {
            Assert.Equal(2, rendered.NumberOfPages);
            Assert.Contains("Cue one", rendered.GetPage(1).Text);
            Assert.DoesNotContain("Cue two", rendered.GetPage(1).Text);
            Assert.Contains("Cue two", rendered.GetPage(2).Text);
        }

        var edited = master with { Header = master.Header with { Text = "Final packet" } };
        Assert.True(PowerPointSdk.SetHandoutMaster(session, edited).Changed);
        string path = Path.Combine(Path.GetTempPath(), $"Print-master-{Guid.NewGuid():N}.odp");
        try
        {
            Assert.False(session.PreviewSave(WorksFormat.Odp).RequiresConfirmation);
            await session.SaveAsync(path);
            using (var archive = ZipFile.OpenRead(path))
            {
                var styles = Part(archive, "styles.xml");
                XNamespace style = styles.GetNamespaceOfPrefix("style")!;
                XNamespace draw = styles.GetNamespaceOfPrefix("draw")!;
                XNamespace presentation = styles.GetNamespaceOfPrefix("presentation")!;
                var handout = Assert.Single(styles.Descendants(style + "handout-master"));
                Assert.Equal(4, handout.Elements(draw + "page-thumbnail").Count());
                Assert.Equal(4, Assert.Single(styles.Descendants(style + "presentation-page-layout")).Elements().Count());
                var content = Part(archive, "content.xml");
                Assert.Contains(content.Descendants(presentation + "header-decl"), element => element.Value == "Final packet");
                Assert.Equal(new[] { "1", "2" }, content.Descendants(presentation + "notes")
                    .Select(note => (string?)note.Element(draw + "page-thumbnail")?.Attribute(draw + "page-number")));
            }
            await using var reopened = await PowerPointSdk.OpenAsync(path);
            Assert.Empty(reopened.Compatibility);
            var copy = PowerPointSdk.GetDocument(reopened);
            Assert.Equal(deck.NotesPaper, copy.NotesPaper);
            Assert.Equal(deck.HandoutPaper, copy.HandoutPaper);
            Assert.Equal(notes.NotesBody, copy.NotesMaster!.NotesBody);
            Assert.Equal(notes.Date, copy.NotesMaster.Date);
            Assert.Equal(deck.Slides.Select(slide => slide.Notes), copy.Slides.Select(slide => slide.Notes));
            var saved = Assert.IsType<PresentationPrintMaster>(copy.HandoutMaster);
            Assert.Equal(edited.Header, saved.Header);
            Assert.Equal(master.Footer, saved.Footer);
            Assert.Equal(master.HandoutFrames.ToArray(), saved.HandoutFrames.ToArray());
            Assert.Equal(master.Artwork.Select(shape => (shape.Bounds, shape.Fill, shape.AssetId)),
                saved.Artwork.Select(shape => (shape.Bounds, shape.Fill, shape.AssetId)));
            var savedHandout = PowerPointSdk.PreparePrint(reopened, handoutOptions);
            var booklet = await savedHandout.RenderPdfAsync("Handout");
            using var printed = UglyToad.PdfPig.PdfDocument.Open(booklet.Bytes);
            Assert.Equal(800, (double)printed.GetPage(1).Width);
            Assert.Contains("Final packet", printed.GetPage(1).Text);
            Assert.DoesNotContain("Private draft", printed.GetPage(1).Text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task PrintMasterCompatibilityExplainsDifferentNotesLayoutsAndPowerPointConversion()
    {
        using var input = PrintSource(differentNotesLayout: true);
        await using var session = await PowerPointSdk.OpenAsync(input, new("per-page-notes.odp"));
        Assert.Contains(session.Compatibility, notice => notice.Code == "ODP-NOTES-LAYOUT");
        using var exact = new MemoryStream();
        await session.SaveCopyAsync(exact, WorksFormat.Odp);
        Assert.Equal(input.ToArray(), exact.ToArray());
        var master = PowerPointSdk.GetHandoutMaster(session)!;
        PowerPointSdk.SetHandoutMaster(session, master with { Background = "#E7F0F5" });
        Assert.Contains(session.PreviewSave(WorksFormat.Odp).Notices, notice => notice.Code == "ODP-NOTES-LAYOUT");

        var pptx = session.PreviewSave(WorksFormat.Pptx);
        Assert.Contains(pptx.Notices, notice => notice.Code == "EXPORT-PPT-HANDOUT-PAPER");
        Assert.Contains(pptx.Notices, notice => notice.Code == "EXPORT-PPT-HANDOUT-LAYOUT");
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, WorksFormat.Pptx, allowLoss: true);
        copy.Position = 0;
        using (var native = global::DocumentFormat.OpenXml.Packaging.PresentationDocument.Open(copy, false))
            Assert.Empty(new global::DocumentFormat.OpenXml.Validation.OpenXmlValidator().Validate(native).Select(error => error.Description));
        copy.Position = 0;
        await using var reopened = await PowerPointSdk.OpenAsync(copy, new("per-page-notes.pptx"));
        var converted = PowerPointSdk.GetDocument(reopened);
        Assert.Equal(new PresentationPageSize(600, 900), converted.NotesPaper);
        Assert.Equal("Reviewed handout", converted.HandoutMaster!.Header!.Text);
        Assert.Equal(10.5, converted.HandoutMaster.Header.PointSize);
        Assert.Equal(new LogicalBounds(90, 243, 150, 18), converted.HandoutMaster.Header.Bounds);
        Assert.Equal(new[] { "Cue one\nLook left", "Cue two" }, converted.Slides.Select(slide => slide.Notes));

        using var journal = new MemoryStream();
        await session.SaveCopyAsync(journal, WorksFormat.Works, allowLoss: true);
        journal.Position = 0;
        await using var nativeJournal = await PowerPointSdk.OpenAsync(journal, new("per-page-notes.jwork"));
        var retained = PowerPointSdk.GetDocument(nativeJournal);
        Assert.Equal(new PresentationPageSize(800, 600), retained.HandoutPaper);
        Assert.Equal(master.HandoutFrames.ToArray(), retained.HandoutMaster!.HandoutFrames.ToArray());
    }

    private static XElement Part(ZipArchive archive, string path)
    {
        using var entry = archive.GetEntry(path)!.Open();
        return XElement.Load(entry);
    }

    private static MemoryStream PrintSource(bool differentNotesLayout = false)
    {
        var result = new MemoryStream();
        using (var zip = new ZipArchive(result, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("mimetype", Mime, CompressionLevel.NoCompression);
            Write("META-INF/manifest.xml", """
                <manifest:manifest xmlns:manifest="urn:oasis:names:tc:opendocument:xmlns:manifest:1.0" manifest:version="1.3">
                  <manifest:file-entry manifest:full-path="/" manifest:media-type="application/vnd.oasis.opendocument.presentation" manifest:version="1.3"/>
                  <manifest:file-entry manifest:full-path="content.xml" manifest:media-type="text/xml"/>
                  <manifest:file-entry manifest:full-path="styles.xml" manifest:media-type="text/xml"/>
                  <manifest:file-entry manifest:full-path="Pictures/mark.png" manifest:media-type="image/png"/>
                </manifest:manifest>
                """);
            Write("styles.xml", $"""
                <office:document-styles {Namespaces} office:version="1.3">
                  <office:styles>
                    <style:style style:name="PrintText" style:family="paragraph">
                      <style:paragraph-properties fo:text-align="center"/>
                      <style:text-properties fo:font-size="14pt" fo:font-weight="bold" fo:font-style="italic"
                        fo:color="#27394C" fo:font-family="Noto Sans" style:font-family-asian="Noto Sans CJK SC"/>
                    </style:style>
                  </office:styles>
                  <office:automatic-styles>
                    <style:page-layout style:name="Slides"><style:page-layout-properties fo:page-width="720pt" fo:page-height="540pt"/></style:page-layout>
                    <style:page-layout style:name="Notes"><style:page-layout-properties fo:page-width="600pt" fo:page-height="900pt"/></style:page-layout>
                    <style:page-layout style:name="Handout"><style:page-layout-properties fo:page-width="800pt" fo:page-height="600pt"/></style:page-layout>
                    <style:style style:name="Print" style:family="drawing-page"><style:drawing-page-properties
                      draw:fill="solid" draw:fill-color="#F3F5F9" presentation:display-header="true"
                      presentation:display-date-time="true" presentation:display-footer="false" presentation:display-page-number="true"/></style:style>
                    <style:style style:name="Accent" style:family="graphic"><style:graphic-properties draw:fill="solid" draw:fill-color="#4E6383"/></style:style>
                  </office:automatic-styles>
                  <office:master-styles>
                    <style:handout-master style:page-layout-name="Handout" draw:style-name="Print"
                      presentation:use-header-name="HandoutHeader" presentation:use-footer-name="HandoutFooter" presentation:use-date-time-name="HandoutDate">
                      <draw:page-thumbnail svg:x="120pt" svg:y="100pt" svg:width="200pt" svg:height="130pt"/>
                      <draw:page-thumbnail svg:x="120pt" svg:y="290pt" svg:width="200pt" svg:height="130pt"/>
                      <draw:page-thumbnail svg:x="500pt" svg:y="100pt" svg:width="200pt" svg:height="130pt"/>
                      <draw:page-thumbnail svg:x="500pt" svg:y="290pt" svg:width="200pt" svg:height="130pt"/>
                      <draw:rect draw:style-name="Accent" svg:x="36pt" svg:y="56pt" svg:width="708pt" svg:height="2pt"/>
                      <draw:frame svg:x="42pt" svg:y="476pt" svg:width="30pt" svg:height="30pt">
                        <draw:image xlink:href="Pictures/mark.png" xlink:type="simple"/>
                      </draw:frame>
                      <draw:frame presentation:class="header" svg:x="120pt" svg:y="24pt" svg:width="200pt" svg:height="24pt"><draw:text-box>
                        <text:p text:style-name="PrintText"><presentation:header/></text:p>
                      </draw:text-box></draw:frame>
                      <draw:frame presentation:class="footer" svg:x="120pt" svg:y="540pt" svg:width="200pt" svg:height="24pt"><draw:text-box>
                        <text:p><presentation:footer/></text:p>
                      </draw:text-box></draw:frame>
                      <draw:frame presentation:class="date-time" svg:x="500pt" svg:y="24pt" svg:width="200pt" svg:height="24pt"><draw:text-box>
                        <text:p><presentation:date-time/></text:p>
                      </draw:text-box></draw:frame>
                      <draw:frame presentation:class="page-number" svg:x="650pt" svg:y="540pt" svg:width="50pt" svg:height="24pt"><draw:text-box>
                        <text:p><text:page-number text:select-page="current">1</text:page-number></text:p>
                      </draw:text-box></draw:frame>
                    </style:handout-master>
                    <style:master-page style:name="Default" style:page-layout-name="Slides">
                      <presentation:notes style:page-layout-name="Notes" draw:style-name="Print">
                        <draw:page-thumbnail presentation:class="page" svg:x="42pt" svg:y="72pt" svg:width="510pt" svg:height="280pt"/>
                        <draw:frame presentation:class="notes" presentation:placeholder="true" draw:text-style-name="PrintText"
                          svg:x="54pt" svg:y="408pt" svg:width="460pt" svg:height="396pt"><draw:text-box/></draw:frame>
                        <draw:frame presentation:class="header" svg:x="42pt" svg:y="20pt" svg:width="260pt" svg:height="24pt"><draw:text-box>
                          <text:p><presentation:header/></text:p>
                        </draw:text-box></draw:frame>
                        <draw:frame presentation:class="date-time" svg:x="330pt" svg:y="20pt" svg:width="225pt" svg:height="24pt"><draw:text-box>
                          <text:p><presentation:date-time/></text:p>
                        </draw:text-box></draw:frame>
                      </presentation:notes>
                    </style:master-page>
                  </office:master-styles>
                </office:document-styles>
                """);
            string extra = differentNotesLayout ? " svg:width=\"380pt\"" : "";
            Write("content.xml", $"""
                <office:document-content {Namespaces} office:version="1.3">
                  <office:body><office:presentation>
                    <presentation:header-decl presentation:name="HandoutHeader">Reviewed handout</presentation:header-decl>
                    <presentation:footer-decl presentation:name="HandoutFooter">Private draft</presentation:footer-decl>
                    <presentation:date-time-decl presentation:name="HandoutDate" presentation:source="fixed">Office preview</presentation:date-time-decl>
                    <presentation:header-decl presentation:name="NotesHeader">Speaker copy</presentation:header-decl>
                    <presentation:date-time-decl presentation:name="NotesDate" presentation:source="current-date"/>
                    <draw:page draw:name="One" draw:master-page-name="Default">
                      <presentation:notes presentation:use-header-name="NotesHeader" presentation:use-date-time-name="NotesDate">
                        <draw:frame presentation:class="notes"><draw:text-box><text:p>Cue one</text:p><text:p>Look left</text:p></draw:text-box></draw:frame>
                      </presentation:notes>
                    </draw:page>
                    <draw:page draw:name="Two" draw:master-page-name="Default">
                      <presentation:notes presentation:use-header-name="NotesHeader" presentation:use-date-time-name="NotesDate">
                        <draw:frame presentation:class="notes"{extra}><draw:text-box><text:p>Cue two</text:p></draw:text-box></draw:frame>
                      </presentation:notes>
                    </draw:page>
                  </office:presentation></office:body>
                </office:document-content>
                """);
            using (var image = zip.CreateEntry("Pictures/mark.png").Open())
                image.Write(PngPageWriter.EncodeRgba(1, 1, [78, 99, 131, 255]));

            void Write(string path, string content, CompressionLevel level = CompressionLevel.Optimal)
            {
                using var entry = zip.CreateEntry(path, level).Open();
                entry.Write(Encoding.UTF8.GetBytes(content));
            }
        }
        result.Position = 0;
        return result;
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
