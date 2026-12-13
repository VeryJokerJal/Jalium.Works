using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>The source and last observation for a single explicitly requested refresh.</summary>
public sealed record WorkbookExternalLinkRequest(Guid LinkId, string Target, string? LastObservedVersion);

public static partial class ExcelSdk
{
    /// <summary>Queries native link records and declared cross-workbook dependencies without accessing the sources.</summary>
    public static Task<WorkbookExternalLinkReport> InspectExternalLinksAsync(WorksSession session, long? revision = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var workbook = GetDocument(session, revision);
        return Task.Run(() => new WorkbookCalculation(workbook).InspectExternalLinks(cancellationToken), cancellationToken);
    }

    /// <summary>Changes the opaque target path and marks values from the prior source as stale.</summary>
    public static EditResult ChangeExternalLinkTarget(WorksSession session, Guid linkId, string target, long? expectedRevision = null) =>
        ApplyExternalLinkEdit(session, new ChangeWorkbookExternalLinkTarget(linkId, target), expectedRevision);

    /// <summary>Commits host-supplied values. A null snapshot records an unavailable source and retains the previous cache.</summary>
    public static EditResult ApplyExternalLinkSnapshot(WorksSession session, Guid linkId, WorkbookExternalLinkSnapshot? snapshot,
        long? expectedRevision = null) =>
        ApplyExternalLinkEdit(session, new RefreshWorkbookExternalLink(linkId, snapshot), expectedRevision);

    /// <summary>Freezes supported direct references to their calculated values and removes the link.</summary>
    public static EditResult BreakExternalLink(WorksSession session, Guid linkId, long? expectedRevision = null) =>
        ApplyExternalLinkEdit(session, new BreakWorkbookExternalLink(linkId), expectedRevision);

    /// <summary>Invokes the caller's authorized resolver for a single link and commits against the exact original revision.</summary>
    public static async Task<EditResult> RefreshExternalLinkAsync(WorksSession session, Guid linkId,
        Func<WorkbookExternalLinkRequest, CancellationToken, Task<WorkbookExternalLinkSnapshot?>> resolve,
        long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(resolve);
        cancellationToken.ThrowIfCancellationRequested();
        if (session.State != WorksSessionState.Ready) throw new InvalidOperationException("当前工作簿无法编辑。");
        var original = session.GetSnapshot(expectedRevision);
        if (original.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        if (workbook.Protection is { LockStructure: true }) throw new SpreadsheetProtectionException("工作簿结构受保护，无法刷新链接。");
        var link = workbook.ExternalLinks.FirstOrDefault(item => item.Id == linkId) ??
            throw new ArgumentException("找不到外部工作簿链接。", nameof(linkId));
        if (link.Target is null || link.State == WorkbookExternalLinkState.Unsupported)
            throw new InvalidOperationException("此链接类型不能用作工作簿来源。");
        var result = await session.RunEditorOperationAsync((engine, ct) => WorksSourceAccess.ReadAsync(engine, original,
            link.Id, WorksSourceKind.WorkbookLink, SourceTarget.FromLocation(link.Target),
            token => resolve(new(link.Id, link.Target, link.SourceVersion), token), ct), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return ApplyExternalLinkSnapshot(session, linkId, result, original.Revision);
    }

    /// <summary>Samples a workbook the host has already opened. The calculation never fetches nested sources.</summary>
    public static WorkbookExternalLinkSnapshot CaptureExternalLinkSnapshot(WorkbookDocument source, string sourceVersion,
        DateTimeOffset observedAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceVersion);
        const int maximumCells = 100_000;
        const int maximumSheets = 256;
        if (source.Sheets.Length > maximumSheets) throw new InvalidDataException("来源工作表数量超出外部链接刷新预算。");
        var calculation = new WorkbookCalculation(source);
        var sheets = ImmutableArray.CreateBuilder<WorkbookExternalSheetCache>();
        int count = 0;
        long textSize = 0;
        foreach (var sheet in source.Sheets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var values = ImmutableDictionary.CreateBuilder<CellAddress, FormulaValue>();
            foreach (var address in sheet.Cells.Keys.Concat(calculation.CalculatedDestinations(sheet.Id)).Distinct())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count > maximumCells) throw new InvalidDataException("来源单元格数量超出外部链接刷新预算。");
                var reading = calculation.Inspect(sheet.Id, address);
                if (reading.ImportedStaleValue is not null || reading.ExternalSources.Any(source => source.State != WorkbookExternalLinkState.Verified) ||
                    reading.Value is { Kind: FormulaValueKind.Error, Text: "#LIMIT!" or "#PARSE!" or "#NAME?" or "#CYCLE!" })
                    throw new InvalidDataException($"来源 {sheet.Name}!{address} 的结果未能完整计算。");
                var value = reading.Value;
                if ((textSize += value.Text?.Length ?? 0) > 8L * 1024 * 1024)
                    throw new InvalidDataException("来源单元格文本超出外部链接刷新预算。");
                if (value.Kind != FormulaValueKind.Blank) values.Add(address, value);
            }
            sheets.Add(new(sheet.Name, values.ToImmutable(), Complete: true));
        }
        return new(sourceVersion, observedAt, sheets.ToImmutable());
    }

    private static EditResult ApplyExternalLinkEdit(WorksSession session, DocumentEdit edit, long? expectedRevision)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.external-links", [edit]));
    }
}
