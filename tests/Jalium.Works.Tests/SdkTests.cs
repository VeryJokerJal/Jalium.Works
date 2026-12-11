using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;
using WorkFormat = Jalium.Works.Engine.DocumentFormat;
using static Jalium.Works.Tests.OfficeRoundTripTests;

namespace Jalium.Works.Tests;

public sealed class SdkTests
{
    [Fact]
    public async Task TypedSdkCommandsAndCalculationUseRevisionAndCanonicalIdempotency()
    {
        await using var session = WorksSdk.Create(DocumentKind.Workbook);
        var initial = session.GetSnapshot();
        var worksheet = Assert.IsType<WorkbookDocument>(initial.Document).Sheets[0];
        var key = Guid.NewGuid();
        var a = Address("A1");
        var b = Address("B1");
        var first = new SetCells(worksheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(a, new Cell("21")).Add(b, new Cell("=A1*2")));
        var repeat = new SetCells(worksheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(b, new Cell("=A1*2")).Add(a, new Cell("21")));
        var result = session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, key, "host", [first]));
        Assert.Equal(result, session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, key, "host", [repeat])));
        Assert.Equal("IDEMPOTENCY_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, key, "host", [new SetCells(worksheet.Id, first.Values.Remove(a))]))).Diagnostic.Code);
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "host", [repeat]))).Diagnostic.Code);
        var calculation = await session.CalculateAsync(worksheet.Id, new CellRange(a, b), result.Revision);
        Assert.Equal(42, calculation.Cells[1].Value.Number);
        var original = await session.CalculateAsync(worksheet.Id, new CellRange(a, b), 0);
        Assert.All(original.Cells, value => Assert.Equal(FormulaValueKind.Blank, value.Value.Kind));
        await using var events = session.SubscribeChanges(0).GetAsyncEnumerator();
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(result.Revision, events.Current.Revision);
        Assert.Equal(worksheet.Id, Assert.Single(events.Current.Targets));
    }

    [Fact]
    public async Task StreamCopyKeepsSourceBytesAndDoesNotCommitEdits()
    {
        await using var model = WorksSdk.Create(DocumentKind.Text);
        var before = model.GetSnapshot();
        var heading = TextParagraph.Create("Plan and delivery", ParagraphRole.Title);
        model.ApplyCommands(new ApplyRequest(model.DocumentId, before.Revision, Guid.NewGuid(), "editor", [new ReplaceParagraphs([heading])]));
        using var sourceBytes = new MemoryStream();
        var written = await model.SaveCopyAsync(sourceBytes, WorkFormat.Docx);
        Assert.True(model.IsDirty);
        Assert.False(written.SourceCommitted);
        sourceBytes.Position = 0;
        await using var opened = await WorksSdk.OpenAsync(sourceBytes, new WorksOpenOptions("renamed.data"));
        Assert.True(sourceBytes.CanRead);
        Assert.False(opened.IsDirty);
        Assert.Equal(heading.Id, Assert.IsType<TextDocument>(opened.GetSnapshot().Document).Paragraphs[0].Id);
        using var copy = new MemoryStream();
        var cloned = await opened.SaveCopyAsync(copy, WorkFormat.Docx);
        Assert.Equal(written.Sha256, cloned.Sha256);
        Assert.Equal(sourceBytes.ToArray(), copy.ToArray());
    }

    [Fact]
    public async Task LayoutViewportHitTestingAndExportArePinnedToRequestedRevision()
    {
        await using var session = WorksSdk.Create(DocumentKind.Presentation);
        var initial = Assert.IsType<PresentationDocument>(session.GetSnapshot().Document);
        var title = new SlideObject(Guid.NewGuid(), SlideObjectKind.Text, new LogicalBounds(75, 85, 260, 55), "Plan", 32, Bold: true);
        var updated = initial.Slides[0] with { Objects = [title] };
        var edit = session.ApplyCommands(new ApplyRequest(session.DocumentId, 0, Guid.NewGuid(), "editor", [new SetSlides([updated])]));
        session.ApplyCommands(new ApplyRequest(session.DocumentId, edit.Revision, Guid.NewGuid(), "editor",
            [new SetSlides([updated with { Objects = [] }])]));
        var layout = await session.LayoutAsync(edit.Revision);
        Assert.Equal(edit.Revision, layout.Revision);
        Assert.Single(layout.Pages);
        var nodes = WorksLayout.HitTest(layout, 1, new LayoutPoint(80, 90));
        Assert.Equal(title.Id, nodes[0].ObjectId);
        var viewport = new LayoutRect(0, 0, 350, 220);
        var frame = WorksLayout.RenderViewport(layout, 1, viewport, 1.5);
        Assert.NotNull(frame.Paint);
        Assert.Contains(frame.VisibleNodes, node => node.Id == title.Id);
        var tree = WorksLayout.GetAccessibilityTree(layout, 1, viewport, title.Id);
        Assert.Contains(tree.Children, node => node.Id == title.Id && node.IsFocused && node.Name == "Plan");
        using var output = new MemoryStream();
        var result = await session.ExportAsync(output, "Plan", edit.Revision);
        Assert.Equal(edit.Revision, result.Revision);
        Assert.StartsWith("%PDF-", System.Text.Encoding.ASCII.GetString(output.ToArray(), 0, 5), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClosingCancelsActiveOperationAndRejectsFurtherCalls()
    {
        var session = WorksSdk.Create(DocumentKind.Text);
        using var stream = new BlockedStream();
        var output = session.SaveCopyAsync(stream, WorkFormat.Docx);
        await stream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await session.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await output);
        Assert.Equal(WorksSessionState.Closed, session.State);
        Assert.Equal("SESSION_CLOSED", Assert.Throws<WorksSdkException>(() => session.GetSnapshot()).Diagnostic.Code);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task ThrowingCancellationCallbackStillDrainsAndClosesTheSession()
    {
        var session = WorksSdk.Create(DocumentKind.Text);
        using var stream = new CloseCallbackStream(() => session.GetSnapshot());
        var timeout = TimeSpan.FromSeconds(10);
        var output = session.SaveCopyAsync(stream, WorkFormat.Docx);
        Task closing;
        try
        {
            await stream.Entered.Task.WaitAsync(timeout);
            closing = session.DisposeAsync().AsTask();
            await stream.CancellationObserved.Task.WaitAsync(timeout);
            Assert.Equal(WorksSessionState.Closing, session.State);
            Assert.False(closing.IsCompleted);
            Assert.Same(closing, session.DisposeAsync().AsTask());
        }
        finally { stream.Release.TrySetResult(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => output.WaitAsync(timeout));
        var failure = await Assert.ThrowsAsync<AggregateException>(() => closing.WaitAsync(timeout));
        var reentrant = Assert.IsType<WorksSdkException>(Assert.Single(failure.Flatten().InnerExceptions));
        Assert.Equal("SESSION_CLOSED", reentrant.Diagnostic.Code);
        Assert.Equal(WorksSessionState.Closed, session.State);
        Assert.Same(closing, session.DisposeAsync().AsTask());
        Assert.True(stream.CanWrite);
    }

    [Fact]
    public async Task CancelledOpenStopsAfterTheInFlightReadAndLeavesTheStreamOpen()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new LateReadStream();
        var timeout = TimeSpan.FromSeconds(10);
        var opening = WorksSdk.OpenAsync(stream, new WorksOpenOptions("late.txt"), cancellation.Token);
        try
        {
            await stream.Entered.Task.WaitAsync(timeout);
            cancellation.Cancel();
        }
        finally { stream.Release.TrySetResult(); }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(timeout));
        Assert.Equal(1, stream.ReadCount);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public async Task ReadOnlySessionRejectsEditingButStillReadsAndCopiesItsSource()
    {
        byte[] original = "Review draft"u8.ToArray();
        using var input = new MemoryStream(original);
        await using var session = await WorksSdk.OpenAsync(input, new WorksOpenOptions("draft.txt", ReadOnly: true));
        Assert.Equal(WorksSessionState.ReadOnly, session.State);
        var before = session.GetSnapshot();
        Assert.Equal("Review draft", Assert.Single(Assert.IsType<TextDocument>(before.Document).Paragraphs).Text);
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() =>
            session.ApplyCommands(new(session.DocumentId, before.Revision, Guid.NewGuid(), "host",
                [new ReplaceParagraphs([TextParagraph.Create("Replacement")])]))).Diagnostic.Code);
        Assert.Equal("PERMISSION_DENIED", Assert.Throws<WorksSdkException>(() => session.Undo()).Diagnostic.Code);
        Assert.Same(before, session.GetSnapshot());
        using var copy = new MemoryStream();
        await session.SaveCopyAsync(copy, WorkFormat.Text);
        Assert.Equal(original, copy.ToArray());
        await session.DisposeAsync();
        Assert.Equal(WorksSessionState.Closed, session.State);
    }

    [Fact]
    public async Task OpenUsesStructuredDiagnosticsAndDoesNotConsumeBeyondBudget()
    {
        using var file = new MemoryStream([1, 62, 15]);
        var limited = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.OpenAsync(file, new WorksOpenOptions("big.txt", MaximumBytes: 2)));
        Assert.Equal("RESOURCE_LIMIT", limited.Diagnostic.Code);
        Assert.NotEmpty(limited.Diagnostic.TraceId);
        file.Position = 0;
        var unsupported = await Assert.ThrowsAsync<WorksSdkException>(() => WorksSdk.OpenAsync(file, new WorksOpenOptions("input.bin")));
        Assert.Equal("FORMAT_UNSUPPORTED", unsupported.Diagnostic.Code);
    }

    private sealed class BlockedStream : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class CloseCallbackStream(Action callback) : MemoryStream
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var registration = cancellationToken.Register(() =>
            {
                CancellationObserved.TrySetResult();
                callback();
            });
            Entered.TrySetResult();
            await Release.Task;
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private sealed class LateReadStream() : MemoryStream("Late read"u8.ToArray())
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCount { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (++ReadCount == 1)
            {
                Entered.TrySetResult();
                await Release.Task;
            }
            return await base.ReadAsync(buffer, CancellationToken.None);
        }
    }
}
