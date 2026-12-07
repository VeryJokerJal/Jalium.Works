using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>A static scenario summary tied to the revision and session that produced it.</summary>
public sealed class ExcelScenarioSummaryPreview
{
    private readonly WorksSession _session;
    private readonly WorkbookDocument _workbook;

    internal ExcelScenarioSummaryPreview(WorksSession session, long revision, WorkbookDocument workbook, WorkbookScenarioSummary summary)
    {
        _session = session;
        _workbook = workbook;
        Revision = revision;
        Summary = summary;
    }

    public Guid DocumentId => _workbook.Id;
    public long Revision { get; }
    public WorkbookScenarioSummary Summary { get; }

    internal EditResult Insert(WorksSession session)
    {
        if (!ReferenceEquals(session, _session))
            throw new ArgumentException("方案摘要只能添加到生成摘要的会话。", nameof(session));
        var sheet = Summary.ToWorksheet(_workbook);
        return session.ApplyCommands(new(DocumentId, Revision, Guid.NewGuid(), "excel.scenario-summary", [new AddWorksheet(sheet)]));
    }
}

public static partial class ExcelSdk
{
    /// <summary>Lists the scenarios visible on one worksheet.</summary>
    public static ImmutableArray<WorksheetScenario> GetScenarios(WorksSession session, Guid worksheetId, long? revision = null)
    {
        var sheet = SheetForOutline(GetDocument(session, revision), worksheetId);
        return [.. (sheet.ScenarioSet?.Items ?? []).Where(scenario => WorkbookScenarios.CanSee(sheet, scenario))];
    }

    public static EditResult SetScenario(WorksSession session, Guid worksheetId, WorksheetScenario scenario, long? expectedRevision = null) =>
        EditScenario(session, new SetWorksheetScenario(worksheetId, scenario), expectedRevision);

    public static EditResult DeleteScenario(WorksSession session, Guid worksheetId, Guid scenarioId, long? expectedRevision = null) =>
        EditScenario(session, new DeleteWorksheetScenario(worksheetId, scenarioId), expectedRevision);

    /// <summary>Applies all scenario inputs in one undoable edit.</summary>
    public static EditResult ApplyScenario(WorksSession session, Guid worksheetId, Guid scenarioId, long? expectedRevision = null) =>
        EditScenario(session, new ApplyWorksheetScenario(worksheetId, scenarioId), expectedRevision);

    /// <summary>Compares scenarios against the current inputs without editing the workbook or its calculation caches.</summary>
    public static Task<ExcelScenarioSummaryPreview> PreviewScenarioSummaryAsync(WorksSession session, Guid worksheetId,
        ImmutableArray<Guid> scenarioIds, ImmutableArray<WorksheetFormulaCell> resultCells, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = session.GetSnapshot(revision);
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return Task.Run(() => new ExcelScenarioSummaryPreview(session, snapshot.Revision, workbook,
            WorkbookScenarioAnalysis.Compare(workbook, worksheetId, scenarioIds, resultCells, cancellationToken)), cancellationToken);
    }

    /// <summary>Inserts the comparison as a worksheet with static, formatted values.</summary>
    public static EditResult InsertScenarioSummary(WorksSession session, ExcelScenarioSummaryPreview preview)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(preview);
        return preview.Insert(session);
    }

    private static EditResult EditScenario(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.scenario", [edit]));
    }
}
