using System.Text;
using Jalium.Works.Notes;

internal static class NotesWorkspaceExample
{
    internal static async Task<int> RunAsync(string directory, CancellationToken token)
    {
        directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(directory);
        var workspace = NotesSdk.Create();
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
        var restored = (await NotesSdk.OpenAsync(path, token)).Snapshot;
        if (NotesSdk.ResolveLink(restored, link) != new NotesTarget(page.Id, attachment.Id) ||
            NotesSdk.Search(restored, "3 keys").Single() is not { Kind: NotesSearchKind.Ocr, SourcePage: 1 } ||
            restored.HitTest(page.Id, 71, 74)?.Id != text.Id ||
            restored.Assets.Single().Sha256 != original.Sha256 ||
            !NotesSdk.ExportPageText(restored, page.Id).Contains("- [x] 前台已收到清单", StringComparison.Ordinal))
            throw new InvalidDataException("The reopened workspace did not retain its layout, links, and search positions.");
        Console.WriteLine("NOTES_WORKSPACE_OK");
        return 0;
    }
}
