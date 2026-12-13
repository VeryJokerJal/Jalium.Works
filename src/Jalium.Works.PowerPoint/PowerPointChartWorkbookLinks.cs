using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.PowerPoint;

public static partial class PowerPointSdk
{
    /// <summary>Links a chart to an explicitly selected workbook. The range contains series names in its first row
    /// and category labels in its first column. The linked chart and its offline cache are committed together.</summary>
    public static Task<EditResult> LinkChartWorkbookAsync(WorksSession session, Guid slideId, Guid objectId, string workbookPath,
        string worksheet, CellRange range, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ChartWorkbookReader.ValidateRange(worksheet, range);
        return ReadChartWorkbookAsync(session, slideId, objectId, workbookPath, (worksheet, range), expectedRevision, cancellationToken);
    }

    /// <summary>Reuses the chart's direct cell references with a workbook explicitly chosen by the caller.</summary>
    public static Task<EditResult> RefreshChartWorkbookAsync(WorksSession session, Guid slideId, Guid objectId, string workbookPath,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        ReadChartWorkbookAsync(session, slideId, objectId, workbookPath, null, expectedRevision, cancellationToken);

    /// <summary>Retains the cached data as editable embedded data and removes the external link in one undoable edit.</summary>
    public static EditResult EmbedChartWorkbook(WorksSession session, Guid slideId, Guid objectId, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var current = GetChart(session, slideId, objectId, snapshot.Revision);
        return SetChart(session, slideId, objectId, current with { WorkbookLink = null }, snapshot.Revision);
    }

    private static async Task<EditResult> ReadChartWorkbookAsync(WorksSession session, Guid slideId, Guid objectId,
        string workbookPath, (string Sheet, CellRange Range)? bind, long? revision, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        var chart = GetChart(session, slideId, objectId, snapshot.Revision);
        var updated = await ChartWorkbookReader.ReadAsync(session, snapshot, objectId, chart, workbookPath, bind, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return SetChart(session, slideId, objectId, updated, snapshot.Revision);
    }
}
