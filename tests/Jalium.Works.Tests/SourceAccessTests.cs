using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Jalium.Works.Word;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed partial class WorkbookBoundDataConnectionTests
{
    private static readonly byte[] Dot = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=");

    private static (Guid Paragraph, Guid Picture) AddLink(WorksSession session, Uri address)
    {
        var paragraph = WordSdk.GetDocument(session).Paragraphs[0];
        WordSdk.InsertLinkedPicture(session, new(paragraph.Id, 0), address.AbsoluteUri, 64, 32);
        return (paragraph.Id, WordSdk.GetDocument(session).Paragraphs[0].Runs.Single(run => run.Picture != null).Picture!.Id);
    }

    [Fact]
    public async Task Opening_and_rendering_are_passive_and_read_only_cannot_grant_a_read()
    {
        await using var feed = new Feed((_, _) => Task.FromResult(new Reply(Dot)));
        await using var author = WordSdk.Create();
        var (paragraph, picture) = AddLink(author, feed.Address("silent.png"));
        using var file = new MemoryStream();
        await author.SaveCopyAsync(file, Format.Works);
        file.Position = 0;
        await using var reader = await WordSdk.OpenAsync(file, new WorksOpenOptions("letter.jwork", ReadOnly: true));
        int prompts = 0;
        reader.SourceAccess.AuthorizeAsync = (_, _) => { prompts++; return ValueTask.FromResult(true); };
        using var output = new MemoryStream();
        await reader.RenderPagePngAsync(output, new(PageNumber: 1, Dpi: 72));
        Assert.True(output.Length > 0);
        Assert.Empty(reader.SourceAccess.GetHistory());
        var denied = await Assert.ThrowsAsync<WorksSdkException>(() => WordSdk.RefreshLinkedPictureAsync(reader, paragraph, picture));
        Assert.Equal("SOURCE_ACCESS_DENIED", denied.Diagnostic.Code);
        Assert.Equal(WorksSourceStatus.Denied, Assert.Single(reader.SourceAccess.GetHistory()).Status);
        Assert.Equal(0, prompts);
        Assert.Empty(feed.Requests);
    }

    [Fact]
    public async Task Picture_grants_are_single_use_and_history_never_stores_paths_or_queries()
    {
        await using var feed = new Feed((_, _) => Task.FromResult(new Reply(Dot)));
        await using var session = WordSdk.Create();
        var (paragraph, picture) = AddLink(session, feed.Address("private/chart.png?proof=runtime-only"));
        var access = session.SourceAccess;
        var original = session.GetSnapshot();
        await Assert.ThrowsAsync<WorksSdkException>(() => WordSdk.RefreshLinkedPictureAsync(session, paragraph, picture));
        Assert.Empty(feed.Requests);
        int count = 0;
        access.AuthorizeAsync = (request, _) =>
        {
            Assert.Equal(feed.Address("private/chart.png").AbsoluteUri, request.Location);
            Assert.Equal(picture, request.Record.ObjectId);
            Assert.False(request.Record.ExplicitBinding);
            Assert.Equal(session.DocumentId, request.Record.DocumentId);
            return ValueTask.FromResult(++count == 1);
        };
        await WordSdk.RefreshLinkedPictureAsync(session, paragraph, picture);
        Assert.True(session.GetSnapshot().Revision > original.Revision);
        var saved = session.GetSnapshot();
        await Assert.ThrowsAsync<WorksSdkException>(() => WordSdk.RefreshLinkedPictureAsync(session, paragraph, picture));
        Assert.Equal(saved, session.GetSnapshot());
        Assert.Equal("/private/chart.png?proof=runtime-only", Assert.Single(feed.Requests).Target);
        var rows = access.GetHistory();
        Assert.Equal(new[] { WorksSourceStatus.Denied, WorksSourceStatus.Completed, WorksSourceStatus.Denied },
            rows.Select(r => r.Status));
        Assert.NotNull(rows[1].ApprovedAt);
        Assert.Null(rows[0].ApprovedAt);
        Assert.Equal(3, rows.Select(r => r.RequestId).Distinct().Count());
        Assert.All(rows, row =>
        {
            Assert.Equal(feed.Address("").GetLeftPart(UriPartial.Authority), row.Origin);
            Assert.DoesNotContain("private", row.ToString());
            Assert.DoesNotContain("runtime-only", row.ToString());
            Assert.NotNull(row.FinishedAt);
        });
    }

    [Fact]
    public async Task An_approved_image_does_not_follow_a_redirect_to_another_source()
    {
        await using var other = new Feed((_, _) => Task.FromResult(new Reply(Dot)));
        await using var feed = new Feed((_, _) => Task.FromResult(new Reply([], 302, other.Address("never"))));
        await using var session = WordSdk.Create();
        var (paragraph, image) = AddLink(session, feed.Address("redirect"));
        var original = session.GetSnapshot();
        session.SourceAccess.AuthorizeAsync = (_, _) => ValueTask.FromResult(true);
        await Assert.ThrowsAsync<HttpRequestException>(() => WordSdk.RefreshLinkedPictureAsync(session, paragraph, image));
        Assert.Equal(original, session.GetSnapshot());
        Assert.Equal(WorksSourceStatus.Failed, Assert.Single(session.SourceAccess.GetHistory()).Status);
        Assert.Single(feed.Requests);
        Assert.Empty(other.Requests);
    }

    [Fact]
    public async Task Late_approval_cannot_read_a_superseded_workbook_or_resurrect_a_closed_session()
    {
        var link = new WorkbookExternalLink(Guid.NewGuid(), "old.xlsx",
            [new("Data", ImmutableDictionary<CellAddress, FormulaValue>.Empty)]);
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [Worksheet.Create("Report")]) { ExternalLinks = [link] });
        int reads = 0;
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var access = session.SourceAccess;
        access.AuthorizeAsync = (_, _) => new(gate.Task);
        Task<EditResult> Refresh() => ExcelSdk.RefreshExternalLinkAsync(session, link.Id, (_, _) =>
        {
            reads++;
            return Task.FromResult<WorkbookExternalLinkSnapshot?>(null);
        });
        var pending = Refresh();
        Assert.Equal(WorksSourceStatus.AwaitingApproval, Assert.Single(access.GetHistory()).Status);
        ExcelSdk.ChangeExternalLinkTarget(session, link.Id, "new.xlsx");
        gate.SetResult(true);
        var changed = await Assert.ThrowsAsync<WorksSdkException>(() => pending);
        Assert.Equal("SOURCE_REVISION_CHANGED", changed.Diagnostic.Code);
        Assert.Equal(WorksSourceStatus.Superseded, access.GetHistory()[0].Status);

        gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = Refresh();
        await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        gate.SetResult(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(WorksSourceStatus.Canceled, access.GetHistory()[0].Status);
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Cancel_and_policy_replacement_drop_late_resolver_bytes_without_committing()
    {
        var link = new WorkbookExternalLink(Guid.NewGuid(), "book.xlsx",
            [new("Values", ImmutableDictionary<CellAddress, FormulaValue>.Empty)]);
        await using var session = ExcelSdk.FromDocument(new(Guid.NewGuid(), [Worksheet.Create("Report")]) { ExternalLinks = [link] });
        var original = session.GetSnapshot();
        var access = session.SourceAccess;
        foreach (bool replacePolicy in new[] { false, true })
        {
            var result = new TaskCompletionSource<WorkbookExternalLinkSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = ExcelSdk.RefreshExternalLinkAsync(session, link.Id, (_, _) => result.Task);
            var row = access.GetHistory()[0];
            Assert.Equal(WorksSourceStatus.Reading, row.Status);
            if (replacePolicy) access.AuthorizeAsync = (_, _) => ValueTask.FromResult(false);
            else Assert.True(access.Cancel(row.RequestId));
            result.SetResult(new("source-1", DateTimeOffset.UtcNow, link.Sheets));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
            Assert.False(access.Cancel(row.RequestId));
            Assert.Equal(WorksSourceStatus.Canceled, access.GetHistory()[0].Status);
            Assert.Equal(original, session.GetSnapshot());
        }
    }

    [Fact]
    public async Task A_query_policy_also_covers_nested_sources_without_committing_partial_data()
    {
        await using var feed = new Feed((_, _) => Task.FromResult(Values(5)));
        await using var session = ExcelSdk.Create();
        var (report, sales, rates, bindings) = await SeedChain(session, feed);
        var before = session.GetSnapshot();
        var sent = feed.Requests.Length;
        session.SourceAccess.AuthorizeAsync = (request, _) => ValueTask.FromResult(request.Record.ObjectId == rates.Id);
        var result = await ExcelSdk.RefreshDataConnectionsAsync(session, bindings, [report.Id]);
        Assert.Null(result.Applied);
        Assert.False(result.Plan.CanApply);
        Assert.Equal(before, session.GetSnapshot());
        Assert.Equal("/rates", Assert.Single(feed.Requests.Skip(sent)).Target);
        var rows = session.SourceAccess.GetHistory();
        Assert.Equal(sales.Id, rows[0].ObjectId);
        Assert.Equal(WorksSourceStatus.Denied, rows[0].Status);
        Assert.Equal(WorksSourceStatus.Completed, rows[1].Status);
        Assert.All(rows, row => Assert.DoesNotContain("secret", row.ToString()));
    }

    [Fact]
    public async Task Relative_file_is_resolved_before_approval_and_a_faulting_policy_discloses_no_error_text()
    {
        await using var session = ExcelSdk.Create();
        var def = Definition(session, WorkbookDataConnector.Csv);
        string relative = Path.Combine("reports", "sales.csv");
        var input = new WorkbookFileDataInput(relative);
        string? path = null;
        session.SourceAccess.AuthorizeAsync = (request, _) =>
        {
            path = request.Location;
            throw new InvalidOperationException("sensitive-policy-diagnostic");
        };
        var error = await Assert.ThrowsAsync<WorksSdkException>(() =>
            ExcelSdk.PreviewBoundDataConnectionAsync(session, def, input));
        Assert.Equal(Path.GetFullPath(relative), path);
        Assert.Equal("SOURCE_POLICY_FAILED", error.Diagnostic.Code);
        Assert.DoesNotContain("sensitive-policy-diagnostic", error.ToString());
        var row = Assert.Single(session.SourceAccess.GetHistory());
        Assert.Equal(WorksSourceStatus.Failed, row.Status);
        Assert.Null(row.ApprovedAt);
        Assert.DoesNotContain("sales.csv", row.ToString());
    }

    [Fact]
    public async Task Pending_approval_limit_is_per_session_and_revocation_releases_every_slot()
    {
        await using var session = ExcelSdk.Create();
        var def = Definition(session, WorkbookDataConnector.Csv);
        var input = new WorkbookFileDataInput("never.csv");
        var access = session.SourceAccess;
        var pending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        access.AuthorizeAsync = (_, _) => new(pending.Task);
        Task<WorkbookDataPreview> Read() => ExcelSdk.PreviewBoundDataConnectionAsync(session, def, input);
        var requests = Enumerable.Range(0, 8).Select(_ => Read()).ToArray();
        Assert.All(access.GetHistory(), row => Assert.Equal(WorksSourceStatus.AwaitingApproval, row.Status));
        var busy = await Assert.ThrowsAsync<WorksSdkException>(() => Read());
        Assert.Equal("SOURCE_BUSY", busy.Diagnostic.Code);
        Assert.True(busy.Diagnostic.Retryable);
        await using var other = ExcelSdk.Create();
        Assert.Empty(other.SourceAccess.GetHistory());
        access.AuthorizeAsync = (_, _) => ValueTask.FromResult(false);
        foreach (var read in requests) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
        pending.SetResult(true);
        Assert.Equal(8, access.GetHistory().Length);
        Assert.All(access.GetHistory(), row => Assert.Equal(WorksSourceStatus.Canceled, row.Status));
        var denied = await Assert.ThrowsAsync<WorksSdkException>(() => Read());
        Assert.Equal("SOURCE_ACCESS_DENIED", denied.Diagnostic.Code);
    }

    [Fact]
    public async Task Denial_is_bounded_and_does_not_touch_a_local_binding()
    {
        await using var session = ExcelSdk.Create();
        var def = Definition(session, WorkbookDataConnector.Csv);
        var input = new WorkbookFileDataInput(Path.Combine(Path.GetTempPath(), "private-order-name.csv"));
        session.SourceAccess.AuthorizeAsync = (_, _) => ValueTask.FromResult(false);
        for (int i = 0; i < 68; i++)
            await Assert.ThrowsAsync<WorksSdkException>(() => ExcelSdk.PreviewBoundDataConnectionAsync(session, def, input));
        var history = session.SourceAccess.GetHistory();
        Assert.Equal(64, history.Length);
        Assert.All(history, entry =>
        {
            Assert.Equal(WorksSourceScope.File, entry.Scope);
            Assert.Equal(WorksSourceStatus.Denied, entry.Status);
            Assert.DoesNotContain("private-order-name", entry.ToString());
        });
    }
}
