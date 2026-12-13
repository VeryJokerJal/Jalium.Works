using System.Collections.Immutable;
using System.Globalization;
using System.Xml;

namespace Jalium.Works.Engine;

/// <summary>The Office references for one series. The chart separately stores the last available values.</summary>
public sealed record SlideChartWorkbookSeries(string? Values, string? Categories, string? Name);

/// <summary>An external workbook relationship and the time Works last refreshed its cached data.</summary>
public sealed record SlideChartWorkbookLink(string Target, ImmutableArray<SlideChartWorkbookSeries> Series,
    DateTimeOffset? RefreshedAt = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanRefresh => !Series.IsDefaultOrEmpty && Series.All(series => series is not null &&
        SlideChartWorkbookRange.TryRead(series.Values, out _) &&
        (series.Categories is null || SlideChartWorkbookRange.TryRead(series.Categories, out _)) &&
        (series.Name is null || SlideChartWorkbookRange.TryRead(series.Name, out var name) && name.Cells.Count == 1));

    internal static string? NormalizeTarget(string? target)
    {
        if (TextPictureLinks.Normalize(target) is not { } normalized ||
            normalized.IndexOfAny(['?', '#']) >= 0 || !IsWorkbookName(normalized))
            return null;
        return normalized;
    }

    internal static bool IsWorkbookName(string path) => path.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".xlsm", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".xlsb", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".xls", StringComparison.OrdinalIgnoreCase);

    internal static bool CanReplaceCache(SlideChart before, SlideChart after) =>
        before.WorkbookLink is { } original && after.WorkbookLink is { } updated &&
        original.Target == updated.Target && original.Series.SequenceEqual(updated.Series) &&
        before.Series.Length == after.Series.Length && before.Series.Zip(after.Series).All(pair => pair.First.Color == pair.Second.Color) &&
        after with { Series = before.Series, Categories = before.Categories, WorkbookLink = before.WorkbookLink } == before;

    internal bool Matches(SlideChartWorkbookLink? other) =>
        other is not null && Target == other.Target && RefreshedAt == other.RefreshedAt && Series.SequenceEqual(other.Series);

    internal void Validate(int seriesCount)
    {
        if (NormalizeTarget(Target) is not { } normalized || normalized != Target || Series.IsDefault || Series.Length != seriesCount ||
            Series.Any(series => series is null || !ValidReference(series.Values) ||
                !ValidReference(series.Categories) || !ValidReference(series.Name)))
            throw new InvalidDataException("图表的工作簿关系或源引用无效。");
    }

    private static bool ValidReference(string? reference)
    {
        if (reference is null) return true;
        if (reference.Length is < 2 or > 4096 || reference[0] != '=') return false;
        try { XmlConvert.VerifyXmlChars(reference); return true; }
        catch (XmlException) { return false; }
    }
}

internal readonly record struct SlideChartWorkbookRange(string Sheet, CellRange Cells)
{
    internal static bool TryRead(string? formula, out SlideChartWorkbookRange result)
    {
        result = default;
        if (formula is null || formula.Length < 5 || formula[0] != '=') return false;
        int separator = formula.LastIndexOf('!');
        if (separator <= 1 || !TryReadCells(formula.AsSpan(separator + 1), out var cells) ||
            cells.Top != cells.Bottom && cells.Left != cells.Right || cells.Count > SlideChart.MaximumCategories)
            return false;

        string qualifier = formula[1..separator];
        if (qualifier.StartsWith('\''))
        {
            if (qualifier.Length < 3 || !qualifier.EndsWith('\'')) return false;
            qualifier = qualifier[1..^1];
            if (qualifier.Replace("''", "", StringComparison.Ordinal).Contains('\'')) return false;
            qualifier = qualifier.Replace("''", "'", StringComparison.Ordinal);
        }
        // Excel places the workbook name in brackets. Refresh always uses the explicitly selected workbook.
        int workbook = qualifier.LastIndexOf(']');
        if (workbook >= 0)
        {
            if (!qualifier.AsSpan(0, workbook).Contains('[')) return false;
            qualifier = qualifier[(workbook + 1)..];
        }
        if (!ValidSheet(qualifier)) return false;
        result = new(qualifier, cells);
        return true;
    }

    internal static bool ValidSheet(string? name) => name is { Length: > 0 and <= 31 } &&
        !string.IsNullOrWhiteSpace(name) && name.IndexOfAny([':', '\\', '/', '?', '*', '[', ']']) < 0 &&
        !name.Any(char.IsControl);

    internal static bool TryReadCells(ReadOnlySpan<char> text, out CellRange range)
    {
        range = default;
        int separator = text.IndexOf(':');
        if (!CellAddress.TryParse(separator < 0 ? text : text[..separator], out var first)) return false;
        var last = first;
        if (separator >= 0 && !CellAddress.TryParse(text[(separator + 1)..], out last)) return false;
        range = new(first, last);
        return true;
    }

    internal string Reference(string? bookName)
    {
        string sheet = (bookName is null ? Sheet : "[" + bookName + "]" + Sheet).Replace("'", "''", StringComparison.Ordinal);
        string first = Address(Cells.Top, Cells.Left), last = Address(Cells.Bottom, Cells.Right);
        return "='" + sheet + "'!" + first + (first == last ? "" : ":" + last);

        static string Address(int row, int column) =>
            "$" + CellAddress.ColumnLabel(column) + "$" + (row + 1).ToString(CultureInfo.InvariantCulture);
    }
}
