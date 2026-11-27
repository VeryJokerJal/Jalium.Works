using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

public static partial class ExcelSdk
{
    /// <summary>Formats a canonical workbook formula using the requested language and separators.</summary>
    public static string LocalizeFormula(string formula, WorksheetFormulaLocale locale,
        WorkbookDocument? workbook = null, Guid? sheetId = null) =>
        WorkbookCalculation.LocalizeFormula(formula, locale, workbook, sheetId);

    /// <summary>Converts localized formula text for storage. Pass worksheet context to preserve its defined names.</summary>
    public static bool TryCanonicalFormula(string formula, WorksheetFormulaLocale locale, out string canonical,
        WorkbookDocument? workbook = null, Guid? sheetId = null) =>
        WorkbookCalculation.TryCanonicalFormula(formula, locale, out canonical, workbook, sheetId);

    /// <summary>Reads a formula at the requested revision in the requested locale, or null for a nonformula cell.</summary>
    public static string? GetLocalizedFormula(WorksSession session, Guid sheetId, CellAddress address,
        WorksheetFormulaLocale locale, long? revision = null)
    {
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var workbook = GetDocument(session, revision);
        var sheet = SheetForOutline(workbook, sheetId);
        var cell = sheet.Cells.GetValueOrDefault(address);
        return cell is { IsFormula: true } && WorksheetProtectionPolicy.CanShowFormula(sheet, address)
            ? LocalizeFormula(cell.Input, locale, workbook, sheetId) : null;
    }

    /// <summary>Stores a localized formula as a canonical, revision-checked cell edit.</summary>
    public static EditResult SetLocalizedFormula(WorksSession session, Guid sheetId, CellAddress address,
        string formula, WorksheetFormulaLocale locale, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(formula);
        if (!address.IsValid) throw new ArgumentOutOfRangeException(nameof(address));
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook)
            throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var sheet = SheetForOutline(workbook, sheetId);
        if (!formula.StartsWith('=') || !TryCanonicalFormula(formula, locale, out var canonical, workbook, sheetId))
            throw new ArgumentException("请输入符合所选语言语法、以 = 开头的公式。", nameof(formula));
        var previous = sheet.Cells.GetValueOrDefault(address);
        var cell = new Cell(canonical, Style: previous?.Style);
        var edit = new SetCells(sheetId, ImmutableDictionary<CellAddress, Cell?>.Empty.Add(address, cell));
        return session.ApplyCommands(new(session.DocumentId, snapshot.Revision, Guid.NewGuid(), "excel.formula", [edit]));
    }
}
