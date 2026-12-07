using System.Collections.Immutable;
using System.Globalization;

namespace Jalium.Works.Engine;

/// <summary>The active worksheet and the visible worksheets selected in the workbook view.</summary>
public sealed record WorksheetTabSelection(Guid ActiveSheetId, ImmutableArray<Guid> SelectedSheetIds);

internal static class WorksheetTabs
{
    internal static WorksheetTabSelection Normalize(WorkbookDocument book, WorksheetTabSelection? view, int fallbackIndex = 0)
    {
        var visible = book.Sheets.Where(sheet => sheet.IsVisible).Select(sheet => sheet.Id).ToImmutableArray();
        var membership = view is { SelectedSheetIds.IsDefault: false } && view.SelectedSheetIds.Length <= WorksheetManagement.MaximumSheets
            ? view.SelectedSheetIds.ToHashSet() : [];
        var selected = visible.Where(membership.Contains).ToImmutableArray();
        Guid active = view is not null && visible.Contains(view.ActiveSheetId) ? view.ActiveSheetId : selected.FirstOrDefault();
        if (active == Guid.Empty)
            active = book.Sheets.Skip(Math.Max(0, fallbackIndex)).FirstOrDefault(sheet => sheet.IsVisible)?.Id ?? visible[^1];
        return new(active, selected.Contains(active) ? selected : visible.Where(id => id == active || membership.Contains(id)).ToImmutableArray());
    }

    internal static bool Equal(WorksheetTabSelection? first, WorksheetTabSelection? second) =>
        ReferenceEquals(first, second) || first is not null && second is not null && first.ActiveSheetId == second.ActiveSheetId &&
        !first.SelectedSheetIds.IsDefault && !second.SelectedSheetIds.IsDefault && first.SelectedSheetIds.SequenceEqual(second.SelectedSheetIds);

    internal static ImmutableArray<Worksheet> SelectedSheets(WorkbookDocument book, ImmutableArray<Guid> ids)
    {
        if (ids.IsDefaultOrEmpty || ids.Length > book.Sheets.Length)
            throw new ArgumentException("请选择至少一张可见工作表。", nameof(ids));
        var membership = ids.ToHashSet();
        var selected = book.Sheets.Where(sheet => sheet.IsVisible && membership.Contains(sheet.Id)).ToImmutableArray();
        if (selected.Length != ids.Length)
            throw new ArgumentException("工作表选择包含重复、隐藏或不存在的工作表。", nameof(ids));
        return selected;
    }

    internal static ImmutableArray<Worksheet> SelectedGrids(WorkbookDocument book, ImmutableArray<Guid> ids)
    {
        var grids = SelectedSheets(book, ids).Where(sheet => !sheet.IsChartSheet).ToImmutableArray();
        return grids.IsEmpty ? throw new ArgumentException("请选择至少一张含有单元格的工作表。", nameof(ids)) : grids;
    }
}

/// <summary>Moves an existing worksheet before another worksheet, or to the end when no target is given.</summary>
public sealed record MoveWorksheet(Guid SheetId, Guid? BeforeSheetId = null) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var workbook = WorksheetManagement.Workbook(document);
        int index = WorksheetManagement.Index(workbook, SheetId);
        if (BeforeSheetId == SheetId) return workbook;
        int destination = BeforeSheetId is { } target ? WorksheetManagement.Index(workbook, target) : workbook.Sheets.Length;
        if (destination > index) destination--;
        if (destination == index) return workbook;
        var updated = workbook with { Sheets = workbook.Sheets.RemoveAt(index).Insert(destination, workbook.Sheets[index]) };
        WorkbookCellEdits.KeepStructuralBase(workbook, updated);
        return updated;
    }
}

public sealed record SetWorksheetVisibility(Guid SheetId, WorksheetVisibility Visibility) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var workbook = WorksheetManagement.Workbook(document);
        int index = WorksheetManagement.Index(workbook, SheetId);
        var sheet = workbook.Sheets[index];
        if (!Enum.IsDefined(Visibility)) throw new ArgumentOutOfRangeException(nameof(Visibility));
        if (sheet.Visibility == Visibility) return workbook;
        if (sheet.IsVisible && Visibility != WorksheetVisibility.Visible && !workbook.Sheets.Any(other => other.Id != SheetId && other.IsVisible))
            throw new InvalidOperationException("工作簿必须保留一张可见工作表。");
        var updated = workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { Visibility = Visibility }) };
        WorkbookCellEdits.KeepStructuralBase(workbook, updated);
        return updated;
    }
}

/// <summary>Sets the RGB color of a worksheet's tab, or clears it when the color is null.</summary>
public sealed record SetWorksheetTabColor(Guid SheetId, string? Color) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        var workbook = WorksheetManagement.Workbook(document);
        int index = WorksheetManagement.Index(workbook, SheetId);
        var sheet = workbook.Sheets[index];
        if (!WorksheetManagement.ValidTabColor(Color))
            throw new ArgumentException("标签颜色应为 #RRGGBB。", nameof(Color));
        string? color = Color?.ToUpperInvariant();
        if (sheet.TabColor == color) return workbook;
        var updated = workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { TabColor = color }) };
        WorkbookCellEdits.KeepStructuralBase(workbook, updated);
        return updated;
    }
}

internal static class WorksheetManagement
{
    internal const int MaximumSheets = 255;
    internal const int MaximumNameLength = 31;

    internal static WorkbookDocument Workbook(OfficeDocument document) => document as WorkbookDocument ??
        throw new InvalidOperationException("当前文档不是工作簿。");

    internal static int Index(WorkbookDocument workbook, Guid sheetId) =>
        DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == sheetId);

    internal static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name.Length <= MaximumNameLength &&
        name.IndexOfAny([':', '\\', '/', '?', '*', '[', ']']) < 0 && !name.StartsWith('\'') && !name.EndsWith('\'') &&
        !name.Any(char.IsControl) && WorksheetNotes.IsXmlText(name);

    internal static bool ValidTabColor(string? color) => color is null ||
        color is { Length: 7 } && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit);

    internal static string UnusedSheetName(IEnumerable<Worksheet> sheets, string prefix = "Sheet")
    {
        var names = sheets.Select(sheet => sheet.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int index = 1;
        while (names.Contains(prefix + index.ToString(CultureInfo.InvariantCulture))) index++;
        return prefix + index.ToString(CultureInfo.InvariantCulture);
    }
}
