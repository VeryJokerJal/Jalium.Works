using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    /// <summary>Links a Word chart to the caller's chosen workbook. The first row contains series names and the
    /// first column contains categories. The relationship and offline data are committed together.</summary>
    public static Task<EditResult> LinkChartWorkbookAsync(WorksSession session, Guid figureId, string workbookPath,
        string worksheet, CellRange range, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ChartWorkbookReader.ValidateRange(worksheet, range);
        return ReadChartWorkbookAsync(session, figureId, workbookPath, (worksheet, range), expectedRevision, cancellationToken);
    }

    /// <summary>Reads the chart's directly referenced cells from an explicitly chosen workbook.</summary>
    public static Task<EditResult> RefreshChartWorkbookAsync(WorksSession session, Guid figureId, string workbookPath,
        long? expectedRevision = null, CancellationToken cancellationToken = default) =>
        ReadChartWorkbookAsync(session, figureId, workbookPath, null, expectedRevision, cancellationToken);

    /// <summary>Converts the cached values to embedded data without changing the chart or its anchor.</summary>
    public static EditResult EmbedChartWorkbook(WorksSession session, Guid figureId, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var chart = GetChart(session, figureId, snapshot.Revision);
        return SetChart(session, figureId, chart with { WorkbookLink = null }, snapshot.Revision);
    }

    private static async Task<EditResult> ReadChartWorkbookAsync(WorksSession session, Guid figureId,
        string workbookPath, (string Sheet, CellRange Range)? bind, long? revision, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(revision);
        var chart = GetChart(session, figureId, snapshot.Revision);
        var updated = await ChartWorkbookReader.ReadAsync(session, snapshot, figureId, chart, workbookPath, bind, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return SetChart(session, figureId, updated, snapshot.Revision);
    }
}
