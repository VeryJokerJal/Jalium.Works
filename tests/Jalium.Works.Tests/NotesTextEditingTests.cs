using Jalium.Works.Notes;

namespace Jalium.Works.Tests;

public sealed class NotesTextEditingTests
{
    [Fact]
    public void StructuralEditsKeepTextElementsAndFinishEmptyListRows()
    {
        var task = new NotesText([new("核对📂预算", NotesBlockKind.Task, true)]);
        var split = task.SplitBlock(0, 4);
        Assert.Equal(new NotesBlock("核对📂", NotesBlockKind.Task, true), split.Blocks[0]);
        Assert.Equal(new NotesBlock("预算", NotesBlockKind.Task), split.Blocks[1]);
        Assert.Equal(task.Blocks[0], split.JoinBlocks(0).Blocks[0]);
        Assert.True(split.ToggleTask(1).Blocks[1].Checked);
        var last = task.SplitBlock(0, task.Blocks[0].Text.Length);
        Assert.Equal(NotesBlockKind.Paragraph, last.SplitBlock(1, 0).Blocks[1].Kind);
        Assert.False(task.FormatBlock(0, NotesBlockKind.Heading).Blocks[0].Checked);
        Assert.Throws<ArgumentException>(() => task.SplitBlock(0, 3));
        Assert.Throws<ArgumentException>(() => NotesText.FromText("e\u0301").SplitBlock(0, 1));
        Assert.Throws<ArgumentException>(() => NotesText.FromText("a\r\nb").SplitBlock(0, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => task.SplitBlock(0, 1, int.MaxValue));
        Assert.Throws<InvalidOperationException>(() => NotesText.FromText("abc").ToggleTask(0));
    }

    [Fact]
    public void IdenticalLabelsNeverStealEachOthersTargets()
    {
        using var notes = NotesSdk.Create();
        var page = notes.Snapshot.Nodes.Last();
        var other = page with { Id = Guid.NewGuid(), Title = "另一页" };
        var current = notes.Apply(0, new SetNotesNode(other));
        var a = NotesSdk.CreateLink(current, new(page.Id));
        var b = NotesSdk.CreateLink(current, new(other.Id));
        var text = NotesSdk.ParseTextFragment(current, $"[资料]({a})\n[资料]({b})\n[资料](https://example.org/)");
        var edited = text.FormatBlock(0, NotesBlockKind.Heading).FormatBlock(1, NotesBlockKind.Task).ToggleTask(1);
        Assert.Equal(page.Id, edited.Blocks[0].Target!.PageId);
        Assert.Equal(other.Id, edited.Blocks[1].Target!.PageId);
        Assert.Equal("https://example.org/", edited.Blocks[2].Url);
        Assert.Throws<InvalidOperationException>(() => edited.JoinBlocks(0));
        Assert.Throws<ArgumentException>(() => edited.SetBlockLink(1, current, "file:///C:/other"));
        Assert.Throws<ArgumentException>(() => edited.SetBlockLink(1, current, "https://user@example.org/"));
        Assert.Null(edited.SetBlockLink(1, current, null).Blocks[1].Target);
        Assert.Equal(other.Id, edited.SetBlockLink(2, current, b).Blocks[2].Target!.PageId);
        Assert.Null(edited.SetBlockLink(2, current, a).Blocks[2].Url);
    }

    [Fact]
    public void StructuredPastePreservesTheEdgesAndLiteralCode()
    {
        using var notes = NotesSdk.Create();
        var source = NotesText.FromText("周一 / 周五");
        var insert = NotesSdk.ParseTextFragment(notes.Snapshot,
            "发货\r\n- [x] 签收\r\n22. 对账\n~~~\n# 商品\n[价格](x)\n~~~\n请款");
        var result = source.PasteBlocks(0, 2, 3, insert);
        Assert.Equal(5, result.Blocks.Length);
        Assert.Equal("周一发货", result.Blocks[0].Text);
        Assert.Equal(new NotesBlock("签收", NotesBlockKind.Task, true), result.Blocks[1]);
        Assert.Equal(NotesBlockKind.Numbered, result.Blocks[2].Kind);
        Assert.Equal(new NotesBlock("# 商品\n[价格](x)", NotesBlockKind.Code), result.Blocks[3]);
        Assert.Equal("请款周五", result.Blocks[4].Text);
        var updated = result.PasteBlocks(1, 1, 0, NotesText.FromText("到"));
        Assert.Equal(new NotesBlock("签到收", NotesBlockKind.Task, true), updated.Blocks[1]);
        Assert.Equal("~~~\n未结束", NotesSdk.ParseTextFragment(notes.Snapshot, "~~~\n未结束").Blocks.Single().Text);
        Assert.Throws<InvalidDataException>(() => NotesSdk.ParseTextFragment(notes.Snapshot, new string('\n', 1024)));
        Assert.Throws<InvalidDataException>(() => NotesSdk.ParseTextFragment(notes.Snapshot, new string('中', 60_001)));
    }

    [Fact]
    public void ClipboardRepresentationsPreserveListsAndEscapeHtmlWithoutExposingSiblingCards()
    {
        using var notes = NotesSdk.Create();
        var page = notes.Snapshot.Nodes.Last().Id;
        var body = new NotesText([new("周会", NotesBlockKind.Heading), new("确认", NotesBlockKind.Numbered),
            new("通知", NotesBlockKind.Numbered), new("完成", NotesBlockKind.Task, true), new("<script>", NotesBlockKind.Code),
            new("详情", Url: "https://example.org/?a=1&b=2"), new("归档", NotesBlockKind.Numbered)]);
        var card = new NotesObject(Guid.NewGuid(), page, new(10, 10, 300, 240), body) { Tags = ["内部"] };
        var sibling = card with { Id = Guid.NewGuid(), Content = NotesText.FromText("不复制") };
        var snapshot = notes.Apply(0, new SetNotesObject(card), new SetNotesObject(sibling));
        var fragment = NotesSdk.ExportTextFragment(snapshot, card.Id);
        Assert.Contains("<ol><li>确认</li><li>通知</li></ol>", fragment.Html);
        Assert.Contains("<pre>&lt;script&gt;</pre>", fragment.Html);
        Assert.Contains("a=1&amp;b=2", fragment.Html);
        Assert.Contains("2. 通知", fragment.Text);
        Assert.Contains("1. 归档", fragment.Text);
        Assert.Contains("- [x] 完成", fragment.Text);
        Assert.DoesNotContain("不复制", fragment.Text + fragment.Html);
        Assert.DoesNotContain("内部", fragment.Text + fragment.Html);
        var removed = notes.Apply(1, new TrashNotesPage(page));
        Assert.Throws<InvalidOperationException>(() => NotesSdk.ExportTextFragment(removed, card.Id));
    }

    [Fact]
    public void ClipboardTabularFallbackRoundTripsQuotesTabsAndEmbeddedLines()
    {
        using var notes = NotesSdk.Create();
        var table = new NotesTable([["团队", "备注"], ["一\t组", "预算\"通过\"\n复核"]]);
        var original = new NotesObject(Guid.NewGuid(), notes.Snapshot.Nodes.Last().Id, new(30, 60, 330, 158), table);
        var blank = original with { Id = Guid.NewGuid(), Content = new NotesTable([[""]]) };
        var snapshot = notes.Apply(0, new SetNotesObject(original), new SetNotesObject(blank));
        var fragment = NotesSdk.ExportTextFragment(snapshot, original.Id);
        Assert.Contains("<th>团队</th>", fragment.Html);
        Assert.Contains("<br>复核", fragment.Html);
        var next = notes.Apply(1, new PasteNotesTable(blank.Id, 0, 0, fragment.Text));
        var copy = Assert.IsType<NotesTable>(next.Objects.Single(x => x.Id == blank.Id).Content);
        Assert.Equal(table.Rows[1].ToArray(), copy.Rows[1].ToArray());
    }
}
