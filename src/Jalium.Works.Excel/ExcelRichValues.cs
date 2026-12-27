using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

/// <summary>Host-selected resolver. Treat every source property as untrusted document data.</summary>
public interface IExcelRichValueProvider
{
    string Provider { get; }
    Task<WorksheetRichValue?> FetchAsync(WorksheetValueSource source, CancellationToken cancellationToken);
}

/// <summary>A non-mutating refresh preview. A null replacement means the source was unavailable.</summary>
public sealed class ExcelRichValueRefresh
{
    internal ExcelRichValueRefresh(WorksSession session, Guid sheetId, CellAddress address, long revision,
        WorksheetRichValue cached, WorksheetRichValue? replacement)
    {
        Session = session;
        SheetId = sheetId;
        Address = address;
        Revision = revision;
        Cached = cached;
        Replacement = replacement;
    }

    internal WorksSession Session { get; }
    public Guid SheetId { get; }
    public CellAddress Address { get; }
    public long Revision { get; }
    public WorksheetRichValue Cached { get; }
    public WorksheetRichValue? Replacement { get; }
    public bool HasChanges => Replacement is not null && Replacement != Cached;
}

public static partial class ExcelSdk
{
    public static WorksheetRichValue? GetDataCard(WorksSession session, Guid sheetId, CellAddress address, long? revision = null)
    {
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        return SheetForOutline(GetDocument(session, revision), sheetId).Cells.GetValueOrDefault(address)?.RichValue;
    }

    /// <summary>Make a local snapshot of a header row and one data row. The first value becomes the label.</summary>
    public static WorksheetRichValue CaptureDataCard(WorkbookDocument workbook, Guid sheetId, CellRange range, string typeName = "本地记录")
    {
        var sheet = SheetForOutline(workbook, sheetId);
        if (!range.Start.IsValid || !range.End.IsValid || range.Bottom - range.Top != 1 ||
            range.Right - range.Left >= WorksheetRichValue.MaximumFields)
            throw new InvalidOperationException("请选择两行，第一行是字段名，第二行是一条记录。最多支持 128 列。");
        var calc = new WorkbookCalculation(workbook);
        var fields = ImmutableArray.CreateBuilder<WorksheetValueField>();
        string? display = null;
        for (int column = range.Left; column <= range.Right; column++)
        {
            var key = Read(new(range.Top, column));
            var address = new CellAddress(range.Bottom, column);
            var value = Read(address);
            display ??= value.Display(sheet.Cells.GetValueOrDefault(address)?.Style, null, workbook.DateSystem);
            if (key is not { Kind: FormulaValueKind.Text, Text: { } name } || string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("第一行每一列都需要文字字段名。");
            fields.Add(new(name.Trim(), value));
        }
        var card = new WorksheetRichValue(display!, typeName, fields.ToImmutable());
        card.Validate();
        return card;

        FormulaValue Read(CellAddress address)
        {
            var result = calc.Inspect(sheet.Id, address);
            if (sheet.Cells.GetValueOrDefault(address)?.RichValue is not null ||
                sheet.MergeAt(address) is not null || result.NeedsRecalculation ||
                result.DisplayValue.Kind is FormulaValueKind.Error or FormulaValueKind.Blank)
                throw new InvalidOperationException($"{address} 需要已计算的非空普通值，不能是合并单元格或另一张卡片。");
            return result.DisplayValue;
        }
    }

    /// <summary>Replace the cell value while keeping its style. Passing null keeps the displayed label as literal text.</summary>
    public static EditResult SetRichValue(WorksSession session, Guid sheetId, CellAddress address,
        WorksheetRichValue? value, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var sheet = SheetForOutline(GetDocument(session, snapshot.Revision), sheetId);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.data-card",
            [ReplaceCard(sheet, address, value)]));
    }

    internal static SetCells ReplaceCard(Worksheet sheet, CellAddress address, WorksheetRichValue? value)
    {
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var cell = sheet.Cells.GetValueOrDefault(address) ?? new Cell("");
        if (value is null && cell.RichValue is null) throw new InvalidOperationException("此单元格没有可转换的数据卡片。");
        var replacement = value is null ? new Cell(cell.Input, CellValueKind.Text, cell.Style) : cell.WithRichValue(value);
        return new(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, replacement));
    }

    /// <summary>Reference an existing scalar field from an empty cell on the same sheet.</summary>
    public static EditResult InsertRichValueField(WorksSession session, Guid sheetId, CellAddress source, string fieldName,
        CellAddress destination, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        var sheet = SheetForOutline(GetDocument(session, snapshot.Revision), sheetId);
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.data-field",
            [ReferenceField(sheet, source, fieldName, destination)]));
    }

    internal static SetCells ReferenceField(Worksheet sheet, CellAddress source, string fieldName, CellAddress destination)
    {
        if (!destination.IsValid) throw new ArgumentOutOfRangeException(nameof(destination));
        var field = sheet.Cells.GetValueOrDefault(source)?.RichValue?.FindField(fieldName)
            ?? throw new InvalidOperationException("当前单元格中找不到这个字段。");
        var target = sheet.Cells.GetValueOrDefault(destination);
        if (target is { Input.Length: > 0 } || target is { ValueKind: not CellValueKind.Auto })
            throw new InvalidOperationException("目标单元格已有内容，请选择空白位置。");
        string formula = $"=FIELDVALUE({source},\"{field.Name.Replace("\"", "\"\"")}\")";
        return new(sheet.Id, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(destination, new Cell(formula, Style: target?.Style)));
    }

    /// <summary>Explicitly query the supplied provider. Opening, calculating, and saving never call it.</summary>
    public static async Task<ExcelRichValueRefresh> PrepareRichValueRefreshAsync(WorksSession session, Guid sheetId,
        CellAddress address, IExcelRichValueProvider provider, long? expectedRevision = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(provider);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = session.GetSnapshot(expectedRevision);
        if (session.State != WorksSessionState.Ready || !address.IsValid ||
            !WorksheetProtectionPolicy.CanWriteCell(SheetForOutline(GetDocument(session, snapshot.Revision), sheetId), address))
            throw new InvalidOperationException("当前单元格只读或不可用。");
        var cached = GetDataCard(session, sheetId, address, snapshot.Revision);
        if (cached?.Source is not { } source || provider.Provider != source.Provider)
            throw new InvalidOperationException("请选择与当前链接实体相匹配的数据提供器。");
        WorksheetRichValue? next;
        try
        {
            next = await session.RunEditorOperationAsync((engine, ct) =>
                WorksSourceAccess.ReadAsync(engine, snapshot, sheetId, WorksSourceKind.RichValue,
                    new SourceTarget(WorksSourceScope.Resolver, null, address.ToString()),
                    token => provider.FetchAsync(source, token), ct), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or TimeoutException or System.Net.Http.HttpRequestException)
        {
            next = null;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (next is not null)
        {
            next.Validate();
            if (next.Source is not { } updated || !source.MatchesIdentity(updated) || next.TypeName != cached.TypeName ||
                source.CapturedAt is not null && (updated.CapturedAt is null || updated.CapturedAt < source.CapturedAt) ||
                updated.Version == source.Version && next != cached)
                throw new InvalidDataException("返回的实体、类型、版本或采集时间与缓存不匹配。");
        }
        return new(session, sheetId, address, snapshot.Revision, cached, next);
    }

    public static EditResult ApplyRichValueRefresh(WorksSession session, ExcelRichValueRefresh preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (!ReferenceEquals(session, preview.Session) || preview.Replacement is null)
            throw new InvalidOperationException("当前会话没有可应用的刷新结果。");
        return SetRichValue(session, preview.SheetId, preview.Address, preview.Replacement, preview.Revision);
    }
}
