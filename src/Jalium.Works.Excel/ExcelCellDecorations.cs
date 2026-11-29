using System.Collections.Immutable;
using Jalium.Works.Engine;
using Jalium.Works.Sdk;

namespace Jalium.Works.Excel;

[Flags]
public enum ExcelBorderPlacement
{
    None = 0, Top = 1, Right = 2, Bottom = 4, Left = 8, InsideHorizontal = 16, InsideVertical = 32,
    DiagonalDown = 64, DiagonalUp = 128,
    Outline = Top | Right | Bottom | Left,
    Inside = InsideHorizontal | InsideVertical,
    All = Outline | Inside | DiagonalDown | DiagonalUp
}

/// <summary>Fields to change in one edit. A null border or fill clears the selected formatting.</summary>
public readonly record struct ExcelCellDecoration(ExcelBorderPlacement Placement = ExcelBorderPlacement.None,
    WorksheetCellBorder? Border = null, bool ChangeFill = false, WorksheetPatternFill? Fill = null);

public static partial class ExcelSdk
{
    public static EditResult SetCellDecoration(WorksSession session, Guid sheetId, CellRange range, ExcelCellDecoration decoration,
        long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        if (snapshot.Document is not WorkbookDocument workbook) throw new ArgumentException("当前文档不是工作簿。", nameof(session));
        var edit = PrepareCellDecoration(SheetForOutline(workbook, sheetId), WorksheetSelection.Single(range),
            workbook.CellPalette ?? WorkbookCellPalette.Default, decoration);
        return session.ApplyCommands(new(workbook.Id, snapshot.Revision, Guid.NewGuid(), "excel.cellDecoration", [edit]));
    }

    public static EditResult SetCellPalette(WorksSession session, WorkbookCellPalette? palette, long? expectedRevision = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var snapshot = session.GetSnapshot(expectedRevision);
        return session.ApplyCommands(new(snapshot.Document.Id, snapshot.Revision, Guid.NewGuid(), "excel.cellPalette",
            [new SetWorkbookCellPalette(palette)]));
    }

    internal static SetCells PrepareCellDecoration(Worksheet sheet, WorksheetSelection selection, WorkbookCellPalette palette,
        ExcelCellDecoration decoration)
    {
        if ((decoration.Placement & ~ExcelBorderPlacement.All) != 0 || decoration.Border?.IsValid == false ||
            decoration.Fill?.IsValid == false)
            throw new ArgumentException("边框、图案或颜色设置无效。", nameof(decoration));
        if (!sheet.Merges.IsEmpty)
            selection = WorksheetSelection.Create(selection.Areas.Select(sheet.ExpandMergedSelection));
        if (selection.CellCount > MaximumFormattedCells)
            throw new ArgumentOutOfRangeException(nameof(selection), "一次最多可设置 20,000 个单元格的格式。");
        var pending = new Dictionary<CellAddress, CellStyle>();
        var border = decoration.Border;
        var pattern = decoration.Fill;
        string? fill = pattern?.BaseColor(palette);
        if (pattern is { Pattern: WorksheetFillPattern.Solid, Foreground: { Source: WorksheetColorSource.Rgb, Tint: 0 } })
            pattern = null;
        const ExcelBorderPlacement diagonal = ExcelBorderPlacement.DiagonalUp | ExcelBorderPlacement.DiagonalDown;

        foreach (var address in selection.Addresses())
        {
            if (decoration.ChangeFill) pending[address] = StyleAt(address) with { Fill = fill, PatternFill = pattern };
            if (decoration.Placement == ExcelBorderPlacement.None) continue;
            var merge = sheet.Merges.IsEmpty ? null : sheet.MergeAt(address);
            var above = new CellAddress(address.Row - 1, address.Column);
            var below = new CellAddress(address.Row + 1, address.Column);
            var left = new CellAddress(address.Row, address.Column - 1);
            var right = new CellAddress(address.Row, address.Column + 1);
            if (Has(ExcelBorderPlacement.Top) && !selection.Contains(above))
                Pair(address, above, ExcelBorderPlacement.Top, ExcelBorderPlacement.Bottom);
            if (Has(ExcelBorderPlacement.Left) && !selection.Contains(left))
                Pair(address, left, ExcelBorderPlacement.Left, ExcelBorderPlacement.Right);
            if (selection.Contains(below) ? Has(ExcelBorderPlacement.InsideHorizontal) && merge?.Range.Contains(below) != true
                : Has(ExcelBorderPlacement.Bottom))
                Pair(address, below, ExcelBorderPlacement.Bottom, ExcelBorderPlacement.Top);
            if (selection.Contains(right) ? Has(ExcelBorderPlacement.InsideVertical) && merge?.Range.Contains(right) != true
                : Has(ExcelBorderPlacement.Right))
                Pair(address, right, ExcelBorderPlacement.Right, ExcelBorderPlacement.Left);
            if ((decoration.Placement & diagonal) != 0 && (merge is null || merge.Anchor == address))
            {
                var value = StyleAt(address).Borders ?? new();
                bool up = Has(ExcelBorderPlacement.DiagonalUp) ? border is not null : value.DiagonalUp;
                bool down = Has(ExcelBorderPlacement.DiagonalDown) ? border is not null : value.DiagonalDown;
                SetBorder(address, value with { DiagonalUp = up, DiagonalDown = down,
                    Diagonal = up || down ? border ?? value.Diagonal : null });
            }

            void Pair(CellAddress first, CellAddress second, ExcelBorderPlacement side, ExcelBorderPlacement opposite)
            {
                Write(first, side);
                if (second.IsValid) Write(second, opposite);
            }
        }

        var changes = ImmutableDictionary.CreateBuilder<CellAddress, Cell?>();
        foreach (var (address, style) in pending)
        {
            var original = sheet.Cells.GetValueOrDefault(address);
            var stored = style == new CellStyle() && sheet.Protection is null ? null : style;
            if ((original?.Style ?? new CellStyle()) == style) continue;
            if (stored is null && original is { Input.Length: 0, ValueKind: CellValueKind.Auto, ImportedCache: null })
                changes[address] = null;
            else changes[address] = (original ?? new Cell("")) with { Style = stored };
        }
        return new(sheet.Id, changes.ToImmutable());

        bool Has(ExcelBorderPlacement placement) => (decoration.Placement & placement) != 0;
        CellStyle StyleAt(CellAddress cell) => pending.GetValueOrDefault(cell) ?? sheet.Cells.GetValueOrDefault(cell)?.Style ?? new();

        void SetBorder(CellAddress cell, WorksheetCellBorders value) =>
            pending[cell] = StyleAt(cell) with { Borders = value.IsEmpty ? null : value };

        void Write(CellAddress cell, ExcelBorderPlacement side)
        {
            var merge = sheet.Merges.IsEmpty ? null : sheet.MergeAt(cell);
            WriteSide(cell, side);
            if (merge is not null && cell != merge.Anchor && selection.Contains(merge.Anchor) &&
                side is ExcelBorderPlacement.Right or ExcelBorderPlacement.Bottom)
                WriteSide(merge.Anchor, side);
        }

        void WriteSide(CellAddress cell, ExcelBorderPlacement side)
        {
            var value = StyleAt(cell).Borders ?? new();
            SetBorder(cell, side switch
            {
                ExcelBorderPlacement.Top => value with { Top = border },
                ExcelBorderPlacement.Left => value with { Left = border },
                ExcelBorderPlacement.Right => value with { Right = border },
                _ => value with { Bottom = border }
            });
        }
    }
}
