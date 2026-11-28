using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$condition")]
[JsonDerivedType(typeof(CellValueCondition), "value")]
[JsonDerivedType(typeof(CellTextCondition), "text")]
[JsonDerivedType(typeof(DuplicateValueCondition), "uniqueness")]
[JsonDerivedType(typeof(RankedValueCondition), "rank")]
[JsonDerivedType(typeof(AverageValueCondition), "average")]
[JsonDerivedType(typeof(FormulaCondition), "formula")]
[JsonDerivedType(typeof(ColorScaleCondition), "colorScale")]
[JsonDerivedType(typeof(DataBarCondition), "dataBar")]
[JsonDerivedType(typeof(IconSetCondition), "iconSet")]
public abstract record WorksheetCondition;

public sealed record CellValueCondition(WorksheetValidationOperator Operator, double First, double? Second = null) : WorksheetCondition;
public enum CellTextConditionMode { Contains, NotContains, BeginsWith, EndsWith }
public sealed record CellTextCondition(string Text, CellTextConditionMode Mode = CellTextConditionMode.Contains) : WorksheetCondition;
public sealed record DuplicateValueCondition(bool Duplicates = true) : WorksheetCondition;
public sealed record RankedValueCondition(int Rank, bool Bottom = false, bool Percent = false) : WorksheetCondition;
public sealed record AverageValueCondition(bool Below = false, bool Inclusive = false) : WorksheetCondition;
public sealed record FormulaCondition(string Formula) : WorksheetCondition;

public sealed record ConditionalCellFormat(string? Fill = null, string? Color = null, bool? Bold = null, bool? Italic = null);

public sealed record WorksheetConditionalFormat(Guid Id, ImmutableArray<CellRange> Areas, WorksheetCondition Condition,
    ConditionalCellFormat Format, bool StopIfTrue = false);

public sealed record SetWorksheetConditionalFormats(Guid SheetId, ImmutableArray<WorksheetConditionalFormat> Rules) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, item => item.Id == SheetId);
        var sheet = workbook.Sheets[index];
        WorksheetConditionalFormats.Validate(Rules);
        return Rules.SequenceEqual(sheet.ConditionalFormats) ? workbook :
            workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { ConditionalFormats = Rules }) };
    }
}

internal static class WorksheetConditionalFormats
{
    internal const int MaximumRules = 2048;
    internal const int MaximumAreas = 64;

    internal static void Validate(ImmutableArray<WorksheetConditionalFormat> rules)
    {
        if (rules.IsDefault || rules.Length > MaximumRules)
            throw new InvalidDataException("条件格式规则数量超出预算。");
        var ids = new HashSet<Guid>();
        foreach (var rule in rules)
            if (rule is null || !IsValid(rule) || !ids.Add(rule.Id))
                throw new InvalidDataException("条件格式规则、区域或样式无效。");
    }

    internal static bool IsValid(WorksheetConditionalFormat rule)
    {
        if (rule.Id == Guid.Empty || rule.Areas.IsDefaultOrEmpty || rule.Areas.Length > MaximumAreas ||
            rule.Format is null || !IsColor(rule.Format.Fill) || !IsColor(rule.Format.Color))
            return false;
        for (int index = 0; index < rule.Areas.Length; index++)
        {
            var area = rule.Areas[index];
            if (!area.Start.IsValid || !area.End.IsValid) return false;
            for (int earlier = 0; earlier < index; earlier++)
                if (area.Intersects(rule.Areas[earlier])) return false;
        }
        return rule.Condition switch
        {
            CellValueCondition value => Enum.IsDefined(value.Operator) && double.IsFinite(value.First) &&
                (value.Operator is WorksheetValidationOperator.Between or WorksheetValidationOperator.NotBetween
                    ? value.Second is { } second && double.IsFinite(second) && value.First <= second : value.Second is null),
            CellTextCondition text => Enum.IsDefined(text.Mode) && text.Text is { Length: >= 1 and <= 255 } && !text.Text.Any(char.IsControl),
            RankedValueCondition rank => rank.Rank >= 1 && rank.Rank <= (rank.Percent ? 100 : 1000),
            DuplicateValueCondition or AverageValueCondition => true,
            FormulaCondition formula => formula.Formula is { Length: >= 2 and <= 8193 } && formula.Formula.StartsWith('='),
            ColorScaleCondition scale => !scale.Stops.IsDefault && scale.Stops.Length is 2 or 3 &&
                ThresholdsValid(scale.Stops.Select(stop => stop.Threshold).ToArray()) &&
                scale.Stops.All(stop => stop.Color is not null && IsColor(stop.Color)),
            DataBarCondition bar => ThresholdsValid([bar.Minimum, bar.Maximum]) && bar.Color is not null && IsColor(bar.Color) &&
                bar.MinimumLength is >= 0 and <= 100 && bar.MaximumLength is >= 0 and <= 100 && bar.MinimumLength <= bar.MaximumLength,
            IconSetCondition icons => Enum.IsDefined(icons.Set) && !icons.Thresholds.IsDefault &&
                icons.Thresholds.Length == WorksheetIconSets.LevelCount(icons.Set) && ThresholdsValid(icons.Thresholds) &&
                (!icons.NeedsExtendedXlsx || rule.Format == new ConditionalCellFormat()) &&
                !icons.CustomIcons.IsDefault && (icons.CustomIcons.IsEmpty || icons.CustomIcons.Length == icons.Thresholds.Length &&
                    icons.CustomIcons.All(icon => icon is null || WorksheetIconSets.Contains(icon.Value))),
            _ => false
        };
    }

    private static bool ThresholdsValid(IReadOnlyList<WorksheetConditionalThreshold> thresholds)
    {
        for (int index = 0; index < thresholds.Count; index++)
        {
            var threshold = thresholds[index];
            if (!double.IsFinite(threshold.Value) || (threshold.Kind switch
            {
                WorksheetThresholdKind.Minimum => index != 0 || threshold.Value != 0,
                WorksheetThresholdKind.Maximum => index != thresholds.Count - 1 || threshold.Value != 0,
                WorksheetThresholdKind.Number => false,
                WorksheetThresholdKind.Percent or WorksheetThresholdKind.Percentile => threshold.Value is < 0 or > 100,
                _ => true
            }) || index > 0 && threshold.Kind == thresholds[index - 1].Kind && threshold.Value < thresholds[index - 1].Value)
                return false;
        }
        return true;
    }

    internal static bool IsColor(string? color)
        => color is null || color.Length == 7 && color[0] == '#' && color.Skip(1).All(char.IsAsciiHexDigit);
}
