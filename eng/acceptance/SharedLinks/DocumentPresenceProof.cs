using System.Text;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static LinkProof;

internal static class DocumentPresenceProof
{
    internal static async Task VerifyAsync(Uri origin, HttpClient ownerHttp, HttpClient memberHttp,
        HttpClient foreignHttp, HttpClient anonymousHttp)
    {
        var owner = new WorksDocumentClient(ownerHttp);
        var member = new WorksDocumentClient(memberHttp);
        var foreign = new WorksDocumentClient(foreignHttp);
        var memberLinks = new WorksSharedDocumentClient(memberHttp);
        var guestLinks = new WorksSharedDocumentClient(anonymousHttp);
        var space = new WorksFileSpaceClient(ownerHttp);
        Guid memberId = (await new WorksFileSpaceClient(memberHttp).GetAsync()).SubjectId;
        var expires = DateTimeOffset.UtcNow.AddHours(1);
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("First planning paragraph.\nSecond planning paragraph."));
        var document = await owner.ImportAsync(source, "Presence plan.txt", Guid.NewGuid());
        Guid id = document.Id;
        var editLink = await owner.CreateLinkAsync(id, new(RemoteLinkAudience.Person, RemoteLinkAccess.Edit, expires, SubjectId: memberId));
        var viewLink = await owner.CreateLinkAsync(id, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.View, expires));
        var editor = await memberLinks.OpenAsync(Address(editLink));
        var viewer = await guestLinks.OpenAsync(Address(viewLink));
        using var original = new MemoryStream();
        await editor.DownloadEditingSnapshotAsync(0, original);
        original.Position = 0;
        await using var session = await WorksSdk.OpenAsync(original, new("Presence.jwork"));
        var paragraphs = ((TextDocument)session.GetSnapshot().Document).Paragraphs;
        var first = paragraphs[0].Id;
        var second = paragraphs[1].Id;
        var selection = new RemoteTextPresence(first, 1, first, 5, first, 5);
        var next = new RemoteTextPresence(first, 4, second, 7, second, 7);
        var edit = new RemotePresencePulse(Guid.NewGuid(), 0, RemotePresenceMode.Active, 0, selection);
        var view = new RemotePresencePulse(Guid.NewGuid(), 0, RemotePresenceMode.Active);
        var own = await editor.PulsePresenceAsync(edit);
        var alias = own.Participants.Single();
        Require(alias.Id == own.SelfId && alias.Id != edit.ConnectionId && alias.Id != memberId &&
            alias.Label.StartsWith("协作者 ", StringComparison.Ordinal) && alias.Location == selection,
            "The editing presence did not use a short alias and the stable paragraph range.");
        var observed = await viewer.PulsePresenceAsync(view);
        var guest = observed.Participants.Single(peer => peer.Id == observed.SelfId);
        Require(guest.Id != view.ConnectionId && guest.Label.StartsWith("访客 ", StringComparison.Ordinal) &&
            guest.Mode == RemotePresenceMode.Watching && guest.Location is null && observed.Participants.Contains(alias),
            "An anonymous viewing session did not see the live room or was allowed to broadcast a cursor.");
        await Denied("SHARE_PERMISSION_DENIED", () => viewer.PulsePresenceAsync(view with { Sequence = 1, Revision = 0, Location = selection }));
        await Denied("PRESENCE_EXPIRED", () => owner.PulsePresenceAsync(id, edit with { Sequence = 1 }));
        await owner.LeavePresenceAsync(id, edit.ConnectionId);
        Require((await owner.ReadPresenceAsync(id)).Participants.Any(peer => peer.Id == alias.Id),
            "An authenticated actor removed another principal's presence lease.");
        await Denied("DOCUMENT_NOT_FOUND", () => foreign.ReadPresenceAsync(id));
        await Denied("DOCUMENT_NOT_FOUND", () => member.ReadPresenceAsync(id));
        using (var unrelated = new MemoryStream("Private plan."u8.ToArray()))
        {
            var other = await owner.ImportAsync(unrelated, "Unrelated.txt", Guid.NewGuid());
            Require((await owner.ReadPresenceAsync(other.Id)).Participants.IsEmpty, "Presence escaped its document.");
        }

        await Denied("INVALID_ARGUMENT", () => editor.PulsePresenceAsync(edit with { Sequence = 1, Location = selection with { CaretOffset = -1 } }));
        await Denied("INVALID_ARGUMENT", () => editor.PulsePresenceAsync(edit with { Sequence = 1, Location = new RemotePagePresence(1) }));
        await editor.PulsePresenceAsync(edit with { Sequence = 1, Location = next });
        var later = (await editor.PulsePresenceAsync(edit)).Participants.Single(peer => peer.Id == alias.Id);
        Require(later.Location == next && (await viewer.ReadPresenceAsync()).Participants.Single(peer => peer.Id == alias.Id).Location == next,
            "A delayed pulse replaced the latest multi-paragraph selection.");
        await editor.PulsePresenceAsync(edit with { Sequence = 2, Mode = RemotePresenceMode.Watching, Location = null });
        Require((await viewer.ReadPresenceAsync()).Participants.Single(peer => peer.Id == alias.Id) is
            { Mode: RemotePresenceMode.Watching, Location: null, Revision: null }, "Viewing continued to expose a previously published selection.");
        await editor.PulsePresenceAsync(edit with { Sequence = 3, Location = next });

        var command = new ReplaceTextRanges([new(first, 0, "First", "Updated")], "Presence proof", DateTimeOffset.UtcNow);
        var revision = await owner.ApplyCommandsAsync(id, new(0, Guid.NewGuid(), [command]));
        var stale = await viewer.ReadPresenceAsync();
        Require(stale.Revision == revision.Revision && stale.Participants.Single(peer => peer.Id == alias.Id) is { Location: null, Revision: null },
            "A change in the acknowledged revision left a stale selection visible.");
        await editor.PulsePresenceAsync(edit with { Sequence = 4, Revision = revision.Revision, Location = next });
        Require((await viewer.ReadPresenceAsync()).Participants.Single(peer => peer.Id == alias.Id).Location == next,
            "The new revision did not admit a selection on the same logical paragraphs.");
        await editor.LeavePresenceAsync(edit.ConnectionId);
        Require(!(await viewer.ReadPresenceAsync()).Participants.Any(peer => peer.Id == alias.Id), "An explicit leave retained the participant.");
        await Denied("PRESENCE_EXPIRED", () => editor.PulsePresenceAsync(edit with { Sequence = 5 }));
        var rejoin = await editor.PulsePresenceAsync(edit with { ConnectionId = Guid.NewGuid(), Revision = revision.Revision });
        Require(rejoin.SelfId != alias.Id, "Rejoining disclosed a stable user identifier.");
        await owner.RevokeLinkAsync(id, editLink.Link.Id);
        await Denied("SHARE_UNAVAILABLE", () => editor.ReadPresenceAsync());
        Require(!(await viewer.ReadPresenceAsync()).Participants.Any(peer => peer.Id == rejoin.SelfId), "A revoked link remained in the room.");

        var folder = await Change(new CreateRemoteFileFolder(null, null, "Presence room"));
        await Change(new MoveRemoteFile(id, null, folder.AffectedId));
        var folderLink = await space.CreateFolderLinkAsync(folder.AffectedId, new(RemoteLinkAudience.Anyone, RemoteLinkAccess.Comment, expires));
        var directory = await new WorksSharedFolderClient(anonymousHttp).OpenAsync(WorksSharedFolderClient.GetLinkAddress(origin, folderLink));
        var child = await directory.OpenFileAsync(id);
        var inFolder = await child.PulsePresenceAsync(edit with { ConnectionId = Guid.NewGuid(), Revision = revision.Revision });
        Require((await owner.ReadPresenceAsync(id)).Participants.Any(peer => peer.Id == inFolder.SelfId &&
            peer.Access == RemoteLinkAccess.Comment), "The folder-scoped reviewer did not join the file's room.");
        await Change(new MoveRemoteFile(id, null, null));
        await Denied("SHARE_UNAVAILABLE", () => child.ReadPresenceAsync());
        Require(!(await owner.ReadPresenceAsync(id)).Participants.Any(peer => peer.Id == inFolder.SelfId),
            "A file removed from a shared folder retained the revoked observer.");

        await owner.ShareAsync(id, new(memberId, RemoteDocumentRole.Editor));
        var direct = await member.PulsePresenceAsync(id, edit with { ConnectionId = Guid.NewGuid(), Revision = revision.Revision });
        await owner.RevokeAsync(id, memberId);
        await Denied("DOCUMENT_NOT_FOUND", () => member.ReadPresenceAsync(id));
        Require(!(await owner.ReadPresenceAsync(id)).Participants.Any(peer => peer.Id == direct.SelfId),
            "A revoked document ACL retained a direct participant.");
        var dropped = await viewer.PulsePresenceAsync(view with { ConnectionId = Guid.NewGuid() });
        await VerifyOtherKinds(owner);
        await Task.Delay(TimeSpan.FromSeconds(dropped.LeaseSeconds + 1));
        Require(!(await owner.ReadPresenceAsync(id)).Participants.Any(peer => peer.Id == dropped.SelfId),
            "An abruptly disconnected participant outlived the documented lease.");
        Console.WriteLine("Verified masked identities, viewing, tenant and file isolation, ordered logical selections, revision filtering, leave, expiry, and link, folder and ACL revocations.");

        Uri Address(RemoteCreatedLink link) => WorksSharedDocumentClient.GetLinkAddress(origin, link);
        async Task<RemoteFileSpaceResult> Change(RemoteFileSpaceChange change) =>
            await space.ApplyAsync(new((await space.GetAsync()).Revision, change));
    }

    private static async Task VerifyOtherKinds(WorksDocumentClient owner)
    {
        var sheet = Worksheet.Create("Presence fixture");
        var slide = new Slide(Guid.NewGuid(), null, []);
        await VerifyModel(new WorkbookDocument(Guid.NewGuid(), [sheet]),
            new RemoteCellPresence(sheet.Id, 0, 1, 2, 3, 2, 3), "Presence cells.jwork");
        await VerifyModel(new PresentationDocument(Guid.NewGuid(), [slide]),
            new RemoteSlidePresence(slide.Id, []), "Presence slide.jwork");

        async Task VerifyModel(OfficeDocument model, RemotePresenceLocation location, string name)
        {
            await using var working = WorksSdk.FromDocument(model);
            using var bytes = new MemoryStream();
            await working.SaveCopyAsync(bytes, DocumentFormat.Works);
            bytes.Position = 0;
            var file = await owner.ImportAsync(bytes, name, Guid.NewGuid());
            var pulse = new RemotePresencePulse(Guid.NewGuid(), 0, RemotePresenceMode.Active, 0, location);
            var result = await owner.PulsePresenceAsync(file.Id, pulse);
            var actual = result.Participants.Single().Location;
            Require(location is RemoteSlidePresence expected && actual is RemoteSlidePresence seen
                ? expected.SlideId == seen.SlideId && expected.ObjectIds.AsSpan().SequenceEqual(seen.ObjectIds.AsSpan())
                : actual == location, "A semantic Excel or PowerPoint selection changed during SDK serialization.");
            await owner.LeavePresenceAsync(file.Id, pulse.ConnectionId);
        }
    }
}
