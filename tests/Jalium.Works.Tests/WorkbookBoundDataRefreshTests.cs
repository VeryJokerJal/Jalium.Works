using System.Collections.Immutable;
using System.Globalization;
using Jalium.Works.Engine;
using Jalium.Works.Excel;
using Jalium.Works.Sdk;
using Format = Jalium.Works.Engine.DocumentFormat;

namespace Jalium.Works.Tests;

public sealed partial class WorkbookBoundDataConnectionTests
{
    [Fact]
    public async Task RefreshStagesDependencyOrderAndCommitsWithOneUndo()
    {
        int currentValue = 1;
        await using var feed = new Feed((request, _) =>
            Task.FromResult(Values(Volatile.Read(ref currentValue) * (request.Target switch
            {
                "/report" => 1, "/sales" => 2, _ => 3
            }))));
        await using var session = ExcelSdk.Create();
        var (report, sales, rates, bindings) = await SeedChain(session, feed);
        var before = session.GetSnapshot();
        Assert.Equal(new[] { report.Id, sales.Id, rates.Id }, ExcelSdk.GetDataConnections(session).Select(item => item.Definition.Id));

        Volatile.Write(ref currentValue, 10);
        int requested = feed.Requests.Length;
        var plan = await ExcelSdk.PreviewDataRefreshAsync(session, bindings, [report.Id]);
        Assert.True(plan.CanApply);
        Assert.Equal(before, session.GetSnapshot());
        Assert.Equal(new[] { rates.Id, sales.Id, report.Id }, plan.Entries.Select(entry => entry.Definition.Id));
        Assert.Equal(new[] { "/rates", "/sales", "/report" }, feed.Requests.Skip(requested).Select(item => item.Target));
        Assert.Equal(new[] { "Bearer rates-secret", "Bearer sales-secret", "Bearer report-secret" },
            feed.Requests.Skip(requested).Select(item => item.Authorization));
        Assert.Equal(new[] { 10d, 20d, 30d }, plan.Entries[^1].Preview!.Sample.Select(row => row[0].Number));

        var applied = ExcelSdk.ApplyDataRefresh(session, plan);
        Assert.Equal(before.Revision + 1, applied.Revision);
        Assert.Equal(applied, ExcelSdk.ApplyDataRefresh(session, plan));
        Assert.Equal(requested + 3, feed.Requests.Length);
        var connections = ExcelSdk.GetDataConnections(session).ToDictionary(item => item.Definition.Id);
        AssertReference(connections[sales.Id], connections[rates.Id]);
        AssertReference(connections[report.Id], connections[sales.Id]);
        Assert.True(session.Undo());
        Assert.Same(before.Document, session.GetSnapshot().Document);
        Assert.True(session.Redo());
        Assert.Equal(30d, FormulaValue.FromCell(ExcelSdk.GetDocument(session).Sheets[0].Cells[A("A4")]).Number);

        using var payload = new MemoryStream();
        await session.SaveCopyAsync(payload, Format.Xlsx);
        AssertPackageOmits(payload, "report-secret", "sales-secret", "rates-secret", feed.Address("report").Authority);
        payload.Position = 0;
        await using var reopened = await ExcelSdk.OpenAsync(payload, new WorksOpenOptions("refresh.xlsx"));
        var restored = ExcelSdk.GetDataConnections(reopened).ToDictionary(item => item.Definition.Id);
        AssertReference(restored[report.Id], restored[sales.Id]);
    }

    [Fact]
    public async Task RefreshPreflightsTransitivePrivacyAndMissingBindingsBeforeSourceAccess()
    {
        await using var feed = new Feed((_, _) => Task.FromResult(Values(1)));
        await using var session = ExcelSdk.Create();
        var (report, sales, rates, bindings) = await SeedChain(session, feed);
        var before = session.GetSnapshot();
        int requested = feed.Requests.Length;
        var groups = ImmutableDictionary<Guid, string>.Empty.Add(report.Id, "ops").Add(sales.Id, "ops").Add(rates.Id, "payroll");
        var privacy = new WorkbookDataPrivacyOptions(WorkbookDataCombinePolicy.SamePrivacyGroup) { Groups = groups };
        var options = new WorkbookDataRefreshOptions { Privacy = privacy };

        var denied = await ExcelSdk.PreviewDataRefreshAsync(session, bindings, [report.Id], options);
        Assert.False(denied.CanApply);
        Assert.Contains("Sales", denied.Error);
        Assert.Contains("Rates", denied.Error);
        var authoring = await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await ExcelSdk.PreviewBoundDataConnectionAsync(session, privacy, report, bindings[report.Id]));
        Assert.Contains("Rates", authoring.Message);
        Assert.Equal(requested, feed.Requests.Length);
        Assert.Equal(before, session.GetSnapshot());

        var partial = await ExcelSdk.PreviewDataRefreshAsync(session, bindings.Remove(rates.Id), [report.Id]);
        Assert.False(partial.CanApply);
        Assert.Equal(rates.Id, Assert.Single(partial.Entries).Definition.Id);
        Assert.Equal(0, partial.Entries[0].Attempts);
        Assert.Equal(requested, feed.Requests.Length);

        var allowed = options with { Privacy = privacy with { Groups = groups.SetItem(rates.Id, "ops") } };
        var completed = ExcelSdk.RefreshDataConnections(session, bindings, [report.Id], allowed);
        Assert.NotNull(completed.Applied);
        Assert.Equal(3, completed.Plan.Entries.Length);
    }

    [Fact]
    public async Task ScheduledRefreshKeepsLastVersionAndUsesReboundCredentialsWithRetry()
    {
        int refresh = 0, retry = 0;
        await using var feed = new Feed((request, _) => Task.FromResult(Volatile.Read(ref refresh) == 0 ? Values(1) :
            request.Target == "/report" && request.Authorization != "Bearer replacement" ? new Reply([], 401) :
            request.Target == "/report" && Interlocked.Increment(ref retry) == 1 ? new Reply([], 503) :
            Values(8)));
        await using var session = ExcelSdk.Create();
        var (report, sales, rates, bindings) = await SeedChain(session, feed);
        var before = session.GetSnapshot();
        int requested = feed.Requests.Length;
        Volatile.Write(ref refresh, 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var schedule = ExcelSdk.RefreshDataConnectionsOnIntervalAsync(session, TimeSpan.FromMilliseconds(20), () => bindings,
            [report.Id], new() { RetryDelay = TimeSpan.Zero }, timeout.Token).GetAsyncEnumerator();

        Assert.True(await schedule.MoveNextAsync());
        Assert.Null(schedule.Current.Applied);
        Assert.Equal(new[] { rates.Id, sales.Id, report.Id }, schedule.Current.Plan.Entries.Select(item => item.Definition.Id));
        Assert.Equal(1, schedule.Current.Plan.Entries[^1].Attempts);
        Assert.Contains("401", schedule.Current.Plan.Entries[^1].Error);
        Assert.Equal(before, session.GetSnapshot());

        bindings = bindings.SetItem(report.Id, new WorkbookWebDataInput(feed.Address("report"), new("Bearer", "replacement")));
        Assert.True(await schedule.MoveNextAsync());
        Assert.NotNull(schedule.Current.Applied);
        Assert.Equal(2, schedule.Current.Plan.Entries[^1].Attempts);
        Assert.Equal(before.Revision + 1, session.GetSnapshot().Revision);
        Assert.Equal(new[] { "/rates", "/sales", "/report", "/rates", "/sales", "/report", "/report" },
            feed.Requests.Skip(requested).Select(item => item.Target));
        Assert.Equal("Bearer replacement", feed.Requests.Last().Authorization);
    }

    [Fact]
    public async Task CancelAfterAnUpstreamReadPreservesTheCompleteVersion()
    {
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var feed = new Feed(async (request, token) =>
        {
            if (request.Target == "/hold")
            {
                blocked.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            return Values(5);
        });
        await using var session = ExcelSdk.Create();
        var (report, _, _, bindings) = await SeedChain(session, feed);
        var before = session.GetSnapshot();
        int requested = feed.Requests.Length;
        bindings = bindings.SetItem(report.Id, new WorkbookWebDataInput(feed.Address("hold")));
        using var cancellation = new CancellationTokenSource();
        var refresh = ExcelSdk.RefreshDataConnectionsAsync(session, bindings, [report.Id], cancellationToken: cancellation.Token);
        await blocked.Task.WaitAsync(TimeSpan.FromSeconds(8));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        Assert.Equal(new[] { "/rates", "/sales", "/hold" }, feed.Requests.Skip(requested).Select(item => item.Target));
        Assert.Equal(before, session.GetSnapshot());
    }

    [Fact]
    public async Task RefreshChecksSchemaConsentAndRevisionBeforeCommitting()
    {
        bool drift = false;
        await using var feed = new Feed((request, _) => Task.FromResult(Volatile.Read(ref drift) && request.Target == "/rates"
            ? Reply.Json("""[{"Value":"new schema"}]""") : Values(3)));
        await using var session = ExcelSdk.Create();
        var (report, _, _, bindings) = await SeedChain(session, feed);
        var before = session.GetSnapshot();
        Volatile.Write(ref drift, true);
        var result = await ExcelSdk.RefreshDataConnectionsAsync(session, bindings, [report.Id]);
        Assert.True(result.Plan.CanApply);
        Assert.True(result.Plan.RequiresSchemaConsent);
        Assert.Null(result.Applied);
        Assert.Throws<InvalidOperationException>(() => ExcelSdk.ApplyDataRefresh(session, result.Plan));
        Assert.Equal(before, session.GetSnapshot());

        var sheet = ExcelSdk.GetDocument(session).Sheets[0];
        session.ApplyCommands(new(session.DocumentId, before.Revision, Guid.NewGuid(), "tests",
            [new SetCells(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(A("K1"), new("current edit")))]));
        var newer = session.GetSnapshot();
        Assert.Equal("REVISION_CONFLICT", Assert.Throws<WorksSdkException>(() =>
            ExcelSdk.ApplyDataRefresh(session, result.Plan, acceptSchemaChange: true)).Diagnostic.Code);
        Assert.Equal(newer, session.GetSnapshot());
        var accepted = await ExcelSdk.RefreshDataConnectionsAsync(session, bindings, [report.Id], acceptSchemaChange: true);
        Assert.Equal(newer.Revision + 1, accepted.Applied!.Revision);
        Assert.Equal("new schema", ExcelSdk.GetDocument(session).Sheets[0].Cells[A("A4")].Input);
    }

    private static Reply Values(int value) => Reply.Json("[{\"Value\":" + value.ToString(CultureInfo.InvariantCulture) + "}]");

    private static async Task<(WorkbookDataConnectionDefinition Report, WorkbookDataConnectionDefinition Sales,
        WorkbookDataConnectionDefinition Rates, ImmutableDictionary<Guid, WorkbookDataInput> Bindings)> SeedChain(WorksSession session, Feed feed)
    {
        var report = Definition(session, WorkbookDataConnector.Http) with { Name = "Report", Anchor = A("A1") };
        var sales = Definition(session, WorkbookDataConnector.Http) with { Name = "Sales", Anchor = A("D1") };
        var rates = Definition(session, WorkbookDataConnector.Http) with { Name = "Rates", Anchor = A("G1") };
        var bindings = ImmutableDictionary<Guid, WorkbookDataInput>.Empty
            .Add(report.Id, Binding("report")).Add(sales.Id, Binding("sales")).Add(rates.Id, Binding("rates"));
        await Load(report);
        await Load(sales);
        await Load(rates);
        sales = sales with { Steps = [Append(rates.Id)] };
        report = report with { Steps = [Append(sales.Id)] };
        await Load(sales);
        await Load(report);
        return (report, sales, rates, bindings);

        WorkbookWebDataInput Binding(string name) => new(feed.Address(name), new("Bearer", name + "-secret"));
        async Task Load(WorkbookDataConnectionDefinition definition) =>
            ExcelSdk.ApplyDataConnection(session, await ExcelSdk.PreviewBoundDataConnectionAsync(session, definition, bindings[definition.Id]));
    }

    private static WorkbookDataStep Append(Guid source) => new(WorkbookDataStepKind.Append, []) { AppendConnectionId = source };

    private static void AssertReference(WorkbookDataConnection consumer, WorkbookDataConnection source) =>
        Assert.Equal(new(source.Definition.Id, source.OutputSha256, source.ObservedAt), Assert.Single(consumer.References));
}
