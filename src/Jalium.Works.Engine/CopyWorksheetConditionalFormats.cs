using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public readonly record struct WorksheetConditionalFormatCopyPreview(CellRange Destination, int CopiedRules, int AffectedRules);

/// <summary>Copies the conditional rules intersecting a rectangle. Formula references are rebased to each new range.</summary>
public sealed record CopyWorksheetConditionalFormats(Guid SourceSheetId, CellRange Source, Guid DestinationSheetId,
    CellAddress Destination, Guid CopyId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [DestinationSheetId];

    public WorksheetConditionalFormatCopyPreview Preview(WorkbookDocument workbook) => Prepare(workbook).Preview;

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        var (sheetIndex, _, rules) = Prepare(workbook);
        var sheet = workbook.Sheets[sheetIndex];
        return sheet.ConditionalFormats.SequenceEqual(rules) ? workbook :
            workbook with { Sheets = workbook.Sheets.SetItem(sheetIndex, sheet with { ConditionalFormats = rules }) };
    }

    private (int Index, WorksheetConditionalFormatCopyPreview Preview, ImmutableArray<WorksheetConditionalFormat> Rules) Prepare(
        WorkbookDocument workbook)
    {
        ArgumentNullException.ThrowIfNull(workbook);
        if (!Source.Start.IsValid || !Source.End.IsValid || !Destination.IsValid || CopyId == Guid.Empty)
            throw new ArgumentException("条件格式复制的来源、位置或标识无效。");
        var last = new CellAddress(Destination.Row + Source.Bottom - Source.Top, Destination.Column + Source.Right - Source.Left);
        if (!last.IsValid) throw new ArgumentOutOfRangeException(nameof(Destination), "条件格式复制超出工作表边界。");
        int sourceIndex = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SourceSheetId);
        int targetIndex = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == DestinationSheetId);
        var target = new CellRange(Destination, last);
        var existing = workbook.Sheets[targetIndex].ConditionalFormats;
        int rowShift = Destination.Row - Source.Top, columnShift = Destination.Column - Source.Left;
        if (sourceIndex == targetIndex && rowShift == 0 && columnShift == 0)
            return (targetIndex, new(target, 0, 0), existing);

        var result = ImmutableArray.CreateBuilder<WorksheetConditionalFormat>();
        foreach (var rule in workbook.Sheets[sourceIndex].ConditionalFormats)
        {
            var areas = rule.Areas.Select(area => Intersection(area, Source))
                .OfType<CellRange>().Select(Shift).ToImmutableArray();
            if (areas.IsEmpty) continue;
            var id = StableIds.From(CopyId.ToString("N"), $"conditional:{SourceSheetId:N}:{rule.Id:N}");
            result.Add(Reanchor(rule, areas) with { Id = id });
        }
        int copied = result.Count;
        if (copied == 0) return (targetIndex, new(target, 0, 0), existing);
        WorksheetProtectionPolicy.CheckCommand(workbook, this);
        int affected = 0;
        foreach (var rule in existing)
        {
            if (!rule.Areas.Any(area => area.Intersects(target)))
            {
                result.Add(rule);
                continue;
            }
            affected++;
            var remaining = rule.Areas.SelectMany(area => Except(area, target)).ToImmutableArray();
            if (!remaining.IsEmpty) result.Add(Reanchor(rule, remaining));
        }
        var updated = result.ToImmutable();
        WorksheetConditionalFormats.Validate(updated);
        return (targetIndex, new(target, copied, affected), updated);

        CellRange Shift(CellRange area) => new(new(area.Top + rowShift, area.Left + columnShift),
            new(area.Bottom + rowShift, area.Right + columnShift));
    }

    internal static WorksheetConditionalFormat Reanchor(WorksheetConditionalFormat rule, ImmutableArray<CellRange> areas)
    {
        var old = rule.Areas[0];
        var first = areas[0];
        var condition = rule.Condition is FormulaCondition formula
            ? formula with { Formula = WorkbookReferences.Relocate(formula.Formula, first.Top - old.Top, first.Left - old.Left) }
            : rule.Condition;
        return rule with { Areas = areas, Condition = condition };
    }

    internal static CellRange? Intersection(CellRange first, CellRange second) =>
        first.Intersects(second) ? Rect(Math.Max(first.Top, second.Top), Math.Max(first.Left, second.Left),
            Math.Min(first.Bottom, second.Bottom), Math.Min(first.Right, second.Right)) : null;

    internal static IEnumerable<CellRange> Except(CellRange area, CellRange removed)
    {
        if (Intersection(area, removed) is not { } overlap)
        {
            yield return area;
            yield break;
        }
        // Keep the first remaining top-left cell as the formula anchor.
        if (area.Top < overlap.Top) yield return Rect(area.Top, area.Left, overlap.Top - 1, area.Right);
        if (area.Left < overlap.Left) yield return Rect(overlap.Top, area.Left, overlap.Bottom, overlap.Left - 1);
        if (area.Right > overlap.Right) yield return Rect(overlap.Top, overlap.Right + 1, overlap.Bottom, area.Right);
        if (area.Bottom > overlap.Bottom) yield return Rect(overlap.Bottom + 1, area.Left, area.Bottom, area.Right);
    }

    private static CellRange Rect(int top, int left, int bottom, int right) => new(new(top, left), new(bottom, right));
}
