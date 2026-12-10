using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class SharedCapacityProof
{
    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp, HttpClient foreignHttp)
    {
        const string password = "capacity-fixture";
        var owner = new WorksDocumentClient(ownerHttp);
        var spaces = new WorksFileSpaceClient(ownerHttp);
        var expiration = DateTimeOffset.UtcNow.AddHours(1);
        var editorOptions = new RemoteLinkOptions(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expiration);
        var document = await TextAsync(owner, "Capacity planning.txt");
        var editorLink = await owner.CreateLinkAsync(document.Id, editorOptions with { Password = password });
        var commentLink = await owner.CreateLinkAsync(document.Id,
            new(RemoteLinkAudience.Organization, RemoteLinkAccess.Comment, expiration, CanDownload: true));
        var editorAddress = Address(editorLink);
        var commentAddress = Address(commentLink);
        var editorClient = new WorksSharedDocumentClient(ownerHttp);
        var reviewerClient = new WorksSharedDocumentClient(memberHttp);
        var waitingClient = new WorksSharedDocumentClient(memberHttp);
        var editor = await editorClient.OpenAsync(editorAddress, password);
        var viewer = await reviewerClient.OpenAsync(commentAddress);
        Check(editor.Document, RemoteLinkAccess.Edit, RemoteLinkAccess.Edit);
        Check(viewer.Document, RemoteLinkAccess.View, RemoteLinkAccess.Comment);
        Require(!viewer.Document.SupportsWordReconciliation && viewer.Document.CanDownload,
            "A downgraded reader retained reconciliation or lost granted download access.");
        await Denied("SHARE_PERMISSION_DENIED", () => viewer.ReadReviewAsync());
        await Denied("SHARE_PERMISSION_DENIED", () => viewer.DownloadEditingSnapshotAsync(0, Stream.Null));
        await Denied("SHARE_PERMISSION_DENIED", () => viewer.ApplyCommandsAsync(Write(0, 550)));
        await DeniedRetryAsync("SHARE_CAPACITY_FULL", () => waitingClient.OpenAsync(editorAddress, password));
        await Denied("SHARE_UNAVAILABLE", () => new WorksSharedDocumentClient(foreignHttp).OpenAsync(editorAddress, password));
        await Denied("SHARE_PASSWORD_REQUIRED", () => editorClient.OpenAsync(editorAddress, "incorrect"));
        Check((await editorClient.OpenAsync(editorAddress, password)).Document, RemoteLinkAccess.Edit, RemoteLinkAccess.Edit);
        Check((await reviewerClient.OpenAsync(commentAddress)).Document, RemoteLinkAccess.View, RemoteLinkAccess.Comment);

        var first = await editor.ApplyCommandsAsync(Write(0, 550));
        var second = await editor.ApplyCommandsAsync(Write(first.Revision, 560));
        var excess = Write(second.Revision, 570);
        await DeniedRetryAsync("SHARE_OPERATION_RATE", () => editor.ApplyCommandsAsync(excess));
        Require(second.Revision == 2 && (await editor.GetAsync()).Version.Sha256 == second.Sha256 &&
            (await viewer.GetAsync()).Version.Revision == second.Revision,
            "A rejected request changed the document or disrupted an admitted session.");
        using (var bytes = new MemoryStream())
        {
            await viewer.DownloadAsync(bytes);
            Require(bytes.Length == second.Bytes, "The admitted reader could not download its authorized current revision.");
        }
        await editor.ReleaseCapacityAsync();
        await editor.ReleaseCapacityAsync();
        await Denied("SHARE_SESSION_EXPIRED", () => editor.GetAsync());
        var reopened = await editorClient.OpenAsync(editorAddress, password);
        Check(reopened.Document, RemoteLinkAccess.Edit, RemoteLinkAccess.Edit);
        await Denied("SHARE_SESSION_EXPIRED", () => editor.GetAsync());
        await DeniedRetryAsync("SHARE_OPERATION_RATE", () => reopened.ApplyCommandsAsync(excess));
        await reopened.ReleaseCapacityAsync();

        var independent = await waitingClient.OpenAsync(editorAddress, password);
        var third = await independent.ApplyCommandsAsync(excess);
        Require(third.Revision == 3 && (await viewer.GetAsync()).Version.Revision == third.Revision,
            "One account's write quota interrupted a different admitted account or changed the previous result.");
        await independent.ReleaseCapacityAsync();

        var secondDocument = await TextAsync(owner, "Concurrent admission.txt");
        var secondAddress = Address(await owner.CreateLinkAsync(secondDocument.Id, editorOptions));
        var candidates = await Task.WhenAll(new WorksSharedDocumentClient(ownerHttp).OpenAsync(secondAddress),
            new WorksSharedDocumentClient(memberHttp).OpenAsync(secondAddress));
        Require(candidates.Count(session => session.Document.Access == RemoteLinkAccess.Edit) == 1 &&
            candidates.Count(session => session.Document.Access == RemoteLinkAccess.View) == 1,
            "Concurrent entry did not allocate exactly one writing seat and one read-only seat.");
        foreach (var session in candidates) await session.ReleaseCapacityAsync();

        var foreignOwner = new WorksDocumentClient(foreignHttp);
        var foreignDocument = await TextAsync(foreignOwner, "Independent tenant.txt");
        var foreignAddress = Address(await foreignOwner.CreateLinkAsync(foreignDocument.Id, editorOptions));
        var foreign = await new WorksSharedDocumentClient(foreignHttp).OpenAsync(foreignAddress);
        Check(foreign.Document, RemoteLinkAccess.Edit, RemoteLinkAccess.Edit);
        await foreign.ReleaseCapacityAsync();

        await using (var fixture = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [Worksheet.Create("Sheet")])))
        {
            using var data = new MemoryStream();
            await fixture.SaveCopyAsync(data, DocumentFormat.Works);
            data.Position = 0;
            var workbook = await owner.ImportAsync(data, "Independent kind.jwork", Guid.NewGuid());
            var workbookAddress = Address(await owner.CreateLinkAsync(workbook.Id, editorOptions));
            for (int i = 0; i < 3; i++)
            {
                var unconfigured = await new WorksSharedDocumentClient(ownerHttp).OpenAsync(workbookAddress);
                Require(unconfigured.Document is { Access: RemoteLinkAccess.Edit, Capacity: null },
                    "The text policy affected an unconfigured workbook.");
            }
        }

        await viewer.ReleaseCapacityAsync();
        var folder = (await ChangeAsync(spaces, new CreateRemoteFileFolder(null, null, "Admission subtree"))).AffectedId;
        await ChangeAsync(spaces, new MoveRemoteFile(document.Id, null, folder));
        var folderLink = await spaces.CreateFolderLinkAsync(folder, editorOptions);
        var directory = await new WorksSharedFolderClient(memberHttp).OpenAsync(WorksSharedFolderClient.GetLinkAddress(origin, folderLink));
        var folderEditor = await directory.OpenFileAsync(document.Id);
        Check(folderEditor.Document, RemoteLinkAccess.Edit, RemoteLinkAccess.Edit);
        var directoryOverflow = await waitingClient.OpenAsync(editorAddress, password);
        Check(directoryOverflow.Document, RemoteLinkAccess.View, RemoteLinkAccess.Edit);
        await ChangeAsync(spaces, new MoveRemoteFile(document.Id, null, null));
        var afterMove = await editorClient.OpenAsync(editorAddress, password);
        Check(afterMove.Document, RemoteLinkAccess.Edit, RemoteLinkAccess.Edit);
        await Denied("SHARE_UNAVAILABLE", () => folderEditor.GetAsync());
        await Denied("SHARE_UNAVAILABLE", () => directory.OpenFileAsync(document.Id));
        Require((await directoryOverflow.GetAsync()).Access == RemoteLinkAccess.View,
            "Freeing a different seat changed a viewer's existing grant.");
        await owner.RevokeLinkAsync(document.Id, commentLink.Link.Id);
        await owner.RevokeLinkAsync(document.Id, editorLink.Link.Id);
        await Denied("SHARE_UNAVAILABLE", () => afterMove.GetAsync());
        await Denied("SHARE_UNAVAILABLE", () => directoryOverflow.GetAsync());

        var idleLink = await owner.CreateLinkAsync(secondDocument.Id, editorOptions);
        var idleAddress = Address(idleLink);
        var idleClient = new WorksSharedDocumentClient(memberHttp);
        var idle = await idleClient.OpenAsync(idleAddress);
        Check(idle.Document, RemoteLinkAccess.Edit, RemoteLinkAccess.Edit);
        await Task.Delay(TimeSpan.FromSeconds(idle.Document.Capacity!.IdleSeconds + 1));
        await Denied("SHARE_SESSION_EXPIRED", () => idle.GetAsync());
        var fresh = await idleClient.OpenAsync(idleAddress);
        Check(fresh.Document, RemoteLinkAccess.Edit, RemoteLinkAccess.Edit);
        await fresh.ReleaseCapacityAsync();

        Console.WriteLine("WORKS_SHARED_CAPACITY_OK");
        Uri Address(RemoteCreatedLink created) => WorksSharedDocumentClient.GetLinkAddress(origin, created);
    }

    private static async Task<RemoteDocument> TextAsync(WorksDocumentClient client, string name)
    {
        using var data = new MemoryStream(Encoding.UTF8.GetBytes("Shared capacity proof."));
        return await client.ImportAsync(data, name, Guid.NewGuid());
    }

    private static RemoteApplyRequest Write(long revision, double width) =>
        new(revision, Guid.NewGuid(), [new SetPageSetup(new PageSetup(width, 760))]);

    private static void Check(RemoteSharedDocument document, RemoteLinkAccess actual, RemoteLinkAccess requested) =>
        Require(document.Access == actual && document.Capacity is { IdleSeconds: 10 } capacity && capacity.RequestedAccess == requested,
            "The configured shared-document grant did not advertise the expected actual and requested access.");

    private static async Task DeniedRetryAsync(string diagnostic, Func<Task> action)
    {
        try { await action(); }
        catch (WorksSdkException error) when (error.Diagnostic is { Retryable: true } && error.Diagnostic.Code == diagnostic) { return; }
        throw new InvalidOperationException("Expected retryable diagnostic " + diagnostic + ".");
    }

    private static async Task<RemoteFileSpaceResult> ChangeAsync(WorksFileSpaceClient client, RemoteFileSpaceChange change)
    {
        var snapshot = await client.GetAsync();
        return await client.ApplyAsync(new(snapshot.Revision, change));
    }
}
