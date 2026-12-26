using Jalium.Works.Notes;

namespace Jalium.Works.Tests;

public sealed class NotesTableTests
{
    [Fact]
    public void QuotedSpreadsheetPasteExpandsTheTableAndCreatesARestorableCheckpoint()
    {
        using var session = NotesSdk.Create();
        var table = new NotesObject(Guid.NewGuid(), session.Snapshot.Nodes.Last().Id,
            new(5, 5, 360, 210), new NotesTable([["编号", "说明"], ["旧值", ""]]));
        session.Apply(0, new SetNotesObject(table));
        var edited = session.Apply(1, new PasteNotesTable(table.Id, 1, 0, "001\t\"A\tB\"\r\n002\t\"跨\n行\"\t完成\r\n"));
        var rows = Assert.IsType<NotesTable>(edited.Objects.Single().Content).Rows;
        Assert.Equal(3, rows.Length);
        Assert.All(rows, row => Assert.Equal(3, row.Length));
        Assert.Equal("A\tB", rows[1][1]);
        Assert.Equal("跨\n行", rows[2][1]);
        Assert.Equal("完成", rows[2][2]);
        var backup = Assert.Single(edited.History);
        var restored = session.Apply(2, new RestoreNotesPageVersion(backup.Id));
        Assert.Equal(table, Assert.Single(restored.Objects));
    }

    [Fact]
    public void InvalidIntermediateTablesCannotBeResizedOrUsedForPaste()
    {
        using var session = NotesSdk.Create();
        var before = session.Snapshot;
        var item = new NotesObject(Guid.NewGuid(), before.Nodes.Last().Id,
            new(50, 55, 300, 120), new NotesTable([]));
        foreach (var invalid in new[] { new NotesTable(default), new NotesTable([]), new NotesTable([["A"], []]) })
        {
            var set = new SetNotesObject(item with { Content = invalid });
            Assert.Throws<InvalidDataException>(() => session.Apply(0, set, new ChangeNotesTable(item.Id, NotesTableAxis.Row, 0)));
            Assert.Throws<InvalidDataException>(() => session.Apply(0, set, new PasteNotesTable(item.Id, 0, 0, "A")));
            Assert.Same(before, session.Snapshot);
        }
    }

    [Fact]
    public void StructuralChangesRespectBoundsAndLeaveTheWholePageIntactOnFailure()
    {
        using var session = NotesSdk.Create();
        var item = new NotesObject(Guid.NewGuid(), session.Snapshot.Nodes.Last().Id,
            new(50, 55, 300, 120), new NotesTable([["A"]]));
        session.Apply(0, new SetNotesObject(item));
        var two = session.Apply(1, new ChangeNotesTable(item.Id, NotesTableAxis.Column, 1),
            new ChangeNotesTable(item.Id, NotesTableAxis.Row, 0));
        Assert.Empty(two.History);
        Assert.Equal("A", Assert.IsType<NotesTable>(two.Objects[0].Content).Rows[1][0]);
        Assert.Throws<InvalidDataException>(() => session.Apply(2,
            new ChangeNotesTable(item.Id, NotesTableAxis.Column, 0),
            new PasteNotesTable(item.Id, 0, 0, new string('\t', 17))));
        Assert.Same(two, session.Snapshot);
        var single = session.Apply(2, new ChangeNotesTable(item.Id, NotesTableAxis.Column, 0, true),
            new ChangeNotesTable(item.Id, NotesTableAxis.Row, 0, true));
        Assert.Single(single.History);
        Assert.Throws<InvalidOperationException>(() => session.Apply(3, new ChangeNotesTable(item.Id, NotesTableAxis.Row, 0, true)));
        Assert.Same(single, session.Snapshot);
        var trash = session.Apply(3, new TrashNotesPage(item.PageId));
        Assert.Throws<InvalidOperationException>(() => session.Apply(trash.Revision, new PasteNotesTable(item.Id, 0, 0, "later")));
    }
}
