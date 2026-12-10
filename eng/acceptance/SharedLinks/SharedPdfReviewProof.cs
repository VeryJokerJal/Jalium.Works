using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Pdf;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class SharedPdfReviewProof
{
    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, HttpClient anonymousHttp, string proofFolder)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        var files = new WorksFileSpaceClient(ownerHttp);
        var reviewer = new WorksSharedDocumentClient(memberHttp);
        var guest = new WorksSharedDocumentClient(anonymousHttp);
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        using var fixture = new MemoryStream(PageFixture());
        var document = await owner.ImportAsync(fixture, "Rotated review.pdf", Guid.NewGuid());
        Require(document.Kind == DocumentKind.Pdf, "The fixture did not import as a PDF.");
        await Denied("INVALID_ARGUMENT", () => owner.CreateLinkAsync(document.Id, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.Edit, expiry)));
        var viewLink = await owner.CreateLinkAsync(document.Id, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expiry));
        var view = await guest.OpenAsync(Address(viewLink));
        var link = await owner.CreateLinkAsync(document.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Comment, expiry));
        var review = await reviewer.OpenAsync(Address(link));
        var first = await review.ReadReviewAsync(1);
        var second = await review.ReadReviewAsync(2);
        Require(first.Target is { PdfPageNumber: 1 } && second.Target is { PdfPageNumber: 2, CanPost: true } &&
            second.Target.Id != first.Target.Id && second.TargetCount == 2 && second.Messages.IsEmpty,
            "The review leaked an invisible annotation or returned the wrong rotated page.");
        await Denied("SHARE_PERMISSION_DENIED", () => view.ReadReviewAsync());
        await Denied("SHARE_PERMISSION_DENIED", () => review.DownloadEditingSnapshotAsync(0, Stream.Null));
        await Denied("SHARE_PERMISSION_DENIED", () => review.DownloadAsync(Stream.Null));
        var highlight = new RemotePdfReviewBox(.20, .24, .56, .35);
        var post = new RemoteReviewPost(0, Guid.NewGuid(), second.Target!.Id, "校对这个区域")
        {
            PdfPlacement = new(2, RemotePdfReviewKind.Highlight, highlight)
        };
        await Denied("SHARE_PERMISSION_DENIED", () => view.PostReviewAsync(post));
        await Denied("REVISION_CONFLICT", () => review.PostReviewAsync(post with { TargetId = first.Target!.Id }));
        await Denied("INVALID_ARGUMENT", () => review.PostReviewAsync(post with
        {
            PdfPlacement = new(2, RemotePdfReviewKind.Highlight, highlight with { Right = 1.1 })
        }));
        var submitted = await Task.WhenAll(review.PostReviewAsync(post), review.PostReviewAsync(post));
        var accepted = submitted[0];
        Require(submitted[1].Sha256 == accepted.Sha256 && accepted.Revision == 1 &&
            accepted.Format == DocumentFormat.Pdf && accepted.ModelId == document.CurrentVersion.ModelId &&
            accepted.Name.EndsWith(".pdf", StringComparison.Ordinal), "A PDF retry did not keep the native format and revision identity.");
        await Denied("IDEMPOTENCY_CONFLICT", () => review.PostReviewAsync(post with { Body = "Different" }));
        await Denied("REVISION_CONFLICT", () => review.PostReviewAsync(post with { IdempotencyKey = Guid.NewGuid() }));
        var root = (await review.ReadReviewAsync(2)).Messages.Single();
        Require(root is { Body: "校对这个区域", CanReply: true, PdfMarkup.Kind: RemotePdfReviewKind.Highlight } &&
            root.Author.StartsWith("审阅者 ", StringComparison.Ordinal) && Close(root.PdfMarkup!.Bounds, highlight),
            "The rotated PDF lost the anchor, kind or authenticated author.");
        var reply = new RemoteReviewPost(1, Guid.NewGuid(), second.Target.Id, "已核对", ThreadId: root.ThreadId)
        { PdfPlacement = new(2) };
        await Denied("REVISION_CONFLICT", () => review.PostReviewAsync(reply with
        {
            TargetId = first.Target!.Id, PdfPlacement = new(1)
        }));
        Require((await review.PostReviewAsync(reply)).Revision == 2, "A native PDF reply did not commit.");
        var ink = new RemotePdfReviewBox(.12, .13, .22, .20);
        var drawing = new RemoteReviewPost(2, Guid.NewGuid(), second.Target.Id, "手绘标注")
        {
            PdfPlacement = new(2, RemotePdfReviewKind.Ink, ink)
            {
                Stroke = [new(.13, .16), new(.15, .17), new(.20, .14)]
            }
        };
        Require((await review.PostReviewAsync(drawing)).Revision == 3, "An ink annotation did not commit.");
        var folder = await Change(new CreateRemoteFileFolder(null, null, "PDF review scope"));
        await Change(new MoveRemoteFile(document.Id, null, folder));
        var folderLink = await files.CreateFolderLinkAsync(folder, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.Edit, expiry));
        var folderSession = await new WorksSharedFolderClient(anonymousHttp).OpenAsync(WorksSharedFolderClient.GetLinkAddress(origin, folderLink));
        var inFolder = await folderSession.OpenFileAsync(document.Id);
        Require(inFolder.Document.Access == RemoteLinkAccess.Comment, "The folder grant did not cap PDF at the annotation role.");
        var pageNote = new RemoteReviewPost(3, Guid.NewGuid(), second.Target.Id, "页级便笺")
        { PdfPlacement = new(2) { Stroke = default } };
        var current = await inFolder.PostReviewAsync(pageNote);
        Require(current.Revision == 4, "The folder reviewer could not append a page note.");
        var reviewed = (await review.ReadReviewAsync(2)).Messages;
        Require(reviewed.Length == 4 && reviewed[1].IsReply && reviewed[1].ThreadId == root.ThreadId &&
            reviewed[3].Author.StartsWith("访客 ", StringComparison.Ordinal), "PDF reply threading or guest identity was lost.");
        using (var saved = new MemoryStream())
        {
            await owner.DownloadAsync(document.Id, saved);
            saved.Position = 0;
            await using var file = await PdfSdk.OpenAsync(saved, new("review.pdf"));
            var native = await PdfSdk.ReadAnnotationsAsync(file, 2);
            var original = native.Annotations.Single(item => !item.IsVisible);
            var written = native.Annotations.Single(item => item.Kind == PdfAnnotationKind.Highlight);
            Require(original.Contents == "Hidden fixture" && Close(new(written.Bounds.Left, written.Bounds.Top, written.Bounds.Right, written.Bounds.Bottom), highlight) &&
                native.Annotations.Any(item => item.ReplyTo == written.Address && item.Contents == "已核对"),
                "The downloaded PDF did not retain native annotation types, coordinates and reply objects.");
            Require((await PdfSdk.ReadAnnotationsAsync(file, 1)).Annotations.IsEmpty, "The source's independent page was modified.");
        }
        using var firstDownload = new MemoryStream();
        try { await view.DownloadPreviewAsync(4, firstDownload); }
        catch (WorksSdkException error) when (error.Diagnostic.Code == "ARTIFACT_NOT_READY")
        {
            Require(firstDownload.Length == 0, "A pending preview sent partial PDF data.");
        }
        var preparations = await Task.WhenAll(Enumerable.Range(0, 8).Select(index =>
            index % 2 == 0 ? view.PreparePreviewAsync() : (index % 4 == 1 ? review : inFolder).PreparePreviewAsync()));
        Require(preparations.All(prepared => prepared.Revision == 4 && prepared.Error is null &&
            prepared.State is WorksJobState.Queued or WorksJobState.Running or WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings),
            "Concurrent preview preparation lost its revision or failed to join a job.");
        var renditions = await Task.WhenAll(PreviewAsync(view, 4), PreviewAsync(review, 4), PreviewAsync(inFolder, 4));
        string viewHash = Digest(renditions[0]);
        string reviewHash = Digest(renditions[1]);
        Require(viewHash != reviewHash && viewHash != current.Sha256 && reviewHash != current.Sha256 &&
            reviewHash == Digest(renditions[2]) && (firstDownload.Length == 0 || Digest(firstDownload.ToArray()) == viewHash),
            "Preview modes returned the raw PDF or disagreed for the same review permissions.");
        await CheckRenditionAsync(renditions[0], reviewMarks: false);
        await CheckRenditionAsync(renditions[1], reviewMarks: true);
        await Denied("REVISION_CONFLICT", () => view.DownloadPreviewAsync(3, Stream.Null));
        await Change(new MoveRemoteFile(document.Id, null, null));
        await Denied("SHARE_UNAVAILABLE", () => inFolder.ReadReviewAsync(2));
        await Denied("SHARE_UNAVAILABLE", () => inFolder.DownloadPreviewAsync(4, Stream.Null));
        await owner.RevokeLinkAsync(document.Id, link.Link.Id);
        await Denied("SHARE_UNAVAILABLE", () => review.PostReviewAsync(post));
        await Denied("SHARE_UNAVAILABLE", () => review.PreparePreviewAsync());
        await Denied("SHARE_UNAVAILABLE", () => review.DownloadPreviewAsync(4, Stream.Null));

        var reduced = await reviewer.OpenAsync(Address(await owner.CreateLinkAsync(document.Id,
            new(RemoteLinkAudience.Organization, RemoteLinkAccess.View, expiry))));
        Require(Digest(await PreviewAsync(reduced, 4)) == viewHash,
            "A replacement view-only grant inherited the prior review-marked rendition.");
        var replacementReview = await owner.CreateLinkAsync(document.Id,
            new(RemoteLinkAudience.Organization, RemoteLinkAccess.Comment, expiry));
        var protectedDigest = await VerifyProtectedAsync(owner, guest, expiry, Address);
        await File.WriteAllLinesAsync(Path.Combine(proofFolder, "restart-pdf-preview.txt"),
        [
            document.Id.ToString("D"), document.CurrentVersion.Sha256, current.Sha256,
            Address(viewLink).AbsoluteUri, Address(replacementReview).AbsoluteUri, Address(link).AbsoluteUri,
            viewHash, reviewHash, protectedDigest
        ]);
        Console.WriteLine("Verified queued page-only and marked PDF previews, native annotations, access reduction, and revocation.");

        Uri Address(RemoteCreatedLink created) => WorksSharedDocumentClient.GetLinkAddress(origin, created);
        async Task<Guid> Change(RemoteFileSpaceChange change) =>
            (await files.ApplyAsync(new((await files.GetAsync()).Revision, change))).AffectedId;
    }

    internal static async Task VerifyRestartAsync(HttpClient ownerHttp, HttpClient memberHttp, HttpClient anonymousHttp, string proofFolder)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        var links = new WorksSharedDocumentClient(memberHttp);
        var saved = await File.ReadAllLinesAsync(Path.Combine(proofFolder, "restart-pdf-preview.txt"));
        if (saved is not [var id, var originalHash, _, var viewLink, var reviewLink, var revokedLink, var viewHash, var reviewHash, _])
            throw new InvalidDataException("The PDF preview verification checkpoint was incomplete.");
        var view = await new WorksSharedDocumentClient(anonymousHttp).OpenAsync(new Uri(viewLink));
        var review = await links.OpenAsync(new Uri(reviewLink));
        await Denied("SHARE_UNAVAILABLE", () => links.OpenAsync(new Uri(revokedLink)));
        var preparations = await Task.WhenAll(view.PreparePreviewAsync(), review.PreparePreviewAsync());
        Require(preparations.All(result => result.Revision == 4 &&
            result.State is WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings),
            "Restart did not restore the completed PDF preview jobs.");
        var renditions = await Task.WhenAll(PreviewAsync(view, 4), PreviewAsync(review, 4));
        Require(Digest(renditions[0]) == viewHash && Digest(renditions[1]) == reviewHash,
            "The restarted service did not return the original sanitized PDF artifacts.");
        await CheckRenditionAsync(renditions[0], reviewMarks: false);
        await CheckRenditionAsync(renditions[1], reviewMarks: true);
        var restored = await owner.RestoreAsync(Guid.Parse(id), new(4, 0, Guid.NewGuid()));
        Require(restored.Sha256 == originalHash, "Version history lost the untouched original PDF.");
        await Denied("REVISION_CONFLICT", () => view.DownloadPreviewAsync(4, Stream.Null));
        await Denied("REVISION_CONFLICT", () => review.DownloadPreviewAsync(4, Stream.Null));
        Console.WriteLine("Verified both sanitized PDF artifacts and their revision and permission checks after restart.");
    }

    private static async Task<string> VerifyProtectedAsync(WorksDocumentClient owner, WorksSharedDocumentClient guest,
        DateTimeOffset expiry, Func<RemoteCreatedLink, Uri> address)
    {
        await using var source = PdfSdk.FromDocument(new PdfDocument(Guid.NewGuid(), ImmutableArray.Create(PageFixture())));
        var protectedPdf = await PdfSdk.ProtectCopyAsync(source, "preview-view".AsMemory(), "preview-owner".AsMemory(),
            new(PdfEncryptionAlgorithm.Aes128));
        using var fixture = new MemoryStream(protectedPdf.Bytes.ToArray(), writable: false);
        var document = await owner.ImportAsync(fixture, "Locked shared preview.pdf", Guid.NewGuid());
        var link = await owner.CreateLinkAsync(document.Id, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expiry));
        var view = await guest.OpenAsync(address(link));
        var status = await WaitForPreviewAsync(view, 0);
        Require(status is { State: WorksJobState.Failed, Error.Code: "SHARE_PREVIEW_UNSUPPORTED" },
            "A protected PDF did not reach the explicit unsupported-preview state.");
        await Denied("SHARE_PREVIEW_UNSUPPORTED", () => view.DownloadPreviewAsync(0, Stream.Null));
        return document.CurrentVersion.Sha256;
    }

    private static async Task CheckRenditionAsync(byte[] rendition, bool reviewMarks)
    {
        using var bytes = new MemoryStream(rendition, writable: false);
        await using var preview = await PdfSdk.OpenAsync(bytes, new("sanitized-preview.pdf"));
        Require(await PdfPageComposer.GetPageCountAsync(PdfSdk.GetDocument(preview)) == 2,
            "The queued preview did not retain both source pages.");
        Require((await PdfSdk.ReadAnnotationsAsync(preview, 1)).Annotations.IsEmpty,
            "The unrelated page acquired annotations.");
        var shown = (await PdfSdk.ReadAnnotationsAsync(preview, 2)).Annotations;
        if (reviewMarks)
            Require(shown.Length == 3 && shown.All(mark => mark.Contents.Length == 0 && mark.Author.Length == 0) &&
                shown.Any(mark => mark.Kind == PdfAnnotationKind.Highlight) && shown.Any(mark => mark.Kind == PdfAnnotationKind.Ink),
                "The review preview did not redraw only the visible, anonymized markups.");
        else
            Require(shown.IsEmpty, "The page-only preview exposed review marks.");
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool Close(RemotePdfReviewBox a, RemotePdfReviewBox b) =>
        Math.Abs(a.Left - b.Left) < .0001 && Math.Abs(a.Top - b.Top) < .0001 &&
        Math.Abs(a.Right - b.Right) < .0001 && Math.Abs(a.Bottom - b.Bottom) < .0001;

    internal static byte[] PageFixture()
    {
        using var stream = new MemoryStream();
        var offsets = new List<long> { 0 };
        Write("%PDF-1.7\n");
        Object("<< /Type /Catalog /Pages 2 0 R >>");
        Object("<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] >>");
        Object("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 320 410] /Resources << >> /Contents 5 0 R >>");
        Object("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 320 410] /CropBox [31 23 293 388] /Rotate 90 /Resources << >> /Contents 5 0 R /Annots [6 0 R] >>");
        const string paint = ".14 .25 .38 rg 61 90 160 2 re f 61 136 160 3 re f 61 177 140 2 re f\n";
        Object($"<< /Length {paint.Length} >>\nstream\n{paint}endstream");
        Object("<< /Type /Annot /Subtype /Text /Rect [84 100 98 115] /F 34 /Contents (Hidden fixture) /T (Restricted) >>");
        long xref = stream.Position;
        Write($"xref\n0 {offsets.Count}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) Write(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return stream.ToArray();

        void Object(string value)
        {
            offsets.Add(stream.Position);
            Write($"{offsets.Count - 1} 0 obj\n{value}\nendobj\n");
        }
        void Write(string value) => stream.Write(Encoding.ASCII.GetBytes(value));
    }
}
