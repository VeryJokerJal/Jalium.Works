using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;
using static LinkProof;

var origin = new Uri(args[0]);
if (!origin.IsLoopback) throw new InvalidOperationException("The acceptance service must be on loopback.");
if (args.Contains("--require-native") && RuntimeFeature.IsDynamicCodeSupported)
    throw new InvalidOperationException("Expected a Native AOT SDK consumer.");
string folder = Path.GetFullPath(args[1]);
string durable = Path.Combine(folder, "restart-link.txt");
using var ownerHttp = Client("OWNER");
using var memberHttp = Client("MEMBER");
using var foreignHttp = Client("FOREIGN");
using var anonymousHttp = Client(null);
var owner = new WorksDocumentClient(ownerHttp);
var member = new WorksSharedDocumentClient(memberHttp);
var foreign = new WorksSharedDocumentClient(foreignHttp);
var anonymous = new WorksSharedDocumentClient(anonymousHttp);

if (args.Contains("--capacity"))
{
    await SharedCapacityProof.VerifyAsync(origin, ownerHttp, memberHttp, foreignHttp);
    return;
}

if (args.Contains("--version-history"))
{
    await VersionHistoryProof.VerifyAsync(ownerHttp, memberHttp, foreignHttp, folder);
    return;
}
if (args.Contains("--version-history-restart"))
{
    await VersionHistoryProof.VerifyRestartAsync(ownerHttp, folder);
    return;
}
if (args.Contains("--delegation"))
{
    await LinkDelegationProof.VerifyAsync(origin, ownerHttp, memberHttp, foreignHttp, anonymousHttp, folder);
    return;
}
if (args.Contains("--delegation-restart"))
{
    await LinkDelegationProof.VerifyRestartAsync(ownerHttp, memberHttp, folder);
    return;
}
if (args.Contains("--draft"))
{
    await SharedDraftProof.VerifyAsync(origin, ownerHttp, memberHttp, folder);
    return;
}
if (args.Contains("--synchronization"))
{
    await SharedSynchronizationProof.VerifyAsync(origin, ownerHttp, memberHttp, folder);
    return;
}
if (args.Contains("--offline-files"))
{
    await OfflineFileSpaceProof.VerifyAsync(origin, ownerHttp, memberHttp, anonymousHttp, folder);
    return;
}
if (args.Contains("--offline-edit-pin"))
{
    await OfflineEditingProof.PinAsync(ownerHttp, memberHttp, folder);
    return;
}
if (args.Contains("--offline-edit-change"))
{
    await OfflineEditingProof.ChangeOfflineAsync(folder);
    return;
}
if (args.Contains("--offline-edit-sync"))
{
    await OfflineEditingProof.SynchronizeAsync(ownerHttp, memberHttp, folder);
    return;
}
if (args.Contains("--upload-pause"))
{
    await ResumableUploadProof.PauseAsync(ownerHttp, folder);
    return;
}
if (args.Contains("--upload-crash-tail"))
{
    await ResumableUploadProof.AddCrashTailAsync(folder);
    return;
}
if (args.Contains("--upload-resume"))
{
    await ResumableUploadProof.ResumeAsync(ownerHttp, memberHttp, foreignHttp, anonymousHttp, folder);
    return;
}
if (args.Contains("--presentation-merge"))
{
    await SharedPresentationMergeProof.VerifyAsync(origin, ownerHttp, memberHttp, folder);
    return;
}
if (args.Contains("--workbook-merge"))
{
    await SharedWorkbookMergeProof.VerifyAsync(origin, ownerHttp, memberHttp, folder);
    return;
}
if (args.Contains("--word-merge"))
{
    await SharedWordMergeProof.VerifyAsync(origin, ownerHttp, memberHttp, folder);
    return;
}
if (args.Contains("--presence"))
{
    await DocumentPresenceProof.VerifyAsync(origin, ownerHttp, memberHttp, foreignHttp, anonymousHttp);
    return;
}
if (args.Contains("--pdf-review"))
{
    await SharedPdfReviewProof.VerifyAsync(origin, ownerHttp, memberHttp, anonymousHttp, folder);
    return;
}
if (args.Contains("--pdf-preview-restart"))
{
    await SharedPdfReviewProof.VerifyRestartAsync(ownerHttp, memberHttp, anonymousHttp, folder);
    return;
}
if (args.Contains("--review"))
{
    await SharedReviewProof.VerifyAsync(origin, ownerHttp, memberHttp, anonymousHttp);
    return;
}
if (args.Contains("--inbox"))
{
    await InboxProof.VerifyAsync(origin, ownerHttp, memberHttp, foreignHttp, anonymousHttp, folder);
    await ReviewTasksProof.VerifyAsync(origin, ownerHttp, memberHttp, foreignHttp, anonymousHttp, folder);
    return;
}
if (args.Contains("--inbox-restart"))
{
    await InboxProof.VerifyRestartAsync(memberHttp, folder);
    await ReviewTasksProof.VerifyRestartAsync(memberHttp, folder);
    return;
}
if (args.Contains("--approval"))
{
    using var approverHttp = Client("APPROVER");
    await ApprovalProof.VerifyAsync(ownerHttp, memberHttp, approverHttp, foreignHttp, anonymousHttp, folder);
    return;
}
if (args.Contains("--approval-restart"))
{
    await ApprovalProof.VerifyRestartAsync(ownerHttp, memberHttp, folder);
    return;
}
if (args.Contains("--sync-conflict-inbox"))
{
    using var linkOnly = Client("APPROVER");
    await SyncConflictInboxProof.VerifyAsync(origin, ownerHttp, memberHttp, linkOnly, foreignHttp, anonymousHttp, folder);
    return;
}
if (args.Contains("--sync-conflict-inbox-restart"))
{
    await SyncConflictInboxProof.VerifyRestartAsync(memberHttp, folder);
    return;
}
if (args.Contains("--folders"))
{
    await FolderLinkProof.VerifyAsync(origin, ownerHttp, memberHttp, foreignHttp, anonymousHttp, folder);
    return;
}
if (args.Contains("--folder-restart"))
{
    await FolderLinkProof.VerifyRestartAsync(anonymousHttp, folder);
    return;
}

if (args.Contains("--restart"))
{
    var reopened = await member.OpenAsync(new Uri(await File.ReadAllTextAsync(durable)));
    var status = await reopened.GetAsync();
    Require(status.Version.Revision == 2 && status.Access == RemoteLinkAccess.View, "The stored link or its revision changed on restart.");
    using var exported = new MemoryStream();
    await reopened.DownloadAsync(exported);
    Require(exported.Length == status.Version.Bytes, "The restored link did not open the expected artifact.");
    Console.WriteLine("Verified the persisted shared link after a service restart.");
    return;
}

using var fixture = new MemoryStream(Encoding.UTF8.GetBytes("Quarterly planning fixture\nA second line for the preview."));
var imported = await owner.ImportAsync(fixture, "Planning.txt", Guid.NewGuid());
Guid memberId = Guid.Parse(Environment.GetEnvironmentVariable("WORKS_LINK_MEMBER_ID") ?? throw new InvalidOperationException("Missing member ID."));
var expires = DateTimeOffset.UtcNow.AddHours(1);
var selectedPerson = await owner.CreateLinkAsync(imported.Id,
    new(RemoteLinkAudience.Person, RemoteLinkAccess.View, expires, SubjectId: memberId));
var personAddress = Address(selectedPerson);
await Denied("SHARE_UNAVAILABLE", () => anonymous.OpenAsync(personAddress));
await Denied("SHARE_UNAVAILABLE", () => foreign.OpenAsync(personAddress));
var personal = await member.OpenAsync(personAddress);
Require((await personal.GetAsync()).DocumentId == imported.Id, "The designated account could not open its link.");
await Denied("SHARE_PERMISSION_DENIED", () => personal.DownloadAsync(Stream.Null));
await Denied("SHARE_PERMISSION_DENIED", () => personal.DownloadEditingSnapshotAsync(0, Stream.Null));

var organization = await owner.CreateLinkAsync(imported.Id,
    new(RemoteLinkAudience.Organization, RemoteLinkAccess.View, expires, CanDownload: true));
await Denied("SHARE_UNAVAILABLE", () => foreign.OpenAsync(Address(organization)));
var tenantView = await member.OpenAsync(Address(organization));
using (var original = new MemoryStream())
{
    await tenantView.DownloadAsync(original);
    Require(original.ToArray().AsSpan().SequenceEqual(fixture.ToArray()), "Authorized original download changed bytes.");
}

const string password = "本地共享验收-Password";
var protectedLink = await owner.CreateLinkAsync(imported.Id,
    new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expires, Password: password));
await Denied("SHARE_PASSWORD_REQUIRED", () => anonymous.OpenAsync(Address(protectedLink), "incorrect"));
var publicView = await anonymous.OpenAsync(Address(protectedLink), password);
var preview = await PreviewAsync(publicView);
Require(preview.AsSpan().StartsWith("%PDF-"u8), "The Office preview is not a PDF artifact.");
await Denied("SHARE_PERMISSION_DENIED", () => publicView.DownloadAsync(Stream.Null));

using var previewInput = new MemoryStream(preview, writable: false);
var pdf = await owner.ImportAsync(previewInput, "Planning.pdf", Guid.NewGuid());
var pdfLink = await owner.CreateLinkAsync(pdf.Id,
    new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expires));
var pdfView = await anonymous.OpenAsync(Address(pdfLink));
await Denied("SHARE_PERMISSION_DENIED", () => pdfView.DownloadAsync(Stream.Null));
var pageOnly = await PreviewAsync(pdfView);
Require(!pageOnly.AsSpan().SequenceEqual(preview), "A PDF preview returned the original bytes.");
using var rendered = new MemoryStream(pageOnly, writable: false);
await using var reviewedPdf = await WorksSdk.OpenAsync(rendered, new("preview.pdf"));
Require(await PdfPageComposer.GetPageCountAsync((PdfDocument)reviewedPdf.GetSnapshot().Document) == 1,
    "The PDF preview did not preserve the visible page count.");

var editableLink = await owner.CreateLinkAsync(imported.Id,
    new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expires));
var editing = await member.OpenAsync(Address(editableLink));
using var editingInput = new MemoryStream();
await editing.DownloadEditingSnapshotAsync(0, editingInput);
editingInput.Position = 0;
await using var buffer = await WorksSdk.OpenAsync(editingInput, new("editing.jwork"));
var text = (TextDocument)buffer.GetSnapshot().Document;
var paragraph = text.Paragraphs[0];
var edit = new ReplaceTextRanges([new(paragraph.Id, 0, "Quarterly", "Annual")], "Fixture editor", DateTimeOffset.UtcNow);
buffer.ApplyCommands(new(buffer.DocumentId, buffer.GetSnapshot().Revision, Guid.NewGuid(), "Fixture editor", [edit], "Proof"));
using var snapshot = new MemoryStream();
await buffer.SaveCopyAsync(snapshot, DocumentFormat.Works);
byte[] changed = snapshot.ToArray();
Guid submitKey = Guid.NewGuid();
using var content = new MemoryStream(changed, writable: false);
var accepted = await editing.SubmitEditingSnapshotAsync(content, 0, submitKey);
Require(accepted.Revision == 1 && accepted.ModelId == imported.CurrentVersion.ModelId, "The shared edit lost the document identity.");
using var retry = new MemoryStream(changed, writable: false);
Require((await editing.SubmitEditingSnapshotAsync(retry, 0, submitKey)).Sha256 == accepted.Sha256,
    "Replaying the same shared upload did not return the committed version.");
using var stale = new MemoryStream(changed, writable: false);
await Denied("REVISION_CONFLICT", () => editing.SubmitEditingSnapshotAsync(stale, 0, Guid.NewGuid()));
await Denied("REVISION_CONFLICT", () => editing.DownloadEditingSnapshotAsync(0, Stream.Null));

var commentLink = await owner.CreateLinkAsync(imported.Id,
    new(RemoteLinkAudience.Person, RemoteLinkAccess.Comment, expires, SubjectId: memberId));
var comment = await member.OpenAsync(Address(commentLink));
await Denied("SHARE_PERMISSION_DENIED", () => comment.ApplyCommandsAsync(new(1, Guid.NewGuid(), [edit])));
var review = new AddTextComment(Guid.NewGuid(), paragraph.Id, 0, 6,
    new(Guid.NewGuid(), "Fixture reviewer", "Review the plan."));
Require((await comment.ApplyCommandsAsync(new(1, Guid.NewGuid(), [review]))).Revision == 2,
    "The comment-only link could not append a comment.");

var sheet = Worksheet.Create("Planning");
await using var workbook = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
using var workbookBytes = new MemoryStream();
await workbook.SaveCopyAsync(workbookBytes, DocumentFormat.Works);
workbookBytes.Position = 0;
var book = await owner.ImportAsync(workbookBytes, "Planning.jwork", Guid.NewGuid());
var sheetLink = await owner.CreateLinkAsync(book.Id, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Comment, expires));
var sheetReview = await member.OpenAsync(Address(sheetLink));
var reviewer = new WorksheetCommentPerson(Guid.NewGuid(), "Fixture reviewer");
var address = new CellAddress(0, 0);
var thread = new WorksheetCommentThread(new(Guid.NewGuid(), reviewer.Id, "Review this cell."));
var post = new SetWorksheetCommentThread(sheet.Id, address, thread, [reviewer]);
Require((await sheetReview.ApplyCommandsAsync(new(0, Guid.NewGuid(), [post]))).Revision == 1,
    "The workbook comment link could not create a thread.");
var reply = new WorksheetCommentMessage(Guid.NewGuid(), reviewer.Id, "Reviewed.", ParentId: thread.Id);
var withReply = thread with { Replies = [reply] };
var append = post with { Thread = withReply, NewPeople = [] };
Require((await sheetReview.ApplyCommandsAsync(new(1, Guid.NewGuid(), [append]))).Revision == 2,
    "The workbook comment link could not append a reply.");
var rewritten = withReply with { Replies = [reply with { Text = "Rewritten." }, reply with { Id = Guid.NewGuid() }] };
await Denied("SHARE_PERMISSION_DENIED", () =>
    sheetReview.ApplyCommandsAsync(new(2, Guid.NewGuid(), [append with { Thread = rewritten }])));
await Denied("SHARE_PERMISSION_DENIED", () =>
    sheetReview.ApplyCommandsAsync(new(2, Guid.NewGuid(), [append with { Thread = null }])));
Require((await owner.GetAsync(book.Id)).CurrentVersion.Revision == 2, "A denied comment rewrite changed the workbook.");

var expiresSoon = await owner.CreateLinkAsync(imported.Id,
    new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, DateTimeOffset.UtcNow.AddSeconds(6)));
var shortGrant = await anonymous.OpenAsync(Address(expiresSoon));
await Task.Delay(TimeSpan.FromSeconds(7));
await Denied("SHARE_UNAVAILABLE", () => anonymous.OpenAsync(Address(expiresSoon)));
await Denied("SHARE_SESSION_EXPIRED", () => shortGrant.GetAsync());

await owner.RevokeLinkAsync(imported.Id, protectedLink.Link.Id);
await Denied("SHARE_UNAVAILABLE", () => publicView.GetAsync());
await Denied("SHARE_UNAVAILABLE", () => publicView.DownloadPreviewAsync(0, Stream.Null));
await Denied("SHARE_UNAVAILABLE", () => anonymous.OpenAsync(Address(protectedLink), password));
await owner.RevokeLinkAsync(imported.Id, editableLink.Link.Id);
using var after = new MemoryStream(changed, writable: false);
await Denied("SHARE_UNAVAILABLE", () => editing.SubmitEditingSnapshotAsync(after, 0, submitKey));
Require((await owner.GetAsync(imported.Id)).CurrentVersion.Revision == 2, "A denied shared operation changed the version history.");
Require((await owner.ListLinksAsync(imported.Id)).Links.All(link => link.Id != editableLink.Link.Id), "A revoked link was returned to its owner.");

var landing = await anonymousHttp.GetStringAsync("share/");
var script = await anonymousHttp.GetStringAsync("share/client.js");
Require(landing.Contains("打开共享文件") && script.Contains("history.replaceState"), "The share landing page or fragment handling is missing.");
await File.WriteAllTextAsync(durable, Address(organization).AbsoluteUri);
Console.WriteLine("Verified audience, password, expiry, permissions, page previews, edited revisions, append-only comments, retry and revocation.");

Uri Address(RemoteCreatedLink link) => WorksSharedDocumentClient.GetLinkAddress(origin, link);

HttpClient Client(string? role)
{
    var client = new HttpClient(new CacheVerificationHandler()) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(30) };
    if (role is not null)
    {
        string token = Environment.GetEnvironmentVariable("WORKS_LINK_" + role + "_TOKEN") ?? throw new InvalidOperationException("Missing fixture token.");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }
    return client;
}

internal static class LinkProof
{
    internal static async Task<byte[]> PreviewAsync(WorksSharedDocumentSession session, long? expectedRevision = null)
    {
        var result = await WaitForPreviewAsync(session, expectedRevision);
        if (result.State is not (WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings))
            throw new InvalidOperationException($"Preview job failed: {result.Error?.Code}.");
        using var bytes = new MemoryStream();
        await session.DownloadPreviewAsync(result.Revision, bytes);
        return bytes.ToArray();
    }

    internal static async Task<RemoteSharedPreview> WaitForPreviewAsync(WorksSharedDocumentSession session, long? expectedRevision)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            var result = await session.PreparePreviewAsync();
            if (expectedRevision.HasValue)
                Require(result.Revision == expectedRevision.Value, "The preview changed its source revision while queued.");
            if (result.State is WorksJobState.Succeeded or WorksJobState.SucceededWithWarnings or WorksJobState.Failed or WorksJobState.Cancelled)
                return result;
            await Task.Delay(350);
        }
        throw new TimeoutException("The preview did not finish.");
    }

    internal static async Task Denied(string code, Func<Task> action)
    {
        try { await action(); }
        catch (WorksSdkException error) when (error.Diagnostic.Code == code) { return; }
        throw new InvalidOperationException("Expected denial " + code + ".");
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}

file sealed class CacheVerificationHandler : DelegatingHandler
{
    internal CacheVerificationHandler() : base(new HttpClientHandler { AllowAutoRedirect = false }) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (request.RequestUri?.AbsolutePath.StartsWith("/v1/", StringComparison.Ordinal) == true &&
            response.Headers.CacheControl?.NoStore != true)
        {
            response.Dispose();
            throw new InvalidOperationException("A shared representation omitted no-store.");
        }
        return response;
    }
}
