using System.Text;
using Jalium.Works.Notes;

internal static class NotesWorkspaceExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        using var workspace = NotesSdk.Create();
        var initial = workspace.Snapshot;
        var notebook = initial.Nodes.Single(node => node.Kind == NotesNodeKind.Notebook);
        var section = initial.Nodes.Single(node => node.Kind == NotesNodeKind.Section);
        var page = initial.Nodes.Single(node => node.Kind == NotesNodeKind.Page);
        var group = new NotesNode(Guid.NewGuid(), NotesNodeKind.SectionGroup, "现场工作", notebook.Id);
        var archive = new NotesNode(Guid.NewGuid(), NotesNodeKind.Section, "已交接", group.Id);
        var followUp = new NotesNode(Guid.NewGuid(), NotesNodeKind.Page, "复核事项", page.Id);
        var original = NotesAsset.Create("dispatch-checklist.txt", "text/plain", Encoding.UTF8.GetBytes("Tool cabinet · 3 keys\n"));
        var attachment = new NotesObject(Guid.NewGuid(), page.Id, new(48, 320, 300, 120), new NotesAttachment(original.Id, "工具柜原始记录"))
        {
            Tags = ["交接"],
            SourceText = [new(NotesSourceKind.Ocr, "Tool cabinet · 3 keys", SourcePage: 1)]
        };
        var text = new NotesObject(Guid.NewGuid(), page.Id, new(48, 54, 305, 234), new NotesText(
            [new("北岸工坊", NotesBlockKind.Heading), new("前台已收到清单", NotesBlockKind.Task, true),
                new("下午复核工具柜", NotesBlockKind.Bullet), new("查看原始附件", Target: new(page.Id, attachment.Id))]));
        var table = new NotesObject(Guid.NewGuid(), page.Id, new(400, 54, 305, 187),
            new NotesTable([["物品", "交接状态"], ["内门钥匙", "已确认"], ["工具柜", "待复核"]]));
        var ink = new NotesObject(Guid.NewGuid(), page.Id, new(410, 280, 180, 130),
            new NotesInk([new(Guid.NewGuid(), "#226349", 5, [new(18, 48, .4f), new(47, 77, .7f), new(101, 25, 1)])]));
        var edited = workspace.Apply(initial.Revision, new SetNotesNode(notebook with { Title = "工坊笔记" }),
            new SetNotesNode(section with { Title = "交接登记" }), new SetNotesNode(page with { Title = "工具柜交接" }),
            new SetNotesNode(group), new SetNotesNode(archive), new SetNotesNode(followUp),
            new SetNotesAsset(original), new SetNotesObject(text), new SetNotesObject(table), new SetNotesObject(attachment), new SetNotesObject(ink));
        string link = NotesSdk.CreateLink(edited, new(page.Id, attachment.Id));
        var moved = workspace.Apply(edited.Revision, new MoveNotesNode(page.Id, archive.Id));
        string path = Path.Combine(directory, "workshop.jnotes");
        await NotesSdk.SaveCopyAsync(moved, path, token);
        using var reopened = await NotesSdk.OpenAsync(path, token);
        var restored = reopened.Snapshot;
        if (NotesSdk.ResolveLink(restored, link) != new NotesTarget(page.Id, attachment.Id) ||
            NotesSdk.Search(restored, "3 keys").Single() is not { Kind: NotesSearchKind.Ocr, SourcePage: 1 } ||
            restored.HitTest(page.Id, 71, 74)?.Id != text.Id ||
            restored.Assets.Single().Sha256 != original.Sha256 ||
            !NotesSdk.ExportPageText(restored, page.Id).Contains("- [x] 前台已收到清单", StringComparison.Ordinal))
            throw new InvalidDataException("The reopened workspace did not retain its layout, links, and search positions.");
        var fragment = NotesSdk.ExportTextFragment(restored, text.Id);
        var rows = NotesSdk.ExportTextFragment(restored, table.Id);
        var list = NotesSdk.ParseTextFragment(restored, "1. 点收\n2. 交接").FormatBlock(0, NotesBlockKind.Task).ToggleTask(0);
        if (!fragment.Html.Contains("<h2>北岸工坊</h2>", StringComparison.Ordinal) ||
            !rows.Text.Contains("工具柜\t待复核", StringComparison.Ordinal) || !list.Blocks[0].Checked)
            throw new InvalidDataException("Editable text and table representations changed.");
        Console.WriteLine("WORKS_NOTES_TEXT_OK");
        using (var share = reopened.SharePage(restored.Revision, page.Id, NotesShareRights.All))
        {
            var package = await share.ExportAsync(NotesFormat.PagePackage, token: token);
            var preview = await NotesSdk.ReviewImportAsync("page.zip", package.Bytes, token);
            using var destination = NotesSdk.Create();
            var copyResult = destination.ImportPage(0, destination.Snapshot.Nodes[1].Id, preview);
            if (!preview.Report.CanProceed || copyResult.Snapshot.Assets.Single().Sha256 != original.Sha256 ||
                NotesSdk.Search(copyResult.Snapshot, "3 keys").Single().Target.PageId != copyResult.PageId)
                throw new InvalidDataException("Notes migration changed an attachment or source anchor.");
            var html = await share.ExportAsync(NotesFormat.Html, token: token);
            var document = await NotesSdk.ReviewImportAsync("page.html", html.Bytes, token);
            var pdf = await share.ExportAsync(NotesFormat.Pdf, token: token);
            var png = await share.ExportAsync(NotesFormat.Png, token: token);
            if (!document.Report.CanProceed || !pdf.Bytes.AsSpan().StartsWith("%PDF-"u8) ||
                !png.Bytes.AsSpan(1, 3).SequenceEqual("PNG"u8))
                throw new InvalidDataException("Notes web, PDF or image export failed.");
            Console.WriteLine("WORKS_NOTES_EXCHANGE_OK");
        }

        // Prepare competing offline edits against an identical base. Review does not alter the saved example.
        using (var sender = NotesSdk.FromSnapshot(restored))
        {
            var updated = sender.Apply(restored.Revision, new PasteNotesTable(table.Id, 2, 1, "已交接"));
            var delta = NotesSdk.ExportChanges(restored, updated);
            reopened.Apply(restored.Revision, new PasteNotesTable(table.Id, 2, 1, "现场清点"));
            var check = await reopened.ReviewChangesAsync(delta, token);
            if (check.ConflictCount != 1 || check.Pages.Single().CopyPageId is null ||
                !NotesSdk.ExportPageText(reopened.Snapshot, page.Id).Contains("现场清点", StringComparison.Ordinal) ||
                !NotesSdk.ExportPageText(NotesSdk.ApplyChanges(restored, delta), page.Id).Contains("已交接", StringComparison.Ordinal))
                throw new InvalidDataException("Offline changes failed to preserve both versions of the table.");
            Console.WriteLine("WORKS_NOTES_SYNC_OK");
        }

        // Synthetic silence exercises frame boundaries and search without opening an audio device.
        using (var library = NotesSdk.Create())
        {
            var clip = NotesAudioClip.FromPcm16("交接.wav", 16000, 1, new byte[64000]);
            var voice = NotesSdk.CreateRecording(library.Snapshot.Nodes.Single(n => n.Kind == NotesNodeKind.Page).Id,
                new(48, 54, 460, 165), clip, "复核记录",
                [new(NotesSourceKind.TimeNote, "验收时间", StartsAt: TimeSpan.FromMilliseconds(250)),
                 new(NotesSourceKind.Transcript, "周五到场", StartsAt: TimeSpan.FromSeconds(1))
                 { EndsAt = TimeSpan.FromMilliseconds(1500) }]);
            var snapshot = library.Apply(0, new SetNotesAsset(clip.Asset), new SetNotesObject(voice));
            var hit = NotesSdk.Search(snapshot, "验收").Single();
            var sound = NotesSdk.OpenRecording(snapshot, hit.Target.ObjectId!.Value);
            if (hit.Kind != NotesSearchKind.TimeNote || sound.Excerpt(hit.ItemIndex!.Value).FrameCount != 12000 ||
                sound.Excerpt(NotesSdk.Search(snapshot, "周五").Single().ItemIndex!.Value).FrameCount != 8000)
                throw new InvalidDataException("Recording search returned an incorrect audio interval.");
            Console.WriteLine("WORKS_NOTES_AUDIO_OK");
        }

        // Exercise private sections on a separate in-memory session. The sample file remains usable.
        using var copy = NotesSdk.FromSnapshot(restored);
        string password = Guid.NewGuid().ToString("N");
        var versioned = copy.Apply(restored.Revision, new SaveNotesPageVersion(page.Id, "交接原件"),
            new SetNotesNode(restored.Nodes.Single(n => n.Id == page.Id) with { Title = "待复核" }),
            new TrashNotesPage(followUp.Id));
        if (NotesSdk.RecycleBin(versioned).Single().Id != followUp.Id) throw new InvalidDataException("Missing deleted page.");
        var closed = await copy.ProtectSectionAsync(archive.Id, versioned.Revision, password, token);
        if (!closed.Objects.IsEmpty || !closed.History.IsEmpty || !closed.Assets.IsEmpty ||
            !NotesSdk.Search(closed, "3 keys").IsEmpty || !NotesSdk.RecycleBin(closed).IsEmpty)
            throw new InvalidDataException("Locked content is still exposed.");
        using var locked = NotesSdk.FromSnapshot(closed);
        var unlocked = await locked.UnlockSectionAsync(archive.Id, closed.Revision, password, token);
        var recovered = locked.Apply(unlocked.Revision, new RestoreNotesPage(followUp.Id),
            new RestoreNotesPageVersion(unlocked.History.Single().Id));
        if (recovered.Nodes.Single(n => n.Id == page.Id).Title != "工具柜交接" ||
            NotesSdk.PageVersions(recovered, page.Id).Length != 2 || !NotesSdk.RecycleBin(recovered).IsEmpty ||
            NotesSdk.ResolveLink(recovered, link)?.ObjectId != attachment.Id || recovered.Assets.Single().Sha256 != original.Sha256)
            throw new InvalidDataException("Restoring a protected page lost an original link, asset or version.");
        await locked.LockSectionAsync(archive.Id, recovered.Revision, token);
        Console.WriteLine("WORKS_NOTES_RECOVERY_OK");
        Console.WriteLine("NOTES_WORKSPACE_OK");
        return 0;
    }
}
