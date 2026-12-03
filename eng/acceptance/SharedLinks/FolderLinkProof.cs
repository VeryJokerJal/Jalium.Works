using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class FolderLinkProof
{
    internal const string Password = "本地目录验收-Password";
    private const string DurableAddress = "restart-folder-link.txt";

    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp,
        HttpClient foreignHttp, HttpClient anonymousHttp, string proofDirectory)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        var ownerFiles = new WorksFileSpaceClient(ownerHttp);
        var memberFiles = new WorksFileSpaceClient(memberHttp);
        var foreignFiles = new WorksFileSpaceClient(foreignHttp);
        var memberFolders = new WorksSharedFolderClient(memberHttp);
        var foreignFolders = new WorksSharedFolderClient(foreignHttp);
        var publicFolders = new WorksSharedFolderClient(anonymousHttp);
        var ownerFolders = new WorksSharedFolderClient(ownerHttp);
        var member = new WorksDocumentClient(memberHttp);
        Guid memberId = (await memberFiles.GetAsync()).SubjectId;
        var expiry = DateTimeOffset.UtcNow.AddHours(1);

        if (Guid.TryParse(Environment.GetEnvironmentVariable("WORKS_LINK_LEGACY_FOLDER"), out var legacy))
        {
            var existing = (await ownerFiles.GetAsync()).Folders.Single(folder => folder.Id == legacy);
            Require(existing.Name == "Existing directory" && (await ownerFiles.ListFolderLinksAsync(legacy)).Links.IsEmpty,
                "A workspace from before link storage lost its directory metadata.");
            var upgrade = await ownerFiles.CreateFolderLinkAsync(legacy, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expiry));
            await ownerFiles.RevokeFolderLinkAsync(legacy, upgrade.Link.Id);
            Console.WriteLine("Verified link operations on a directory from before link storage.");
        }

        var team = (await ChangeAsync(ownerFiles, new CreateFileTeam("Fixture Design Team"))).AffectedId;
        await ChangeAsync(ownerFiles, new SetFileTeamMember(team, memberId, true));
        var root = (await ChangeAsync(ownerFiles, new CreateRemoteFileFolder(team, null, "Planning"))).AffectedId;
        var child = (await ChangeAsync(ownerFiles, new CreateRemoteFileFolder(team, root, "Research"))).AffectedId;
        var unrelated = (await ChangeAsync(ownerFiles, new CreateRemoteFileFolder(team, null, "Other"))).AffectedId;
        var topFile = await ImportTextAsync(owner, "Shared plan.txt");
        var nestedFile = await ImportTextAsync(owner, "Shared research.txt");
        var outsideFile = await ImportTextAsync(owner, "Unrelated plan.txt");
        var memberFile = await ImportTextAsync(member, "Member work.txt");
        var foreignFile = await ImportTextAsync(new WorksDocumentClient(foreignHttp), "Other tenant.txt");
        await ChangeAsync(ownerFiles, new MoveRemoteFile(topFile.Id, team, root));
        await ChangeAsync(ownerFiles, new MoveRemoteFile(nestedFile.Id, team, child));
        await ChangeAsync(ownerFiles, new MoveRemoteFile(outsideFile.Id, team, unrelated));
        await ChangeAsync(memberFiles, new MoveRemoteFile(memberFile.Id, team, child));
        Require((await memberFiles.GetAsync()).Files.Any(file => file.DocumentId == memberFile.Id && file.FolderId == child),
            "The independent team-owned fixture was not placed in the shared subtree.");

        var personalOptions = new RemoteLinkOptions(RemoteLinkAudience.Person, RemoteLinkAccess.View, expiry,
            CanDownload: true, SubjectId: memberId, Password: Password);
        await Denied("PERMISSION_DENIED", () => memberFiles.CreateFolderLinkAsync(root, personalOptions));
        await Denied("FILE_SPACE_NOT_FOUND", () => foreignFiles.ListFolderLinksAsync(root));
        long baseline = (await ownerFiles.GetAsync()).Revision;
        var personal = await ownerFiles.CreateFolderLinkAsync(root, personalOptions);
        await Denied("FILE_SPACE_REVISION_CONFLICT", () => ownerFiles.ApplyAsync(new(baseline, new RenameRemoteFileFolder(root, "Stale rename"))));
        var personalAddress = Address(personal);
        Require(WorksSharedFolderClient.TryGetServiceAddress(personalAddress, out var service) && service == origin &&
            !WorksSharedDocumentClient.TryGetServiceAddress(personalAddress, out _), "The folder URI did not preserve its scope.");
        await Denied("SHARE_UNAVAILABLE", () => publicFolders.OpenAsync(personalAddress, Password));
        await Denied("SHARE_UNAVAILABLE", () => foreignFolders.OpenAsync(personalAddress, Password));
        await Denied("SHARE_UNAVAILABLE", () => ownerFolders.OpenAsync(personalAddress, Password));
        await Denied("SHARE_PASSWORD_REQUIRED", () => memberFolders.OpenAsync(personalAddress, "incorrect"));
        var viewer = await memberFolders.OpenAsync(personalAddress, Password);
        var listing = await viewer.GetAsync();
        Require(listing.Folder.FolderId == root && listing.Subfolders is [{ Id: var subfolder, ParentId: var parent }] &&
            subfolder == child && parent == root && listing.Files.Select(file => file.DocumentId).ToHashSet().SetEquals([topFile.Id, nestedFile.Id]),
            "The folder listing did not restrict the tree and its files to the owner's sharing scope.");
        await Denied("SHARE_UNAVAILABLE", () => viewer.OpenFileAsync(outsideFile.Id));
        await Denied("SHARE_UNAVAILABLE", () => viewer.OpenFileAsync(memberFile.Id));
        await Denied("SHARE_UNAVAILABLE", () => viewer.OpenFileAsync(foreignFile.Id));
        var readFile = await viewer.OpenFileAsync(nestedFile.Id);
        using (var downloaded = new MemoryStream())
        {
            await readFile.DownloadAsync(downloaded);
            Require(Encoding.UTF8.GetString(downloaded.ToArray()) == "Folder sharing fixture.",
                "The derived folder ticket did not grant the authorized download.");
        }
        await Denied("SHARE_PERMISSION_DENIED", () => readFile.DownloadEditingSnapshotAsync(0, Stream.Null));

        var publicLink = await ownerFiles.CreateFolderLinkAsync(root, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expiry));
        var publicView = await publicFolders.OpenAsync(Address(publicLink));
        Require((await publicView.GetAsync()).Files.Length == 2, "The public link did not open the scoped folder.");
        var publicFile = await publicView.OpenFileAsync(topFile.Id);
        await Denied("SHARE_PERMISSION_DENIED", () => publicFile.DownloadAsync(Stream.Null));

        var editingLink = await ownerFiles.CreateFolderLinkAsync(root, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Edit, expiry));
        await Denied("SHARE_UNAVAILABLE", () => foreignFolders.OpenAsync(Address(editingLink)));
        var editor = await memberFolders.OpenAsync(Address(editingLink));
        var editFile = await editor.OpenFileAsync(nestedFile.Id);
        using var working = new MemoryStream();
        await editFile.DownloadEditingSnapshotAsync(0, working);
        working.Position = 0;
        await using var model = await WorksSdk.OpenAsync(working, new("shared.jwork"));
        var part = ((TextDocument)model.GetSnapshot().Document).Paragraphs[0];
        var change = new ReplaceTextRanges([new(part.Id, 0, "Folder", "Updated")], "Fixture editor", DateTimeOffset.UtcNow);
        model.ApplyCommands(new(model.DocumentId, model.GetSnapshot().Revision, Guid.NewGuid(), "Fixture editor", [change], "Folder link proof"));
        using var changed = new MemoryStream();
        await model.SaveCopyAsync(changed, DocumentFormat.Works);
        changed.Position = 0;
        Guid transaction = Guid.NewGuid();
        var version = await editFile.SubmitEditingSnapshotAsync(changed, 0, transaction);
        Require(version.Revision == 1 && version.ModelId == nestedFile.CurrentVersion.ModelId, "The scoped shared edit lost document identity.");
        Require((await readFile.GetAsync()).Version.Revision == 1, "A warm child read did not follow the current revision.");
        byte[] preview = await PreviewAsync(editFile);
        using var pdfInput = new MemoryStream(preview, writable: false);
        var pdf = await owner.ImportAsync(pdfInput, "Folder sample.pdf", Guid.NewGuid());
        await ChangeAsync(ownerFiles, new MoveRemoteFile(pdf.Id, team, root));
        var pdfView = await editor.OpenFileAsync(pdf.Id);
        Require(pdfView.Document.Access == RemoteLinkAccess.Comment, "A folder edit grant did not limit PDF to comments.");
        await Denied("SHARE_PERMISSION_DENIED", () => pdfView.DownloadEditingSnapshotAsync(0, Stream.Null));
        Require((await PreviewAsync(pdfView)).AsSpan().StartsWith("%PDF-"u8), "A linked PDF did not produce a PDF preview.");

        var commentLink = await ownerFiles.CreateFolderLinkAsync(root, new(RemoteLinkAudience.Organization, RemoteLinkAccess.Comment, expiry));
        var commenter = await memberFolders.OpenAsync(Address(commentLink));
        var review = await commenter.OpenFileAsync(nestedFile.Id);
        await Denied("SHARE_PERMISSION_DENIED", () => review.ApplyCommandsAsync(new(1, Guid.NewGuid(), [change])));
        var annotation = new AddTextComment(Guid.NewGuid(), part.Id, 0, 7, new(Guid.NewGuid(), "Fixture author", "Review this folder document."));
        Require((await review.ApplyCommandsAsync(new(1, Guid.NewGuid(), [annotation]))).Revision == 2,
            "A comment-only directory link could not append an annotation.");

        await ChangeAsync(ownerFiles, new MoveRemoteFile(nestedFile.Id, team, root));
        Require((await editor.GetAsync()).Files.Single(file => file.DocumentId == nestedFile.Id).FolderId == root &&
            (await editFile.GetAsync()).Version.Revision == 2, "A move within the scope broke a file's existing grant.");
        await PreviewAsync(editFile);
        var direct = await owner.CreateLinkAsync(nestedFile.Id, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expiry, CanDownload: true));
        var directView = await new WorksSharedDocumentClient(anonymousHttp).OpenAsync(WorksSharedDocumentClient.GetLinkAddress(origin, direct));
        await ChangeAsync(ownerFiles, new MoveRemoteFile(nestedFile.Id, team, unrelated));
        await Denied("SHARE_UNAVAILABLE", () => editor.OpenFileAsync(nestedFile.Id));
        await Denied("SHARE_UNAVAILABLE", () => editFile.PreparePreviewAsync());
        await Denied("SHARE_UNAVAILABLE", () => editFile.DownloadPreviewAsync(2, Stream.Null));
        await Denied("SHARE_UNAVAILABLE", () => readFile.DownloadAsync(Stream.Null));
        changed.Position = 0;
        await Denied("SHARE_UNAVAILABLE", () => editFile.SubmitEditingSnapshotAsync(changed, 0, transaction));
        Require((await directView.GetAsync()).DocumentId == nestedFile.Id, "Moving outside the folder invalidated an independent file link.");

        await ChangeAsync(ownerFiles, new SetRemoteFileTrash(topFile.Id, true));
        Require((await publicView.GetAsync()).Files.All(file => file.DocumentId != topFile.Id), "Trashed content stayed in the folder listing.");
        await Denied("SHARE_UNAVAILABLE", () => publicFile.GetAsync());
        await ChangeAsync(ownerFiles, new SetRemoteFileTrash(topFile.Id, false));
        Require((await publicView.OpenFileAsync(topFile.Id)).Document.DocumentId == topFile.Id, "Restore did not preserve the eligible file's identity.");

        await ownerFiles.RevokeFolderLinkAsync(root, editingLink.Link.Id);
        await Denied("SHARE_UNAVAILABLE", () => editor.GetAsync());
        await Denied("SHARE_UNAVAILABLE", () => editor.OpenFileAsync(topFile.Id));
        await Denied("SHARE_UNAVAILABLE", () => pdfView.DownloadPreviewAsync(0, Stream.Null));
        await Denied("SHARE_UNAVAILABLE", () => memberFolders.OpenAsync(Address(editingLink)));
        Require((await ownerFiles.ListFolderLinksAsync(root)).Links.All(link => link.Id != editingLink.Link.Id),
            "The revoked directory link stayed in the management list.");

        var empty = (await ChangeAsync(ownerFiles, new CreateRemoteFileFolder(team, root, "Temporary"))).AffectedId;
        var removable = await ownerFiles.CreateFolderLinkAsync(empty, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expiry));
        var removeSession = await publicFolders.OpenAsync(Address(removable));
        await ChangeAsync(ownerFiles, new DeleteRemoteFileFolder(empty));
        await Denied("SHARE_UNAVAILABLE", () => removeSession.GetAsync());

        var ending = await ownerFiles.CreateFolderLinkAsync(root,
            new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, DateTimeOffset.UtcNow.AddSeconds(6)));
        var shortSession = await publicFolders.OpenAsync(Address(ending));
        await Task.Delay(TimeSpan.FromSeconds(7));
        await Denied("SHARE_SESSION_EXPIRED", () => shortSession.GetAsync());
        await Denied("SHARE_UNAVAILABLE", () => publicFolders.OpenAsync(Address(ending)));
        await ChangeAsync(ownerFiles, new RenameRemoteFileFolder(root, "Planning archive"));
        Require((await publicView.GetAsync()).Folder.Name == "Planning archive", "Renaming the folder invalidated its stable link.");
        await File.WriteAllTextAsync(Path.Combine(proofDirectory, DurableAddress), Address(publicLink).AbsoluteUri);
        Console.WriteLine("Verified scoped folder browsing, inherited editing and comments, warm revocation, moves, trash, folder deletion and expiry.");

        Uri Address(RemoteCreatedLink link) => WorksSharedFolderClient.GetLinkAddress(origin, link);
    }

    internal static async Task VerifyRestartAsync(HttpClient http, string proofDirectory)
    {
        var client = new WorksSharedFolderClient(http);
        var link = new Uri(await File.ReadAllTextAsync(Path.Combine(proofDirectory, DurableAddress)));
        var session = await client.OpenAsync(link);
        var directory = await session.GetAsync();
        Require(directory.Folder.Name == "Planning archive" && directory.Files.Any(file => file.Name == "Shared plan.txt") &&
            directory.Files.All(file => file.Name != "Shared research.txt"), "Restart lost the folder policy or file placement.");
        Console.WriteLine("Verified the directory link and its current membership after restart.");
    }

    private static async Task<RemoteFileSpaceResult> ChangeAsync(WorksFileSpaceClient client, RemoteFileSpaceChange change) =>
        await client.ApplyAsync(new((await client.GetAsync()).Revision, change));

    private static async Task<RemoteDocument> ImportTextAsync(WorksDocumentClient client, string name)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("Folder sharing fixture."));
        return await client.ImportAsync(input, name, Guid.NewGuid());
    }
}
