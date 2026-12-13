using System.Runtime.CompilerServices;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Reads and stages all requested connections and their dependencies without modifying the workbook.</summary>
    public static Task<WorkbookDataRefreshPlan> PreviewDataRefreshAsync(WorksSession session,
        IReadOnlyDictionary<Guid, WorkbookDataInput> bindings, IEnumerable<Guid>? connectionIds = null,
        WorkbookDataRefreshOptions? options = null, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(bindings);
        return session.Start(token => WorkbookDataRefresh.PreviewAsync(session.GetEditorSession(), session.GetSnapshot(revision), bindings, connectionIds,
            options ?? new(), token), cancellationToken, "excel.data-refresh");
    }

    /// <summary>Commits the complete refresh as one revision and one undo unit.</summary>
    public static EditResult ApplyDataRefresh(WorksSession session, WorkbookDataRefreshPlan plan, bool acceptSchemaChange = false,
        Guid? idempotencyKey = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(plan);
        return session.ApplyCommands(new(plan.DocumentId, plan.Revision, idempotencyKey ?? plan.Id, "excel.data-refresh",
            plan.PrepareEdits(acceptSchemaChange)));
    }

    public static WorkbookDataRefreshResult RefreshDataConnections(WorksSession session,
        IReadOnlyDictionary<Guid, WorkbookDataInput> bindings, IEnumerable<Guid>? connectionIds = null,
        WorkbookDataRefreshOptions? options = null, bool acceptSchemaChange = false, CancellationToken cancellationToken = default) =>
        RefreshDataConnectionsAsync(session, bindings, connectionIds, options, acceptSchemaChange, cancellationToken).GetAwaiter().GetResult();

    public static Task<WorkbookDataRefreshResult> RefreshDataConnectionsAsync(WorksSession session,
        IReadOnlyDictionary<Guid, WorkbookDataInput> bindings, IEnumerable<Guid>? connectionIds = null,
        WorkbookDataRefreshOptions? options = null, bool acceptSchemaChange = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(bindings);
        return session.Start(token => RefreshCoreAsync(session, bindings, connectionIds, options ?? new(), acceptSchemaChange, token),
            cancellationToken, "excel.data-refresh");
    }

    /// <summary>Waits one interval before each refresh. Reads the current bindings each time and commits only complete results with an unchanged schema.</summary>
    public static async IAsyncEnumerable<WorkbookDataRefreshResult> RefreshDataConnectionsOnIntervalAsync(WorksSession session,
        TimeSpan interval, Func<IReadOnlyDictionary<Guid, WorkbookDataInput>> getBindings, IEnumerable<Guid>? connectionIds = null,
        WorkbookDataRefreshOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(getBindings);
        if (interval <= TimeSpan.Zero || interval.TotalMilliseconds > uint.MaxValue - 1L)
            throw new ArgumentOutOfRangeException(nameof(interval));

        options ??= new();
        options.Validate();
        var targets = connectionIds?.ToArray();
        while (true)
        {
            yield return await session.Start(async token =>
            {
                await Task.Delay(interval, token).ConfigureAwait(false);
                return await RefreshCoreAsync(session, getBindings(), targets, options, false, token).ConfigureAwait(false);
            }, cancellationToken, "excel.data-refresh").ConfigureAwait(false);
        }
    }

    private static async Task<WorkbookDataRefreshResult> RefreshCoreAsync(WorksSession session,
        IReadOnlyDictionary<Guid, WorkbookDataInput> bindings, IEnumerable<Guid>? targets, WorkbookDataRefreshOptions options,
        bool acceptSchemaChange, CancellationToken token)
    {
        var plan = await WorkbookDataRefresh.PreviewAsync(session.GetEditorSession(), session.GetSnapshot(), bindings, targets, options, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!plan.CanApply || plan.RequiresSchemaConsent && !acceptSchemaChange) return new(plan, null);
        try { return new(plan, ApplyDataRefresh(session, plan, acceptSchemaChange)); }
        catch (WorksSdkException error) when (error.Diagnostic.Code != "SESSION_CLOSED")
        {
            return new(plan, null, error.Message);
        }
    }
}
