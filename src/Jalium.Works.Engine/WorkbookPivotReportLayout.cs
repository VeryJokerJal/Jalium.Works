using System.Collections.Immutable;

namespace Jalium.Works.Engine;

public enum WorkbookPivotReportForm { Compact, Outline, Tabular }
public enum WorkbookPivotSubtotalPosition { None, Top, Bottom }

/// <summary>Display settings for a row field, indexed by its source field.</summary>
public sealed record WorkbookPivotRowFieldLayout(int Field, bool RepeatLabel = false,
    WorkbookPivotSubtotalPosition Subtotal = WorkbookPivotSubtotalPosition.None);

/// <summary>The row geometry and per-field display options of a pivot report.</summary>
public sealed record WorkbookPivotReportLayout(WorkbookPivotReportForm Form)
{
    public ImmutableArray<WorkbookPivotRowFieldLayout> RowFields { get; init; } = [];

    /// <summary>Applies a common label setting and subtotal position to the current row fields.</summary>
    public static WorkbookPivotReportLayout Uniform(WorkbookPivotReportForm form, ImmutableArray<int> rowFields,
        bool repeatLabels = false, WorkbookPivotSubtotalPosition subtotals = WorkbookPivotSubtotalPosition.None)
    {
        if (!Enum.IsDefined(form) || !Enum.IsDefined(subtotals) || rowFields.IsDefault ||
            form == WorkbookPivotReportForm.Tabular && subtotals == WorkbookPivotSubtotalPosition.Top)
            throw new ArgumentException("透视表报表版式或分类汇总位置无效。");
        return new(form)
        {
            RowFields = [.. rowFields.Select((field, index) => new WorkbookPivotRowFieldLayout(field, repeatLabels,
                index + 1 < rowFields.Length ? subtotals : WorkbookPivotSubtotalPosition.None))
                .Where(field => field.RepeatLabel || field.Subtotal != WorkbookPivotSubtotalPosition.None)]
        };
    }
}

public static partial class WorkbookPivots
{
    internal static WorkbookPivotReportLayout? RetainReportLayout(WorkbookPivotReportLayout? layout, ImmutableArray<int> fields)
    {
        if (layout is null) return null;
        if (layout.RowFields.IsDefault) throw new WorksheetPivotException("透视表的报表行字段设置无效。");
        var retained = layout.RowFields
            .Where(item => fields.Contains(item.Field))
            .Select(item => item.Field == fields[^1] ? item with { Subtotal = WorkbookPivotSubtotalPosition.None } : item)
            .Where(item => item.RepeatLabel || item.Subtotal != WorkbookPivotSubtotalPosition.None)
            .ToImmutableArray();
        return layout.RowFields.SequenceEqual(retained) ? layout : layout with { RowFields = retained };
    }

    private static bool ValidReportLayout(WorkbookPivotDefinition definition)
    {
        if (definition.ReportLayout is not { } layout) return true;
        if (!Enum.IsDefined(layout.Form) || layout.RowFields.IsDefault) return false;
        var fields = new HashSet<int>();
        foreach (var option in layout.RowFields)
            if (option is null || !definition.RowFields.Contains(option.Field) || !fields.Add(option.Field) ||
                !Enum.IsDefined(option.Subtotal) ||
                option.Subtotal != WorkbookPivotSubtotalPosition.None && option.Field == definition.RowFields[^1] ||
                option.Subtotal == WorkbookPivotSubtotalPosition.Top && layout.Form == WorkbookPivotReportForm.Tabular)
                return false;
        return true;
    }

    private static bool EqualReportLayout(WorkbookPivotReportLayout? left, WorkbookPivotReportLayout? right) =>
        ReferenceEquals(left, right) ||
        left is not null && right is not null && left.Form == right.Form && left.RowFields.SequenceEqual(right.RowFields);
}
