using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class LinkDelegationProof
{
    private const string RestartFile = "restart-delegation.txt";
    private const string Password = "本地委派验收-Password";

    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp,
        HttpClient foreignHttp, HttpClient anonymousHttp, string proofDirectory)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        var member = new WorksDocumentClient(memberHttp);
        var ownerFiles = new WorksFileSpaceClient(ownerHttp);
        var memberFiles = new WorksFileSpaceClient(memberHttp);
        var foreignFiles = new WorksFileSpaceClient(foreignHttp);
        var shared = new WorksSharedDocumentClient(memberHttp);
        var publicFiles = new WorksSharedDocumentClient(anonymousHttp);
        var sharedFolders = new WorksSharedFolderClient(memberHttp);
        Guid memberId = (await memberFiles.GetAsync()).SubjectId;
        Guid foreignId = (await foreignFiles.GetAsync()).SubjectId;
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        Guid file = await ImportAsync(owner, "Delegated plan.txt");
        var owned = await owner.CreateLinkAsync(file, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expires));

        await Denied("DOCUMENT_NOT_FOUND", () => member.ListLinksAsync(file));
        var comment = new RemoteLinkDelegationRequest(memberId, RemoteLinkAudience.Person, RemoteLinkAccess.Comment, expires);
        await Denied("INVALID_ARGUMENT", () => owner.GrantLinkDelegationAsync(file, comment with { SubjectId = foreignId }));
        var grant = await owner.GrantLinkDelegationAsync(file, comment);
        Require((await owner.ListLinkDelegationsAsync(file)).Delegations.Single() == grant, "The owner's file delegation was not recorded.");
        await Denied("DOCUMENT_NOT_FOUND", () => member.GetAsync(file));
        await Denied("DOCUMENT_NOT_FOUND", () => member.GrantLinkDelegationAsync(file, comment));
        var visible = await memberFiles.GetAsync();
        Require(!visible.Files.Any(item => item.DocumentId == file) &&
            visible.ReceivedLinkDelegations.Any(item => item.TargetId == file && item.DocumentKind == DocumentKind.Text && item.Delegation == grant),
            "The separate link capability either granted ordinary document access or was not discoverable.");

        var personal = new RemoteLinkOptions(RemoteLinkAudience.Person, RemoteLinkAccess.Comment, expires,
            SubjectId: memberId, Password: Password);
        await Denied("SHARE_PERMISSION_DENIED", () => member.CreateLinkAsync(file,
            personal with { Audience = RemoteLinkAudience.Organization, SubjectId = null }));
        await Denied("SHARE_PERMISSION_DENIED", () => member.CreateLinkAsync(file,
            personal with { Audience = RemoteLinkAudience.Anyone, SubjectId = null }));
        await Denied("SHARE_PERMISSION_DENIED", () => member.CreateLinkAsync(file, personal with { Access = RemoteLinkAccess.Edit }));
        await Denied("SHARE_PERMISSION_DENIED", () => member.CreateLinkAsync(file, personal with { CanDownload = true }));
        await Denied("SHARE_PERMISSION_DENIED", () => member.CreateLinkAsync(file, personal with { ExpiresAt = expires.AddMinutes(1) }));
        var issued = await member.CreateLinkAsync(file, personal);
        Require(issued.Link.DelegatedBy == memberId && (await member.ListLinksAsync(file)).Links.Single() == issued.Link,
            "The recipient's list did not identify and isolate delegated links.");
        await member.RevokeLinkAsync(file, owned.Link.Id);
        Require((await owner.ListLinksAsync(file)).Links.Any(item => item == owned.Link),
            "The recipient could revoke the owner's independent link.");
        var address = WorksSharedDocumentClient.GetLinkAddress(origin, issued);
        await Denied("SHARE_UNAVAILABLE", () => publicFiles.OpenAsync(address, Password));
        await Denied("SHARE_PASSWORD_REQUIRED", () => shared.OpenAsync(address, "wrong"));
        var warm = await shared.OpenAsync(address, Password);
        var review = await warm.ReadReviewAsync();
        Require(review.Target is { CanPost: true } && (await PreviewAsync(warm)).AsSpan().StartsWith("%PDF-"u8),
            "A delegated comment link did not provide its authorized review and preview.");
        await Denied("SHARE_PERMISSION_DENIED", () => warm.DownloadAsync(Stream.Null));

        var update = comment with { AccessLimit = RemoteLinkAccess.View, CanDownload = true, ExpectedId = grant.Id };
        var replacement = await owner.GrantLinkDelegationAsync(file, update);
        Require(replacement.Id != grant.Id && await owner.GrantLinkDelegationAsync(file, update) == replacement &&
            (await member.ListLinksAsync(file)).Links.IsEmpty, "Updating the policy did not invalidate the previous generation idempotently.");
        await Denied("LINK_DELEGATION_CONFLICT", () => owner.GrantLinkDelegationAsync(file, update with { CanDownload = false }));
        await owner.RevokeLinkDelegationAsync(file, grant.Id);
        Require((await owner.ListLinkDelegationsAsync(file)).Delegations.Single() == replacement, "A stale revoke removed the replacement.");
        await Denied("SHARE_UNAVAILABLE", () => warm.GetAsync());
        await Denied("SHARE_UNAVAILABLE", () => warm.ReadReviewAsync());
        await Denied("SHARE_UNAVAILABLE", () => warm.DownloadPreviewAsync(review.Revision, Stream.Null));
        await Denied("SHARE_UNAVAILABLE", () => shared.OpenAsync(address, Password));
        var savedFile = await member.CreateLinkAsync(file, personal with { Access = RemoteLinkAccess.View, CanDownload = true, Password = null });

        Guid team = await ChangeAsync(ownerFiles, new CreateFileTeam("Delegation proof"));
        await ChangeAsync(ownerFiles, new SetFileTeamMember(team, memberId, true));
        Guid root = await ChangeAsync(ownerFiles, new CreateRemoteFileFolder(team, null, "Delegated directory"));
        Guid child = await ChangeAsync(ownerFiles, new CreateRemoteFileFolder(team, root, "Research"));
        Guid nested = await ImportAsync(owner, "Delegated research.txt");
        Guid otherAuthor = await ImportAsync(member, "Independent work.txt");
        await ChangeAsync(ownerFiles, new MoveRemoteFile(nested, team, child));
        await ChangeAsync(memberFiles, new MoveRemoteFile(otherAuthor, team, child));
        var folderGrant = await ownerFiles.GrantFolderLinkDelegationAsync(root, comment with { CanDownload = true });
        Require((await ownerFiles.ListFolderLinkDelegationsAsync(root)).Delegations.Single() == folderGrant &&
            (await memberFiles.GetAsync()).ReceivedLinkDelegations.Any(item => item.TargetId == root &&
                item.DocumentKind is null && item.Delegation == folderGrant),
            "The folder policy did not appear in both the owner list and the recipient's file space.");
        await Denied("PERMISSION_DENIED", () => memberFiles.ListFolderLinkDelegationsAsync(root));
        await Denied("PERMISSION_DENIED", () => ChangeAsync(memberFiles, new RenameRemoteFileFolder(root, "Unauthorized")));
        await Denied("FILE_SPACE_NOT_FOUND", () => foreignFiles.ListFolderLinksAsync(root));
        await Denied("SHARE_PERMISSION_DENIED", () => memberFiles.CreateFolderLinkAsync(root,
            personal with { Access = RemoteLinkAccess.Edit }));
        var folderOptions = personal with { CanDownload = true, Password = null };
        var folderLink = await memberFiles.CreateFolderLinkAsync(root, folderOptions);
        Require((await memberFiles.ListFolderLinksAsync(root)).Links.Single().DelegatedBy == memberId,
            "The delegated folder link lacked its creator.");
        var folderAddress = WorksSharedFolderClient.GetLinkAddress(origin, folderLink);
        var directory = await sharedFolders.OpenAsync(folderAddress);
        var listing = await directory.GetAsync();
        Require(listing.Subfolders.Single().Id == child && listing.Files.Single().DocumentId == nested,
            "A delegated folder link bypassed the normal subtree and file-owner boundaries.");
        await Denied("SHARE_UNAVAILABLE", () => directory.OpenFileAsync(otherAuthor));
        await Denied("SHARE_UNAVAILABLE", () => directory.OpenFileAsync(file));
        var nestedSession = await directory.OpenFileAsync(nested);
        using (var download = new MemoryStream())
        {
            await nestedSession.DownloadAsync(download);
            Require(download.Length > 0, "The independent folder download permission did not work.");
        }

        await ownerFiles.RevokeFolderLinkDelegationAsync(root, folderGrant.Id);
        await Denied("SHARE_UNAVAILABLE", () => directory.GetAsync());
        await Denied("SHARE_UNAVAILABLE", () => nestedSession.GetAsync());
        await Denied("SHARE_UNAVAILABLE", () => sharedFolders.OpenAsync(folderAddress));
        await Denied("PERMISSION_DENIED", () => memberFiles.CreateFolderLinkAsync(root, folderOptions));
        var regranted = await ownerFiles.GrantFolderLinkDelegationAsync(root, comment with { CanDownload = true });
        var savedFolder = await memberFiles.CreateFolderLinkAsync(root, folderOptions);
        Require(regranted.Id != folderGrant.Id && !(await ownerFiles.ListFolderLinksAsync(root)).Links.Any(item => item.Id == folderLink.Link.Id),
            "Regranting restored a removed folder link.");
        Require((await owner.ListAuditAsync(file)).Events.Any(item => item.Operation == RemoteServiceOperation.GrantLinkDelegation &&
            item.RelatedSubjectId == memberId && item.HttpStatus == 200), "The file owner could not audit the delegation.");

        await File.WriteAllLinesAsync(Path.Combine(proofDirectory, RestartFile),
        [
            file.ToString("D"), replacement.Id.ToString("D"), WorksSharedDocumentClient.GetLinkAddress(origin, savedFile).AbsoluteUri,
            root.ToString("D"), regranted.Id.ToString("D"), WorksSharedFolderClient.GetLinkAddress(origin, savedFolder).AbsoluteUri
        ]);
        Console.WriteLine("Verified file and folder delegation, recipient isolation, capability ceilings, and revocation of live sessions.");
    }

    internal static async Task VerifyRestartAsync(HttpClient ownerHttp, HttpClient memberHttp, string proofDirectory)
    {
        var stored = await File.ReadAllLinesAsync(Path.Combine(proofDirectory, RestartFile));
        Guid file = Guid.Parse(stored[0]), fileGrant = Guid.Parse(stored[1]);
        Guid folder = Guid.Parse(stored[3]), folderGrant = Guid.Parse(stored[4]);
        var owner = new WorksDocumentClient(ownerHttp);
        var ownerFiles = new WorksFileSpaceClient(ownerHttp);
        var memberFiles = new WorksFileSpaceClient(memberHttp);
        var links = (await memberFiles.GetAsync()).ReceivedLinkDelegations;
        Require(links.Any(item => item.TargetId == file && item.Delegation.Id == fileGrant) &&
            links.Any(item => item.TargetId == folder && item.Delegation.Id == folderGrant), "Delegations did not survive restart.");
        var view = await new WorksSharedDocumentClient(memberHttp).OpenAsync(new Uri(stored[2]));
        var tree = await new WorksSharedFolderClient(memberHttp).OpenAsync(new Uri(stored[5]));
        Require((await view.GetAsync()).DocumentId == file && (await tree.GetAsync()).Folder.FolderId == folder,
            "Delegated links were unusable after restart.");
        await owner.RevokeLinkDelegationAsync(file, fileGrant);
        await ownerFiles.RevokeFolderLinkDelegationAsync(folder, folderGrant);
        await Denied("SHARE_UNAVAILABLE", () => view.GetAsync());
        await Denied("SHARE_UNAVAILABLE", () => tree.GetAsync());
        Require((await memberFiles.GetAsync()).ReceivedLinkDelegations.IsEmpty && (await owner.ListLinksAsync(file)).Links.Length == 1,
            "Revocation did not remove the delegated capabilities while preserving the independent link.");
        Console.WriteLine("Verified durable delegation and immediate revocation after service restart.");
    }

    private static async Task<Guid> ImportAsync(WorksDocumentClient documents, string name)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Delegated sharing acceptance document."));
        return (await documents.ImportAsync(stream, name, Guid.NewGuid())).Id;
    }

    private static async Task<Guid> ChangeAsync(WorksFileSpaceClient files, RemoteFileSpaceChange change) =>
        (await files.ApplyAsync(new((await files.GetAsync()).Revision, change))).AffectedId;
}
