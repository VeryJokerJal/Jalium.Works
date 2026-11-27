using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Jalium.Works.Sdk;

internal static class FileSpaceExample
{
    internal static async Task<int> RunAsync(string address, CancellationToken token)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback ||
            endpoint.Scheme is not ("http" or "https") ||
            Environment.GetEnvironmentVariable("JALIUM_WORKS_FILE_SPACE_OWNER_TOKEN") is not { Length: > 0 } ownerToken ||
            Environment.GetEnvironmentVariable("JALIUM_WORKS_FILE_SPACE_MEMBER_TOKEN") is not { Length: > 0 } memberToken ||
            Environment.GetEnvironmentVariable("JALIUM_WORKS_FILE_SPACE_FOREIGN_TOKEN") is not { Length: > 0 } foreignToken)
        {
            Console.Error.WriteLine("Use an isolated loopback service with owner, member and foreign file-space sample credentials.");
            return 2;
        }

        using var ownerHttp = Client(endpoint, ownerToken);
        using var memberHttp = Client(endpoint, memberToken);
        using var foreignHttp = Client(endpoint, foreignToken);
        var owner = new WorksFileSpaceClient(ownerHttp);
        var member = new WorksFileSpaceClient(memberHttp);
        var foreign = new WorksFileSpaceClient(foreignHttp);
        var documents = new WorksDocumentClient(ownerHttp);
        var memberDocuments = new WorksDocumentClient(memberHttp);
        var foreignDocuments = new WorksDocumentClient(foreignHttp);
        var memberPrincipal = (await member.GetAsync(token)).SubjectId;
        var ownerPrincipal = (await owner.GetAsync(token)).SubjectId;

        var team = (await ApplyAsync(owner, new CreateFileTeam("Review team"), token)).AffectedId;
        await ApplyAsync(owner, new SetFileTeamMember(team, memberPrincipal, true), token);
        var folder = (await ApplyAsync(owner, new CreateRemoteFileFolder(team, null, "Draft reviews"), token)).AffectedId;
        var personal = (await ApplyAsync(owner, new CreateRemoteFileFolder(null, null, "Personal drafts"), token)).AffectedId;
        const string body = "Synthetic file-space draft content for the loopback verifier.";
        var original = await ImportAsync(documents, "Draft.txt", body, token);
        await ApplyAsync(owner, new MoveRemoteFile(original.Id, null, personal), token);
        await ApplyAsync(owner, new MoveRemoteFile(original.Id, team, folder), token);
        await VerifyArtifactAsync(documents, original, token);
        var peerView = await member.GetAsync(token);
        Require(peerView.Teams.Any(item => item.Id == team && !item.CanManage && item.Members.IsEmpty) &&
            peerView.Folders.Any(item => item.Id == folder) && peerView.Folders.All(item => item.Id != personal) &&
            peerView.Files.All(item => item.DocumentId != original.Id), "Team membership exposed a private document or personal folder.");
        await ExpectAsync("DOCUMENT_NOT_FOUND", () => memberDocuments.GetAsync(original.Id, token));
        await ExpectAsync("DOCUMENT_NOT_FOUND", () => foreignDocuments.GetAsync(original.Id, token));
        var foreignView = await foreign.GetAsync(token);
        Require(foreignView.Teams.All(item => item.Id != team) && foreignView.Files.All(item => item.DocumentId != original.Id),
            "The foreign tenant saw file-space state.");

        var memberOnly = await ImportAsync(memberDocuments, "Member private.txt", "Independent member-controlled file.", token);
        await ApplyAsync(member, new MoveRemoteFile(memberOnly.Id, team, folder), token);
        Require((await owner.GetAsync(token)).Files.All(file => file.DocumentId != memberOnly.Id), "The team manager inherited document access.");
        await ExpectAsync("DOCUMENT_NOT_FOUND", () => documents.GetAsync(memberOnly.Id, token));

        await documents.ShareAsync(original.Id, new(memberPrincipal, RemoteDocumentRole.Reader), token);
        Require(File(await member.GetAsync(token), original.Id) is { Role: RemoteDocumentRole.Reader } shared &&
            shared.TeamId == team && shared.FolderId == folder, "The explicit reader grant did not reveal the document.");
        await ApplyAsync(owner, new SetFileTeamMember(team, memberPrincipal, false), token);
        Require(File(await member.GetAsync(token), original.Id) is { TeamId: null, FolderId: null }, "A revoked member retained the team location.");
        await VerifyArtifactAsync(memberDocuments, original, token);
        await ApplyAsync(owner, new SetFileTeamMember(team, memberPrincipal, true), token);

        long stale = (await owner.GetAsync(token)).Revision;
        await ApplyAsync(member, new SetRemoteFileFavorite(original.Id, true), token);
        await ApplyAsync(member, new MarkRemoteFileOpened(original.Id), token);
        Require(File(await owner.GetAsync(token), original.Id) is { Favorite: false, LastOpenedAt: null } &&
            File(await member.GetAsync(token), original.Id) is { Favorite: true, LastOpenedAt: not null }, "Activity crossed an actor boundary.");
        await ExpectAsync("FILE_SPACE_REVISION_CONFLICT", () =>
            owner.ApplyAsync(new(stale, new MoveRemoteFile(original.Id, team, folder, "Stale name.txt")), token));
        Require(File(await owner.GetAsync(token), original.Id).Name == "Draft.txt", "A stale move changed the file.");
        await ApplyAsync(owner, new SetRemoteFileFavorite(original.Id, true), token);
        await ApplyAsync(member, new SetRemoteFileFavorite(original.Id, false), token);
        Require(File(await owner.GetAsync(token), original.Id).Favorite &&
            File(await member.GetAsync(token), original.Id) is { Favorite: false, LastOpenedAt: not null }, "Favorites were shared between actors.");

        var search = new RemoteDocumentSearchQuery("Synthetic file-space", DocumentId: original.Id);
        Require(!(await documents.SearchAsync(search, token)).Hits.IsEmpty, "The draft was missing from search before trash.");
        await ApplyAsync(owner, new SetRemoteFileTrash(original.Id, true), token);
        Require(File(await owner.GetAsync(token), original.Id).TrashedAt is not null &&
            (await member.GetAsync(token)).Files.All(item => item.DocumentId != original.Id), "Trash visibility was incorrect.");
        await ExpectAsync("DOCUMENT_NOT_FOUND", () => documents.GetAsync(original.Id, token));
        await ExpectAsync("DOCUMENT_NOT_FOUND", () => memberDocuments.GetAsync(original.Id, token));
        using (var hidden = new MemoryStream())
            await ExpectAsync("DOCUMENT_NOT_FOUND", () => documents.DownloadAsync(original.Id, hidden, token: token));
        Require((await documents.SearchAsync(search, token)).Hits.IsEmpty, "Search returned a trashed original.");
        using (var portable = new MemoryStream())
        {
            await documents.ExportPortabilityAsync(new([original.Id]), portable, token);
            portable.Position = 0;
            var manifest = await WorksDocumentClient.ReadPortabilityManifestAsync(portable, token);
            Require(manifest.Documents is [{ IsTrashed: true, OwnerId: { } ownerId, Original: { } exported }] &&
                ownerId == ownerPrincipal && exported.Sha256 == original.CurrentVersion.Sha256,
                "Explicit owner portability did not retain the trashed original.");
        }

        var replacement = await ImportAsync(documents, "Replacement.txt", "Separate content occupying the original name.", token);
        await ApplyAsync(owner, new MoveRemoteFile(replacement.Id, team, folder, "DRAFT.TXT"), token);
        var restored = await ApplyAsync(owner, new SetRemoteFileTrash(original.Id, false), token);
        var finished = await owner.GetAsync(token);
        Require(restored.AffectedId == original.Id && restored.DisplayName == "Draft (2).txt" &&
            File(finished, original.Id) is { TrashedAt: null, Favorite: true, Name: "Draft (2).txt" } finalFile &&
            finalFile.TeamId == team && finalFile.FolderId == folder && finalFile.DocumentRevision == original.CurrentVersion.Revision &&
            File(finished, replacement.Id).Name == "DRAFT.TXT", "Restoring the draft overwrote the colliding file or changed identity.");
        await VerifyArtifactAsync(documents, original, token);
        await VerifyArtifactAsync(memberDocuments, original, token);
        Require(File(await member.GetAsync(token), original.Id) is { Favorite: false, LastOpenedAt: not null } &&
            !(await documents.SearchAsync(search, token)).Hits.IsEmpty, "Restore did not recover ACL, search or independent activity.");

        Console.WriteLine("Verified typed file space, independent ACL and activity, stale revisions, trash and collision restore.");
        return 0;
    }

    private static HttpClient Client(Uri endpoint, string token)
    {
        var client = new HttpClient { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<RemoteFileSpaceResult> ApplyAsync(WorksFileSpaceClient client, RemoteFileSpaceChange change, CancellationToken token)
        => await client.ApplyAsync(new((await client.GetAsync(token)).Revision, change), token);

    private static async Task<RemoteDocument> ImportAsync(WorksDocumentClient client, string name, string content, CancellationToken token)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return await client.ImportAsync(stream, name, Guid.NewGuid(), token);
    }

    private static async Task VerifyArtifactAsync(WorksDocumentClient client, RemoteDocument original, CancellationToken token)
    {
        var document = await client.GetAsync(original.Id, token);
        using var stream = new MemoryStream();
        await client.DownloadAsync(original.Id, stream, token: token);
        Require(document.Id == original.Id && document.CurrentVersion.Revision == original.CurrentVersion.Revision &&
            Convert.ToHexString(SHA256.HashData(stream.ToArray())) == original.CurrentVersion.Sha256,
            "A file operation changed the stable link or document bytes.");
    }

    private static RemoteSpaceFile File(RemoteFileSpaceSnapshot snapshot, Guid id) => snapshot.Files.Single(item => item.DocumentId == id);

    private static async Task ExpectAsync(string code, Func<Task> action)
    {
        try { await action(); }
        catch (WorksSdkException error) when (error.Diagnostic.Code == code) { return; }
        throw new InvalidDataException($"Expected file-space diagnostic {code}.");
    }

    private static void Require(bool condition, string explanation)
    {
        if (!condition) throw new InvalidDataException(explanation);
    }
}
