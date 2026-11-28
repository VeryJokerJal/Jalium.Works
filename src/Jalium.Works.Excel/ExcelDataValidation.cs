using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Resolves the choices for a list validation rule from a workbook revision.</summary>
    public static WorksheetValidationList GetValidationList(WorksSession session, Guid sheetId, CellAddress address, long? revision = null) =>
        new WorkbookCalculation(GetDocument(session, revision)).GetValidationList(sheetId, address);

    /// <summary>Evaluates the edit against a candidate workbook and returns enabled validation alerts without modifying the document.</summary>
    public static ImmutableArray<WorksheetValidationIssue> PreviewDataValidation(WorksSession session, SetCells edit, long? revision = null)
    {
        ArgumentNullException.ThrowIfNull(edit);
        return WorksheetValidationRules.Preview(GetDocument(session, revision), edit);
    }

    /// <summary>Finds invalid stored and calculated values at the requested revision, including values with alerts disabled.</summary>
    public static Task<WorksheetValidationAudit> AuditDataValidationAsync(WorksSession session, Guid sheetId, CellRange? range = null,
        int maximumIssues = 1024, long? revision = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workbook = GetDocument(session, revision);
        return Task.Run(() => new WorkbookCalculation(workbook).AuditValidation(sheetId, range, maximumIssues, cancellationToken),
            cancellationToken);
    }
}
