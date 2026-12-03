using System.Collections.Immutable;
using Jalium.Works.Engine;

namespace Jalium.Works.Tests;

public sealed class SharedSynchronizationTests
{
    [Fact]
    public void PullKeepsTwoEarlierLocalUndoStepsAndTheRemoteText()
    {
        var (basis, session) = NewWord();
        Change(session, basis.Paragraphs[0].Id, "Budget", "Forecast");
        Change(session, basis.Paragraphs[0].Id, "Forecast draft", "Forecast approved");
        var local = session.Snapshot;
        session.AcknowledgeStoredSnapshot(local);
        var otherEditor = DocumentSession.FromDocument(local.Document);
        Change(otherEditor, basis.Paragraphs[1].Id, "Waiting", "Confirmed");

        var pull = session.PrepareSharedHeadUpdate(local, otherEditor.Snapshot.Document, CancellationToken.None);
        Assert.NotNull(pull);
        Assert.False(pull.HistoryTrimmed);
        Assert.True(pull.Apply());
        Assert.False(session.IsDirty);
        Assert.Equal(("Forecast approved", "Confirmed"), Text(session));

        Assert.True(session.Undo());
        Assert.Equal(("Forecast draft", "Confirmed"), Text(session));
        Assert.True(session.Undo());
        Assert.Equal(("Budget draft", "Confirmed"), Text(session));
        Assert.True(session.Redo());
        Assert.True(session.Redo());
        Assert.Equal(("Forecast approved", "Confirmed"), Text(session));
    }

    [Fact]
    public void PendingLocalEditMakesAnEarlierPullInapplicable()
    {
        var (basis, session) = NewWord();
        var peer = DocumentSession.FromDocument(basis);
        Change(peer, basis.Paragraphs[1].Id, "Waiting", "Confirmed");
        var pull = session.PrepareSharedHeadUpdate(session.Snapshot, peer.Snapshot.Document, CancellationToken.None);
        Assert.NotNull(pull);

        Change(session, basis.Paragraphs[0].Id, "Budget", "Forecast");
        Assert.False(pull.Apply());
        Assert.Null(session.PrepareSharedHeadUpdate(session.Snapshot, peer.Snapshot.Document, CancellationToken.None));
        Assert.Equal(("Forecast draft", "Waiting"), Text(session));
    }

    [Fact]
    public void CleanPullReplaysRedoAndDoesNotReverseThePeerEdit()
    {
        var (basis, session) = NewWord();
        Change(session, basis.Paragraphs[0].Id, "Budget", "Forecast");
        Assert.True(session.Undo());
        Assert.False(session.IsDirty);
        var peer = DocumentSession.FromDocument(basis);
        Change(peer, basis.Paragraphs[1].Id, "Waiting", "Confirmed");

        var pull = session.PrepareSharedHeadUpdate(session.Snapshot, peer.Snapshot.Document, CancellationToken.None);
        Assert.NotNull(pull);
        Assert.True(pull.Apply());
        Assert.False(pull.HistoryTrimmed);
        Assert.True(session.Redo());
        Assert.Equal(("Forecast draft", "Confirmed"), Text(session));
        Assert.True(session.Undo());
        Assert.Equal(("Budget draft", "Confirmed"), Text(session));
    }

    [Fact]
    public void PullKeepsWorkbookUndoOnTheOriginalRecordAfterInsertion()
    {
        var source = Worksheet.Create("Sales") with
        {
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(new(1, 0), new("Apple")).Add(new(1, 1), new("42"))
        };
        var workbook = WorkbookCoordinateHistory.Initialize(new(Guid.NewGuid(), [source]), new string('B', 64));
        var local = DocumentSession.FromDocument(workbook);
        local.AcknowledgeStoredSnapshot(local.Snapshot);
        local.Execute(EditCommand.Create(local.Snapshot, new SetCells(source.Id,
            ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(1, 1), new("56")))));
        local.AcknowledgeStoredSnapshot(local.Snapshot);
        var peer = DocumentSession.FromDocument(local.Snapshot.Document);
        peer.Execute(EditCommand.Create(peer.Snapshot, new InsertWorksheetAxis(source.Id, WorksheetAxis.Row, 1, 1)));

        var pull = local.PrepareSharedHeadUpdate(local.Snapshot, peer.Snapshot.Document, CancellationToken.None);
        Assert.NotNull(pull);
        Assert.True(pull.Apply());
        Assert.False(pull.HistoryTrimmed);
        Assert.True(local.Undo());
        var cells = ((WorkbookDocument)local.Snapshot.Document).Sheets[0].Cells;
        Assert.Equal("Apple", cells[new(2, 0)].Input);
        Assert.Equal("42", cells[new(2, 1)].Input);
        Assert.False(cells.ContainsKey(new(1, 0)));
    }

    private static (TextDocument, DocumentSession) NewWord()
    {
        var blank = (TextDocument)DocumentFactory.Create(DocumentKind.Text);
        var document = blank with { Paragraphs = [TextParagraph.Create("Budget draft"), TextParagraph.Create("Waiting")] };
        var session = DocumentSession.FromDocument(document);
        session.AcknowledgeStoredSnapshot(session.Snapshot);
        return (document, session);
    }

    private static void Change(DocumentSession session, Guid paragraph, string previous, string next) =>
        session.Execute(EditCommand.Create(session.Snapshot, new ReplaceTextRanges([new(paragraph, 0, previous, next)], "Editor", DateTimeOffset.UtcNow)));

    private static (string, string) Text(DocumentSession session)
    {
        var paragraphs = ((TextDocument)session.Snapshot.Document).Paragraphs;
        return (paragraphs[0].Text, paragraphs[1].Text);
    }
}
