using Jalium.Works.Engine;
using Jalium.Works.Output;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Freezes workbook, worksheet group or cell selection pagination for print and export.</summary>
    public static Task<WorksheetPrintJob> PreparePrintAsync(WorksSession session, WorksheetPrintOptions? options = null,
        FixedPageSettings? environment = null, long? revision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        return session.Start(token =>
        {
            var snapshot = session.GetSnapshot(revision);
            var settings = environment ?? FixedPageSettings.Capture();
            var source = session.GetEditorSession();
            if (settings.WorksheetSource is null && (source.Path ?? source.DisplayName) is { Length: > 0 } name)
                settings = settings with { WorksheetSource = WorksheetPrintSource.FromPath(name) };
            return PreparePrintAsync(snapshot, options, settings, token);
        }, cancellationToken, "excel-print");
    }

    internal static Task<WorksheetPrintJob> PreparePrintAsync(DocumentSnapshot snapshot, WorksheetPrintOptions? options = null,
        FixedPageSettings? environment = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return DocumentOutput.PrepareWorksheetPrintAsync(snapshot, options ?? new(),
            environment ?? FixedPageSettings.Capture(), cancellationToken);
    }
}
