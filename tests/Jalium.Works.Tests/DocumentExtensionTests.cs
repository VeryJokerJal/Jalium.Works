using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;
using Access = Jalium.Works.Sdk.WorksObjectPermissions;

namespace Jalium.Works.Tests;

public sealed class DocumentExtensionTests
{
    private static WorksExtensionManifest Manifest(Access permissions = Access.Read | Access.WriteValues) =>
        new("sample.budget", "预算核对", new(1, 0), WorksObjectSnapshot.ApiVersion, DocumentKind.Workbook,
            [Format.Works, Format.Xlsx], true, [WorksObjectKind.Cell], permissions);

    private static WorksSession Book()
    {
        var first = Worksheet.Create("Input") with { Cells = ImmutableDictionary<CellAddress, Cell>.Empty
            .Add(new(0, 0), new("12")).Add(new(1, 0), new("=A1*2")) };
        var hidden = Worksheet.Create("Hidden") with { Visibility = WorksheetVisibility.VeryHidden,
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty.Add(default, new("Private")) };
        return WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [first, hidden]));
    }

    private static Task<WorksExtensionProposal> Update(WorksObjectSnapshot view, CancellationToken token) =>
        Task.FromResult(new WorksExtensionProposal("Change A1", [WorksObjectEdit.SetNumber(view.Read().Items[0], 21)]));

    [Fact]
    public async Task IncompatibleManifestsFailWithoutCallingCodeAndDoNotPreventLaterRegistration()
    {
        await using var session = Book();
        int called = 0;
        Task<WorksExtensionProposal> Count(WorksObjectSnapshot view, CancellationToken token)
        {
            called++;
            return Update(view, token);
        }
        Assert.Equal("OBJECT_API_VERSION", Assert.Throws<WorksSdkException>(() => session.RegisterExtension(
            Manifest() with { ObjectApiVersion = 99 }, Count, Access.All)).Diagnostic.Code);
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() => session.RegisterExtension(Manifest(), Count, Access.Read)).Diagnostic.Code);
        Assert.Throws<WorksSdkException>(() => session.RegisterExtension(Manifest() with { Id = "bad id" }, Count, Access.All));
        Assert.Throws<WorksSdkException>(() => session.RegisterExtension(Manifest() with { Objects = [WorksObjectKind.Slide] }, Count, Access.All));
        Assert.Throws<WorksSdkException>(() => session.RegisterExtension(Manifest() with { AcceptNewDocuments = false }, Count, Access.All));
        Assert.Throws<WorksSdkException>(() => session.RegisterExtension(Manifest(), Count, Access.All, new(TimeSpan.Zero)));
        Assert.Equal(0, called);
        using var valid = session.RegisterExtension(Manifest(), Count, Access.All);
        var preview = await valid.PreviewAsync(Guid.NewGuid(), "reviewer");
        Assert.Equal(1, called);
        Assert.Equal(0, session.GetSnapshot().Revision);
        var batch = Assert.IsType<WorksObjectBatch>(preview.Batch);
        var result = session.ApplyObjects(batch);
        for (int i = 0; i < 100; i++) Assert.Equal(result, session.ApplyObjects(batch));
        Assert.Equal(1, session.GetSnapshot().Revision);
        Assert.Equal("21", session.GetObjects().Read(WorksObjectKind.Cell).Items[0].Text);
        await using var events = session.SubscribeChanges(0).GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        Assert.Equal("Extension/sample.budget", events.Current.Origin);
        Assert.True(session.Undo());
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task ExtensionReceivesOnlyRequestedKindsAndPermissionsEvenIfTheHostGrantedMore()
    {
        await using var session = Book();
        var hidden = session.GetObjects().Read(WorksObjectKind.Worksheet).Items[1].Key.Id;
        using var reader = session.RegisterExtension(Manifest(Access.Read), (view, _) =>
        {
            var cells = view.Read();
            Assert.Equal(2, cells.Items.Length);
            Assert.All(cells.Items, item => Assert.Equal(WorksObjectKind.Cell, item.Kind));
            Assert.DoesNotContain(cells.Items, item => item.Text == "Private");
            Assert.Equal("", cells.Items[1].Text);
            Assert.True(cells.Items[1].IsRestricted);
            Assert.Throws<WorksSdkException>(() => view.Read(WorksObjectKind.Worksheet));
            Assert.Throws<WorksSdkException>(() => view.ReadCells(hidden, new(default, default)));
            return Task.FromResult(new WorksExtensionProposal("Only inspected", []));
        }, Access.All);
        Assert.Null((await reader.PreviewAsync(Guid.NewGuid(), "test")).Batch);
        using var wrong = session.RegisterExtension(Manifest(Access.Read), Update, Access.All);
        Assert.Equal("PERMISSION_DENIED", (await Assert.ThrowsAsync<WorksSdkException>(
            () => wrong.PreviewAsync(Guid.NewGuid(), "test"))).Diagnostic.Code);
        using var valuesOnly = session.RegisterExtension(Manifest(), (view, _) => Task.FromResult(
            new WorksExtensionProposal("Cannot insert formulas", [WorksObjectEdit.SetFormula(view.Read().Items[0], "=2")])), Access.All);
        Assert.Equal("PERMISSION_DENIED", (await Assert.ThrowsAsync<WorksSdkException>(
            () => valuesOnly.PreviewAsync(Guid.NewGuid(), "test"))).Diagnostic.Code);
        using var formulas = session.RegisterExtension(Manifest(Access.Read | Access.ReadFormulas | Access.WriteValues), (view, _) =>
        {
            var formula = view.Read().Items[1];
            Assert.Equal("=A1*2", formula.Text);
            return Task.FromResult(new WorksExtensionProposal("Cannot overwrite formulas", [WorksObjectEdit.ClearCell(formula)]));
        }, Access.All);
        Assert.Equal("PERMISSION_DENIED", (await Assert.ThrowsAsync<WorksSdkException>(
            () => formulas.PreviewAsync(Guid.NewGuid(), "test"))).Diagnostic.Code);
        Assert.Equal(0, session.GetSnapshot().Revision);
    }

    [Fact]
    public async Task HiddenRowsColumnsAndFiltersAreExcludedFromBothAccessPaths()
    {
        var sheet = Worksheet.Create("Budget") with
        {
            ManuallyHiddenRows = [3], ManuallyHiddenColumns = [1],
            AutoFilter = new(new(default, new(2, 0)), [new(0, new WorksheetValueFilter(["Ａ１"]))]),
            Cells = ImmutableDictionary<CellAddress, Cell>.Empty
                .Add(default, new("Code")).Add(new(1, 0), new("Ａ１")).Add(new(2, 0), new("Ｂ２"))
                .Add(new(3, 0), new("Ｃ３")).Add(new(0, 1), new("Ｄ４"))
        };
        await using var session = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        var host = session.GetObjects();
        Assert.Equal(3, host.Read(WorksObjectKind.Cell).Items.Count(cell => cell.IsHidden));
        using var reader = session.RegisterExtension(Manifest(Access.Read), (view, _) =>
        {
            Assert.Equal(["Code", "Ａ１"], view.EnumerateObjects().Select(cell => cell.Text));
            foreach (var address in new CellAddress[] { new(2, 0), new(3, 0), new(0, 1) })
                Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(
                    () => view.ReadCells(sheet.Id, new(default, address))).Diagnostic.Code);
            return Task.FromResult(new WorksExtensionProposal("checked", []));
        }, Access.All);
        Assert.Null((await reader.PreviewAsync(Guid.NewGuid(), "reviewer")).Batch);
        using var width = WorksTextWidthExtension.Register(session);
        var change = (await width.PreviewAsync(Guid.NewGuid(), "reviewer")).Batch!;
        Assert.Equal("A1", Assert.Single(change.Changes).Value);
        session.ApplyObjects(change);
        Assert.Equal(["Code", "Ｄ４", "A1", "Ｂ２", "Ｃ３"],
            session.GetObjects().EnumerateObjects(WorksObjectKind.Cell).Select(c => c.Text));
        Assert.True(session.Undo());
    }

    [Fact]
    public async Task ReturnedViewExpiresAndCannotBypassHostReview()
    {
        await using var session = Book();
        WorksObjectSnapshot? saved = null;
        using var registration = session.RegisterExtension(Manifest(), (view, token) =>
        {
            saved = view;
            return Update(view, token);
        }, Access.All);
        var preview = await registration.PreviewAsync(Guid.NewGuid(), "reviewer");
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() => saved!.Read()).Diagnostic.Code);
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() =>
            session.PrepareObjects(saved!, preview.Batch!.Changes, Guid.NewGuid(), "other")).Diagnostic.Code);
        Assert.True(session.ApplyObjects(preview.Batch!).Changed);
    }

    [Fact]
    public async Task ExtensionCancellationCallbacksCannotBreakRevocationOrTheNextTask()
    {
        await using var session = Book();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = session.RegisterExtension(Manifest(), async (view, token) =>
        {
            var wait = Task.Delay(Timeout.Infinite, token);
            using var callback = token.Register(() =>
            {
                called.TrySetResult();
                throw new FormatException("bad extension cleanup");
            });
            entered.TrySetResult();
            await wait;
            return await Update(view, token);
        }, Access.All);
        var pending = registration.PreviewAsync(Guid.NewGuid(), "reviewer");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        registration.Dispose();
        await called.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("PERMISSION_DENIED", (await Assert.ThrowsAsync<WorksSdkException>(() => pending)).Diagnostic.Code);
        using var next = session.RegisterExtension(Manifest(), Update, Access.All);
        Assert.True(session.ApplyObjects((await next.PreviewAsync(Guid.NewGuid(), "reviewer")).Batch!).Changed);
    }

    [Fact]
    public async Task SaveToANewFormatMustNotCarryOverAnIncompatibleGrant()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.jwork");
        try
        {
            await using var session = Book();
            using var registration = session.RegisterExtension(Manifest() with { Formats = [Format.Xlsx] }, Update, Access.All);
            var preview = await registration.PreviewAsync(Guid.NewGuid(), "reviewer");
            await session.SaveAsync(path);
            Assert.Equal(Format.Works, session.SourceFormat);
            Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() => session.ApplyObjects(preview.Batch!)).Diagnostic.Code);
            Assert.Equal("PERMISSION_DENIED", (await Assert.ThrowsAsync<WorksSdkException>(
                () => registration.PreviewAsync(Guid.NewGuid(), "reviewer"))).Diagnostic.Code);
            Assert.False(session.Undo());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task WidthConversionKeepsRichFormattingAcrossCellAndSlideRuns()
    {
        var cell = new Cell("").WithRichText(new([new("Ａ", new(Bold: true)), new("１２", new(Italic: true))]));
        var sheet = Worksheet.Create("Budget");
        sheet = sheet with { Cells = sheet.Cells.Add(default, cell) };
        await using var excel = WorksSdk.FromDocument(new WorkbookDocument(Guid.NewGuid(), [sheet]));
        using var cells = WorksTextWidthExtension.Register(excel);
        excel.ApplyObjects((await cells.PreviewAsync(Guid.NewGuid(), "user")).Batch!);
        var updated = ((WorkbookDocument)excel.GetSnapshot().Document).Sheets[0].Cells[default];
        Assert.Equal("A12", updated.Input);
        Assert.Equal(cell.RichText!.Runs.Select(run => run.Style), updated.RichText!.Runs.Select(run => run.Style));

        var shape = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new(0, 0, 150, 90))
            .WithRichText(new([new([new("Ａ", new(Bold: true)), new("１２", new(Italic: true))]), new([new("Ｚ")])]));
        var slide = DocumentFactory.CreateSlide() with { Objects = [shape] };
        await using var deck = WorksSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [slide]));
        using var slides = WorksTextWidthExtension.Register(deck);
        deck.ApplyObjects((await slides.PreviewAsync(Guid.NewGuid(), "user")).Batch!);
        var result = ((PresentationDocument)deck.GetSnapshot().Document).Slides[0].Objects[0];
        Assert.Equal("A12\nZ", result.Text);
        Assert.Equal(shape.RichText!.Paragraphs[0].Runs.Select(run => run.Style),
            result.RichText!.Paragraphs[0].Runs.Select(run => run.Style));
    }

    [Fact]
    public async Task WidthConversionKeepsRunBoundariesAndSkipsPunctuationAndHiddenSlides()
    {
        var p = new TextParagraph(Guid.NewGuid(), [new("项目 Ａ", new(Bold: true)), new("１１，ｚ", new(Italic: true))]);
        var mixed = new TextParagraph(Guid.NewGuid(), [new("公开 Ｂ"), new("密文 Ｃ", new() { Hidden = true })]);
        await using var text = WorksSdk.FromDocument(new TextDocument(Guid.NewGuid(), [p, mixed], new()));
        Assert.True(text.GetObjects().Read().Items[1].IsHidden);
        using var word = WorksTextWidthExtension.Register(text);
        var preview = await word.PreviewAsync(Guid.NewGuid(), "user");
        Assert.All(preview.Batch!.Changes, edit => Assert.Equal(p.Id, edit.Target.Key.Id));
        text.ApplyObjects(preview.Batch!);
        var after = ((TextDocument)text.GetSnapshot().Document).Paragraphs[0];
        Assert.Equal("项目 A11，z", after.Text);
        Assert.Equal("项目 A", string.Concat(after.Runs.Where(r => r.Format.Bold).Select(r => r.Text)));
        Assert.Equal("11，z", string.Concat(after.Runs.Where(r => r.Format.Italic).Select(r => r.Text)));
        Assert.True(text.Undo());
        Assert.Equal(p.Text, text.GetObjects().Read().Items[0].Text);

        var visible = DocumentFactory.CreateSlide() with { Notes = "备注 ｂ１　！" };
        var hidden = DocumentFactory.CreateSlide() with { Notes = "私密 Ｃ２", Hidden = true };
        await using var deck = WorksSdk.FromDocument(new PresentationDocument(Guid.NewGuid(), [visible, hidden]));
        using var slides = WorksTextWidthExtension.Register(deck);
        var plan = (await slides.PreviewAsync(Guid.NewGuid(), "user")).Batch!;
        Assert.Equal("备注 b1　！", Assert.Single(plan.Changes).Value);
        deck.ApplyObjects(plan);
        Assert.Equal(["备注 b1　！", "私密 Ｃ２"], deck.GetObjects().EnumerateObjects(WorksObjectKind.SlideNotes).Select(n => n.Text));
        Assert.True(deck.Undo());
    }

    [Fact]
    public async Task RevokingAnExtensionAlsoRevokesPreviouslyIssuedPreviews()
    {
        await using var session = Book();
        using var registration = session.RegisterExtension(Manifest(), Update, Access.All);
        var preview = await registration.PreviewAsync(Guid.NewGuid(), "reviewer");
        registration.Dispose();
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() => session.ApplyObjects(preview.Batch!)).Diagnostic.Code);
        await Assert.ThrowsAsync<WorksSdkException>(() => registration.PreviewAsync(Guid.NewGuid(), "reviewer"));
        Assert.Equal(0, session.GetSnapshot().Revision);
    }

    [Fact]
    public async Task FailureAndOutputBudgetsDoNotAffectSubsequentTasks()
    {
        await using var session = Book();
        using var failed = session.RegisterExtension(Manifest(), (_, _) => throw new FormatException("sample"), Access.All);
        Assert.Equal("EXTENSION_FAILED", (await Assert.ThrowsAsync<WorksSdkException>(
            () => failed.PreviewAsync(Guid.NewGuid(), "test"))).Diagnostic.Code);
        using var limited = session.RegisterExtension(Manifest(), Update, Access.All, new(TimeSpan.FromSeconds(5), MaxCharacters: 1));
        Assert.Equal("EXTENSION_INVALID_RESULT", (await Assert.ThrowsAsync<WorksSdkException>(
            () => limited.PreviewAsync(Guid.NewGuid(), "test"))).Diagnostic.Code);
        using var valid = session.RegisterExtension(Manifest(), Update, Access.All);
        var proposal = await valid.PreviewAsync(Guid.NewGuid(), "test");
        Assert.True(session.ApplyObjects(proposal.Batch!).Changed);
        Assert.True(session.Undo());
        Assert.False(session.Undo());
    }

    [Fact]
    public async Task UncooperativeExtensionCannotHoldSessionOpenOrWriteAfterTimeout()
    {
        await using var session = Book();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = session.RegisterExtension(Manifest(), async (view, _) =>
        {
            var update = await Update(view, default);
            await release.Task;
            exited.TrySetResult();
            return update;
        }, Access.All, new(TimeSpan.FromMilliseconds(500)));
        try
        {
            var error = await Assert.ThrowsAsync<WorksSdkException>(() => registration.PreviewAsync(Guid.NewGuid(), "test"));
            Assert.Equal("EXTENSION_TIMEOUT", error.Diagnostic.Code);
            Assert.Equal("EXTENSION_BUSY", (await Assert.ThrowsAsync<WorksSdkException>(
                () => registration.PreviewAsync(Guid.NewGuid(), "test"))).Diagnostic.Code);
            Assert.Equal(0, session.GetSnapshot().Revision);
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.TrySetResult(); }
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(WorksSessionState.Closed, session.State);
    }

    [Fact]
    public async Task ClosingSessionCancelsActiveWorkAndCallerCancellationCannotBeReportedAsSuccess()
    {
        await using var session = Book();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = session.RegisterExtension(Manifest(), async (view, token) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return await Update(view, token);
        }, Access.All);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registration.PreviewAsync(Guid.NewGuid(), "test", new(true)));
        var pending = registration.PreviewAsync(Guid.NewGuid(), "test");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }
}
