using System.IO.Compression;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Notes;
using Jalium.Works.Output;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Jalium.Works.Tests;

public sealed class NotesExchangeTests
{
    private static NotesSession Sample(out Guid id)
    {
        var session = NotesSdk.Create();
        var page = session.Snapshot.Nodes.Last() with { Title = "供应商走访纪要" };
        id = page.Id;
        var other = page with { Id = Guid.NewGuid(), Title = "NEVER_SHARE" };
        var file = NotesAsset.Create("交付记录.txt", "text/plain", "ORIGINAL_ATTACHMENT"u8);
        var image = NotesAsset.Create("印记.png", "image/png",
            PngPageWriter.EncodeRgba(1, 1, [73, 105, 77, 255]));
        var table = new NotesObject(Guid.NewGuid(), id, new(454, 50, 326, 142),
            new NotesTable([["工作项", "进展"], ["采购", "已确认"], ["交货", "待复核"]]));
        var text = new NotesObject(Guid.NewGuid(), id, new(45, 50, 380, 181), new NotesText(
            [new("访谈结论", NotesBlockKind.Heading), new("交付需要两周", NotesBlockKind.Task, true),
             new("查看进展", Target: new(id, table.Id)), new("来源", Target: new(other.Id)),
             new("A&B <script>")])) { Tags = ["采购"] };
        var ink = new NotesObject(Guid.NewGuid(), id, new(500, 218, 130, 82), new NotesInk(
            [new(Guid.NewGuid(), "#226349", 4, [new(6, 35, .4f), new(45, 65, .8f), new(117, 5, .95f)])]));
        var attachment = new NotesObject(Guid.NewGuid(), id, new(45, 246, 224, 105), new NotesAttachment(file.Id, "交付清单"))
        {
            SourceText = [new(NotesSourceKind.Transcript, "INTERNAL_TRANSCRIPT", StartsAt: TimeSpan.FromSeconds(3))]
        };
        var mark = new NotesObject(Guid.NewGuid(), id, new(282, 246, 143, 105), new NotesImage(image.Id, "印记"));
        session.Apply(0, new SetNotesNode(page), new SetNotesNode(other), new SetNotesAsset(file), new SetNotesAsset(image),
            new SetNotesObject(table), new SetNotesObject(text), new SetNotesObject(ink), new SetNotesObject(attachment),
            new SetNotesObject(mark), new SetNotesObject(text with
            {
                Id = Guid.NewGuid(), PageId = other.Id, Content = NotesText.FromText("HIDDEN_TEXT")
            }), new SaveNotesPageVersion(page.Id, "INTERNAL_HISTORY"));
        return session;
    }

    [Fact]
    public async Task SinglePageShareChecksEachOperationAndExpiresWhenTheSourceChanges()
    {
        using var session = Sample(out var page);
        using var text = session.SharePage(1, page, NotesShareRights.Text);
        Assert.Contains("访谈结论", text.ReadText());
        Assert.DoesNotContain("jwork-notes", text.ReadText());
        Assert.Throws<UnauthorizedAccessException>(() => text.CreateLink());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => text.ExportAsync(NotesFormat.Html));
        using var visual = session.SharePage(1, page, NotesShareRights.Presentation | NotesShareRights.Text);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => visual.ExportAsync(NotesFormat.PagePackage));
        using var link = session.SharePage(1, page, NotesShareRights.PageLink);
        Assert.Equal(page, NotesSdk.ResolveLink(session.Snapshot, link.CreateLink())!.PageId);
        link.Dispose();
        Assert.Throws<ObjectDisposedException>(() => link.CreateLink());
        session.Apply(1, new TrashNotesPage(page));
        Assert.Throws<NotesConflictException>(() => text.ReadText());
        await Assert.ThrowsAsync<NotesConflictException>(() => visual.ExportAsync(NotesFormat.Pdf));
        Assert.Throws<InvalidOperationException>(() => session.SharePage(2, page, NotesShareRights.All));
    }

    [Fact]
    public async Task PrivatePageRequiresExplicitReleaseAndRelockingRevokesIt()
    {
        using var session = Sample(out var id);
        var section = session.Snapshot.Nodes[1].Id;
        const string password = "temporary notebook share";
        var closed = await session.ProtectSectionAsync(section, 1, password);
        Assert.Throws<ArgumentException>(() => session.SharePage(closed.Revision, id, NotesShareRights.All));
        var open = await session.UnlockSectionAsync(section, closed.Revision, password);
        Assert.Throws<UnauthorizedAccessException>(() => session.SharePage(open.Revision, id, NotesShareRights.Text));
        using var share = session.SharePage(open.Revision, id, NotesShareRights.All, allowProtectedContent: true);
        Assert.Contains("不受分区密码保护", share.Describe(NotesFormat.Html).Summary);
        await session.LockSectionAsync(section, open.Revision);
        Assert.Throws<NotesConflictException>(() => share.ReadText());
    }

    [Fact]
    public async Task PdfAndPngPrintOnlyTheSelectedPage()
    {
        using var session = Sample(out var id);
        using var share = session.SharePage(1, id, NotesShareRights.Presentation | NotesShareRights.Text);
        var png = await share.ExportAsync(NotesFormat.Png);
        var raster = RasterAsset.Read(png.Bytes);
        Assert.Equal(RasterFormat.Png, raster.Format);
        Assert.True(raster.PixelWidth >= 740 && raster.PixelHeight >= 420);
        Assert.True(RasterAssetDecoder.Decode(raster).Pixels.Distinct().Count() > 12);
        var pdf = await share.ExportAsync(NotesFormat.Pdf);
        using var doc = PdfReader.Open(pdf.Bytes);
        Assert.Equal(1, doc.NumberOfPages);
        var text = doc.GetPage(1).Text;
        Assert.Contains("供应商走访纪要", text);
        Assert.Contains("访谈结论", text);
        Assert.Contains("待复核", text);
        Assert.DoesNotContain("NEVER_SHARE", text);
        Assert.DoesNotContain("INTERNAL", text);
        Assert.DoesNotContain("ORIGINAL_ATTACHMENT", text);
        var preview = await NotesSdk.ReviewImportAsync("export.pdf", pdf.Bytes);
        Assert.True(preview.Report.CanProceed, preview.Report.Summary);
        Assert.Equal(1, preview.Report.Files);
        Assert.True((await NotesSdk.ReviewImportAsync("picture.png", png.Bytes)).Report.CanProceed);
    }

    [Fact]
    public async Task HtmlPreservesEditableTablesAndEscapesTextWithoutExposingOriginals()
    {
        using var session = Sample(out var id);
        using var share = session.SharePage(1, id, NotesShareRights.Presentation | NotesShareRights.Text);
        var html = await share.ExportAsync(NotesFormat.Html);
        string source = Encoding.UTF8.GetString(html.Bytes);
        Assert.Contains("A&amp;B &lt;script&gt;", source);
        Assert.Contains("data:image/png;base64,", source);
        Assert.DoesNotContain("NEVER_SHARE", source);
        Assert.DoesNotContain("HIDDEN_TEXT", source);
        Assert.DoesNotContain("INTERNAL", source);
        Assert.DoesNotContain("ORIGINAL_ATTACHMENT", source);
        var restored = await NotesSdk.ReviewImportAsync("copy.html", html.Bytes);
        Assert.True(restored.Report.CanProceed, restored.Report.Summary);
        using var target = NotesSdk.Create();
        var result = target.ImportPage(0, target.Snapshot.Nodes[1].Id, restored);
        Assert.Contains(result.Snapshot.Objects, item => item.Content is NotesTable t && t.Rows[2][1] == "待复核");
        Assert.Contains(result.Snapshot.Objects, item => item.Content is NotesImage);
        Assert.Contains("交付需要两周", NotesSdk.ExportPageText(result.Snapshot, result.PageId));
    }

    [Fact]
    public async Task ImportingTheSamePackageTwiceMakesIndependentPagesWithLocalLinks()
    {
        using var source = Sample(out var id);
        using var share = source.SharePage(1, id, NotesShareRights.All);
        var zip = await share.ExportAsync(NotesFormat.PagePackage);
        var preview = await NotesSdk.ReviewImportAsync("archive.zip", zip.Bytes);
        Assert.True(preview.Report.CanProceed, preview.Report.Summary);
        Assert.Equal(2, preview.Report.Files);
        using var target = NotesSdk.Create();
        var section = target.Snapshot.Nodes[1].Id;
        var one = target.ImportPage(0, section, preview);
        var two = target.ImportPage(one.Snapshot.Revision, section, preview);
        Assert.NotEqual(one.PageId, two.PageId);
        Assert.Empty(two.Snapshot.History);
        Assert.Equal(4, two.Snapshot.Assets.Length);
        Assert.Equal(2, NotesSdk.Search(two.Snapshot, "INTERNAL_TRANSCRIPT").Length);
        Assert.Empty(NotesSdk.Search(two.Snapshot, "HIDDEN_TEXT"));
        foreach (var page in new[] { one.PageId, two.PageId })
        {
            var cards = two.Snapshot.Objects.Where(item => item.PageId == page).ToArray();
            var blocks = cards.Select(item => item.Content).OfType<NotesText>().Single().Blocks;
            var link = blocks.Single(b => b.Target is not null).Target;
            Assert.Equal(new NotesTarget(page, cards.Single(o => o.Content is NotesTable).Id), link);
            Assert.Equal(.95f, cards.Select(o => o.Content).OfType<NotesInk>().Single().Strokes.Single().Points[^1].Pressure);
            var asset = cards.Select(o => o.Content).OfType<NotesAttachment>().Single().AssetId;
            Assert.Equal("ORIGINAL_ATTACHMENT", Encoding.UTF8.GetString(two.Snapshot.Assets.Single(f => f.Id == asset).Bytes.AsSpan()));
        }
        Assert.Throws<NotesConflictException>(() => target.ImportPage(0, section, preview));
    }

    [Fact]
    public async Task PreviewPagesReferenceOnePdfAndIndependentPictures()
    {
        using var session = Sample(out var id);
        using var shared = session.SharePage(1, id, NotesShareRights.All);
        var pdf = await shared.ExportAsync(NotesFormat.Pdf);
        var original = await NotesSdk.ReviewImportAsync("会议.pdf", pdf.Bytes);
        byte[] first = PngPageWriter.EncodeRgba(1, 1, [22, 66, 88, 255]);
        byte[] second = PngPageWriter.EncodeRgba(1, 1, [99, 55, 22, 255]);
        var printout = NotesSdk.AddPdfPrintout(original, 3, [first, second]);
        Assert.Contains("前 2 页", printout.Report.Summary);
        using var target = NotesSdk.Create();
        var current = target.ImportPage(0, target.Snapshot.Nodes[1].Id, printout);
        var pages = current.Snapshot.Objects.Select(o => Assert.IsType<NotesAttachment>(o.Content)).ToArray();
        Assert.Equal(2, pages.Length);
        var file = current.Snapshot.Assets.Single(a => a.MediaType == "application/pdf");
        Assert.True(file.Bytes.AsSpan().SequenceEqual(pdf.Bytes));
        Assert.All(pages, p => Assert.Equal(file.Id, p.AssetId));
        Assert.NotEqual(pages[0].PreviewAssetId, pages[1].PreviewAssetId);
        Assert.Equal(3, current.Snapshot.Assets.Length);
        Assert.Throws<ArgumentOutOfRangeException>(() => NotesSdk.AddPdfPrintout(original, 1, [first, second]));
        Assert.Throws<InvalidDataException>(() => NotesSdk.AddPdfPrintout(original, 1, [pdf.Bytes]));
    }

    [Fact]
    public async Task ExistingDestinationAndCancelledExportLeaveNoTemporaryFiles()
    {
        var root = Directory.CreateTempSubdirectory("works-notes-output-");
        var destination = Path.Combine(root.FullName, "保留.html");
        try
        {
            using var session = Sample(out var id);
            using var grant = session.SharePage(1, id, NotesShareRights.All);
            await File.WriteAllTextAsync(destination, "keep");
            await Assert.ThrowsAnyAsync<IOException>(() => grant.SaveAsync(NotesFormat.Html, destination));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => grant.SaveAsync(NotesFormat.Html, destination, token: new(true)));
            await Assert.ThrowsAsync<ArgumentException>(() => grant.SaveAsync(NotesFormat.Pdf, destination));
            Assert.Equal("keep", await File.ReadAllTextAsync(destination));
            Assert.Single(root.EnumerateFiles());
        }
        finally { File.Delete(destination); root.Delete(); }
    }

    [Fact]
    public async Task InvalidImportsDoNotTouchTheCurrentNotebookOrUnpackAnything()
    {
        using var session = Sample(out var page);
        using var share = session.SharePage(1, page, NotesShareRights.All);
        var before = session.Snapshot;
        foreach (var name in new[] { "old.one", "old.onepkg", "other.docx", "fake.pdf", "bad.html", "empty.png", "wrong.zip" })
            await Reject(name, "plain text"u8.ToArray());
        await Reject("truncated.pdf", "%PDF-1.7\n1 0 obj"u8.ToArray());
        var package = await share.ExportAsync(NotesFormat.PagePackage);
        foreach (bool extra in new[] { true, false })
        {
            using var changed = new MemoryStream();
            changed.Write(package.Bytes);
            using (var zip = new ZipArchive(changed, ZipArchiveMode.Update, leaveOpen: true))
            {
                var entry = extra ? zip.CreateEntry("../unexpected.txt") :
                    zip.Entries.First(e => e.FullName.StartsWith("attachments/", StringComparison.Ordinal));
                using var stream = entry.Open();
                stream.WriteByte(1);
            }
            await Reject("bad.zip", changed.ToArray());
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await NotesSdk.ReviewImportAsync("early.zip", package.Bytes, new(true)));
        Assert.Same(before, session.Snapshot);

        async Task Reject(string name, byte[] bytes)
        {
            var failed = await NotesSdk.ReviewImportAsync(name, bytes);
            Assert.False(failed.Report.CanProceed);
            Assert.NotEmpty(failed.Report.Summary);
            Assert.Throws<InvalidOperationException>(() => session.ImportPage(1, before.Nodes[1].Id, failed));
        }
    }
}
