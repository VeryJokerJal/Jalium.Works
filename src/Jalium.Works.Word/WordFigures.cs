using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Word;

public static partial class WordSdk
{
    public static ImmutableArray<TextFigure> GetFigures(WorksSession session, long? revision = null) => GetDocument(session, revision).Figures;

    public static SlideChart GetChart(WorksSession session, Guid figureId, long? revision = null) =>
        GetFigures(session, revision).FirstOrDefault(item => item.Root.Id == figureId)?.Root.Chart ??
        throw new ArgumentException("找不到可编辑的 Word 图表。", nameof(figureId));

    public static EditResult SetChart(WorksSession session, Guid figureId, SlideChart chart, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(chart);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new ApplyRequest(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "word.chart", [new SetTextChart(figureId, chart)]));
    }

    /// <summary>Reports actual figure placements in fixed-page points. The result includes the source revision.</summary>
    public static Task<WordFigureLayout> LayoutFiguresAsync(WorksSession session, long? revision = null,
        CancellationToken cancellationToken = default) => DocumentOutput.LocateWordFiguresAsync(session.GetSnapshot(revision), cancellationToken);
}
