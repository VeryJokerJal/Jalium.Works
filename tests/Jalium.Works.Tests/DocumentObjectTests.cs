using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using static Jalium.Works.Sdk.WorksObjectEdit;

namespace Jalium.Works.Tests;

public sealed class DocumentObjectTests
{
    [Fact]
    public async Task WordBatchCanInsertAndEditBodyAndTableParagraphsWithoutFlatteningOtherRuns()
    {
        var title = new TextParagraph(Guid.NewGuid(), [new("North ", new(Bold: true)), new("2024", new(Italic: true))]);
        var empty = TextParagraph.Create();
        var cell = new TextTableCell(Guid.NewGuid(), [TextParagraph.Create("pending")]);
        var table = new TextTable(Guid.NewGuid(), title.Id, [200], [new(Guid.NewGuid(), [cell])]);
        var text = new TextDocument(Guid.NewGuid(), [title, empty], new PageSetup()) { Tables = [table] };
        await using var session = WorksSdk.FromDocument(text);
        var objects = session.GetObjects();
        var page = objects.Read(WorksObjectKind.Paragraph, limit: 1);
        Assert.Equal(1, page.NextOffset);
        var first = Assert.Single(page.Items);
        var last = Assert.Single(objects.Read(WorksObjectKind.Paragraph, offset: page.NextOffset!.Value).Items);
        var nested = Assert.Single(objects.Read(WorksObjectKind.TableParagraph, table.Id, "PEND").Items);
        Assert.Equal(new CellAddress(0, 0), nested.Key.Address);
        Assert.Equal(cell.Paragraphs[0].Id, nested.Key.Id);
        var plan = session.PrepareObjects(objects,
            [ReplaceRange(first, 0, 5, "Southwest"), ReplaceRange(first, 6, 4, "2026"), SetText(last, "Done"), SetText(nested, "approved")],
            Guid.NewGuid(), "proof");
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.Equal("North 2024", first.Text);
        var result = session.ApplyObjects(plan);
        Assert.True(result.Changed);
        Assert.Equal(1, result.Revision);
        Assert.Equal(result, session.ApplyObjects(plan));
        var edited = (TextDocument)session.GetSnapshot().Document;
        Assert.Equal("Southwest 2026", edited.Paragraphs[0].Text);
        Assert.True(edited.Paragraphs[0].Runs[0].Format.Bold);
        Assert.True(edited.Paragraphs[0].Runs[^1].Format.Italic);
        Assert.Equal("Done", edited.Paragraphs[1].Text);
        Assert.Equal("approved", Assert.Single(session.GetObjects().Read(WorksObjectKind.TableParagraph).Items).Text);
        Assert.Equal("North 2024", first.Text);
        Assert.True(session.Undo());
        Assert.Equal("pending", Assert.Single(session.GetObjects().Read(WorksObjectKind.TableParagraph).Items).Text);
        Assert.False(session.Undo());
        Assert.True(session.Redo());
    }

    [Fact]
    public async Task TextTrackingAndProtectionRemainAuthoritativeForSemanticEdits()
    {
        var p = TextParagraph.Create("draft");
        var text = new TextDocument(Guid.NewGuid(), [p], new()) { TrackTextRevisions = true };
        await using var session = WorksSdk.FromDocument(text);
        var objects = session.GetObjects();
        session.ApplyObjects(session.PrepareObjects(objects, [ReplaceRange(objects.Read().Items[0], 5, 0, "!")], Guid.NewGuid(), "Ada"));
        var edited = (TextDocument)session.GetSnapshot().Document;
        Assert.Equal("draft!", edited.Paragraphs[0].Text);
        Assert.Equal("Ada", Assert.Single(edited.Revisions).Author);
        await using var locked = WorksSdk.FromDocument(text with { EditingProtection = new(TextEditingMode.ReadOnly) });
        var restricted = locked.GetObjects();
        Assert.Throws<WorksSdkException>(() => locked.PrepareObjects(restricted, [SetText(restricted.Read().Items[0], "x")], Guid.NewGuid(), "Ada"));
        Assert.Equal(0, locked.GetSnapshot().Revision);
    }

    [Fact]
    public async Task ExcelUsesTypedLiteralsAndChecksAllSheetsBeforePublishingOneEvent()
    {
        var sheet = Worksheet.Create("Data");
        var other = Worksheet.Create("Totals");
        sheet = sheet with { Cells = sheet.Cells.Add(new(0, 0), new("old", Style: new(Bold: true))) };
        await using var session = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet, other]));
        var view = session.GetObjects();
        var cells = view.ReadCells(sheet.Id, new(new(0, 0), new(0, 2)));
        var total = Assert.Single(view.ReadCells(other.Id, new(default, default)));
        Assert.Equal("Blank", total.Role);
        var batch = session.PrepareObjects(view, [SetText(cells[0], "=1+2"), SetNumber(cells[1], 21),
            SetBoolean(cells[2], true), SetFormula(total, "=Data!B1*2")], Guid.NewGuid(), "example");
        var result = session.ApplyObjects(batch);
        Assert.Equal(2, result.Targets.Length);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var events = session.SubscribeChanges(0, deadline.Token).GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        Assert.Equal("Objects", events.Current.Origin);
        Assert.Equal(result.Targets, events.Current.Targets);
        var book = (WorkbookDocument)session.GetSnapshot().Document;
        var calc = new WorkbookCalculation(book);
        Assert.Equal(FormulaValue.String("=1+2"), calc.Value(sheet.Id, default));
        Assert.Equal(FormulaValue.Boolean(true), calc.Value(sheet.Id, new(0, 2)));
        Assert.Equal(42, calc.Value(other.Id, default).Number);
        Assert.True(book.Sheets[0].Cells[default].Style!.Bold);
        Assert.True(session.Undo());
        Assert.True(await events.MoveNextAsync());
        Assert.Equal("Undo", events.Current.Origin);
        Assert.Equal("old", session.GetObjects().ReadCells(sheet.Id, new(default, default))[0].Text);
        Assert.False(session.Undo());
        Assert.True(session.Redo());
        view = session.GetObjects();
        session.ApplyObjects(session.PrepareObjects(view,
            [RenameSheet(view.Read(WorksObjectKind.Worksheet).Items[0], "Results"),
             ClearCell(view.ReadCells(sheet.Id, new(default, default))[0])], Guid.NewGuid(), "example"));
        var renamed = (WorkbookDocument)session.GetSnapshot().Document;
        Assert.Equal("Results", renamed.Sheets[0].Name);
        Assert.True(renamed.Sheets[0].Cells[default].Style!.Bold);
        Assert.Equal(42, new WorkbookCalculation(renamed).Value(other.Id, default).Number);
    }

    [Fact]
    public async Task ProtectedFormulasAreRedactedAndInvalidPlansAreAtomic()
    {
        var sheet = Worksheet.Create("Data") with { Protection = new(), Cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), new("1", Style: new() { Locked = false }))
            .Add(new(0, 1), new("=1+1", Style: new() { HiddenFormula = true })) };
        await using var session = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var view = session.GetObjects();
        var cells = view.Read(WorksObjectKind.Cell).Items;
        Assert.Equal("", cells[1].Text);
        Assert.True(cells[1].IsRestricted);
        Assert.Empty(view.Read(search: "=1+1").Items);
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() => session.PrepareObjects(view,
            [SetNumber(cells[0], 2), SetNumber(cells[1], 3)], Guid.NewGuid(), "example")).Diagnostic.Code);
        Assert.Throws<WorksSdkException>(() => session.PrepareObjects(view, [SetFormula(cells[0], "1+1")], Guid.NewGuid(), "test"));
        Assert.Throws<WorksSdkException>(() => session.PrepareObjects(view, [SetNumber(cells[0], 4), SetNumber(cells[0], 5)], Guid.NewGuid(), "test"));
        Assert.Throws<WorksSdkException>(() => session.PrepareObjects(view, [SetNumber(cells[0], 4), RenameSheet(view.Read().Items[0], "Bad/Name")], Guid.NewGuid(), "test"));
        Assert.Equal(0, session.GetSnapshot().Revision);
        Assert.Equal("1", session.GetObjects().Read(WorksObjectKind.Cell).Items[0].Text);
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task PowerPointEditsNestedTextTableAndNotesInOneHistoryStep()
    {
        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(0, 0, 120, 40))
            .WithRichText(new([new([new("Before", new(Bold: true))])]));
        var sibling = new SlideObject(Guid.NewGuid(), SlideObjectKind.Rectangle, new(0, 50, 80, 20));
        var group = new SlideObject(Guid.NewGuid(), SlideObjectKind.Group, new(10, 10, 200, 120))
            { Group = new("Cluster", new(0, 0, 200, 120), [shape, sibling]) };
        var table = new SlideTable([120, 120], [new(42, [new("A"), new("B")])]);
        var grid = new SlideObject(Guid.NewGuid(), SlideObjectKind.Table, new(250, 100, 240, 42)) { Table = table };
        var slide = DocumentFactory.CreateSlide() with { Objects = [group, grid], Notes = "Notes" };
        await using var session = WorksSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide, DocumentFactory.CreateSlide()]));
        var objects = session.GetObjects();
        var title = Assert.Single(objects.Read(WorksObjectKind.SlideElement, slide.Id, "Before").Items);
        var cell = objects.Read(WorksObjectKind.SlideTableCell, slide.Id).Items[1];
        var notes = Assert.Single(objects.Read(WorksObjectKind.SlideNotes, slide.Id).Items);
        var first = objects.Read(WorksObjectKind.Slide).Items[0];
        var batch = session.PrepareObjects(objects, [SetText(title, "After"), SetText(cell, "C"), SetText(notes, "Speaker"),
            SetSlideHidden(first, true)], Guid.NewGuid(), "demo");
        Assert.True(session.ApplyObjects(batch).Changed);
        var after = ((PresentationDocument)session.GetSnapshot().Document).Slides[0];
        Assert.True(after.Hidden);
        Assert.Equal("Speaker", after.Notes);
        Assert.Equal("C", after.Objects[1].Table!.Rows[0].Cells[1].Text);
        var child = after.Objects[0].Group!.Children[0];
        Assert.Equal("After", child.Text);
        Assert.True(child.RichText!.Paragraphs[0].Runs[0].Style?.Bold);
        Assert.True(session.Undo());
        Assert.Equal("Before", session.GetObjects().Read(WorksObjectKind.SlideElement, slide.Id).Items[1].Text);
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task OnlySameRevisionSameSessionAndSameViewCanBeEdited()
    {
        var p = TextParagraph.Create("A😀B");
        var doc = new TextDocument(Guid.NewGuid(), [p], new());
        await using var session = WorksSdk.FromDocument(doc);
        await using var other = WorksSdk.FromDocument(doc);
        Assert.Equal("OBJECT_API_VERSION", Assert.Throws<WorksSdkException>(() => session.GetObjects(apiVersion: 2)).Diagnostic.Code);
        var view = session.GetObjects();
        var target = Assert.Single(view.Read().Items);
        WorksObjectBatch Prepare(params WorksObjectEdit[] edits) => session.PrepareObjects(view, [.. edits], Guid.NewGuid(), "test");
        Assert.Throws<WorksSdkException>(() => Prepare(SetText(other.GetObjects().Read().Items[0], "foreign")));
        Assert.Throws<WorksSdkException>(() => Prepare(SetText(session.GetObjects().Read().Items[0], "different view")));
        Assert.Throws<WorksSdkException>(() => Prepare(ReplaceRange(target, 2, 1, "split")));
        Assert.Equal("INVALID_ARGUMENT", Assert.Throws<WorksSdkException>(() => Prepare(SetText(target, "bad\0text"))).Diagnostic.Code);
        Assert.Throws<WorksSdkException>(() => Prepare(ReplaceRange(target, 0, 3, "X"), ReplaceRange(target, 1, 2, "Y")));
        Assert.Throws<WorksSdkException>(() => Prepare(SetText(target, "X"), ReplaceRange(target, 0, 1, "Y")));
        Assert.Throws<WorksSdkException>(() => view.Read(limit: 257));
        Assert.ThrowsAny<OperationCanceledException>(() => view.Read(cancellationToken: new(true)));
        var batch = Prepare(SetText(target, "ok"));
        var stale = Prepare(SetText(target, "old"));
        Assert.Throws<WorksSdkException>(() => other.ApplyObjects(batch));
        Assert.True(session.ApplyObjects(batch).Changed);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() => session.ApplyObjects(stale)).Diagnostic.Code);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() => Prepare(SetText(target, "retry"))).Diagnostic.Code);
        Assert.Equal("A😀B", session.GetObjects(0).Read().Items[0].Text);
        Assert.Equal("ok", session.GetObjects().Read().Items[0].Text);
        await session.DisposeAsync();
        Assert.Equal("SESSION_CLOSED", Assert.Throws<WorksSdkException>(() => session.ApplyObjects(batch)).Diagnostic.Code);
    }

    [Fact]
    public async Task OutOfOrderEditorNotificationsCannotSkipAnEarlierRevisionOrAttributeItToAnotherActor()
    {
        var engine = DocumentSession.Create(DocumentKind.Workbook);
        var sheet = ((WorkbookDocument)engine.Snapshot.Document).Sheets[0];
        using var release = new ManualResetEventSlim(false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.Changed += (_, snapshot) =>
        {
            if (snapshot.Revision != 1) return;
            started.TrySetResult();
            release.Wait(deadline.Token);
        };
        await using var session = new WorksSession(engine);
        await using var events = session.SubscribeChanges(0, deadline.Token).GetAsyncEnumerator();
        var first = Task.Run(() => engine.Execute(new SetCells(sheet.Id,
            ImmutableDictionary<CellAddress, Cell?>.Empty.Add(new(0, 0), new("1"))), "Desktop"));
        Task<bool> pending;
        try
        {
            await started.Task.WaitAsync(deadline.Token);
            var view = session.GetObjects();
            var cell = Assert.Single(view.ReadCells(sheet.Id, new(new(1, 0), new(1, 0))));
            session.ApplyObjects(session.PrepareObjects(view, [SetNumber(cell, 5)], Guid.NewGuid(), "test"));
            pending = events.MoveNextAsync().AsTask();
            Assert.False(pending.IsCompleted);
        }
        finally { release.Set(); }
        await first;
        Assert.True(await pending);
        Assert.Equal(1, events.Current.Revision);
        Assert.Equal("Desktop", events.Current.Origin);
        Assert.Equal(sheet.Id, Assert.Single(events.Current.Targets));
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(2, events.Current.Revision);
        Assert.Equal("Objects", events.Current.Origin);
    }
}
