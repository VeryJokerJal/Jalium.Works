using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorksheetPaperSize { A4, A3, A5, Letter, Legal }
public enum WorksheetPageOrientation { Portrait, Landscape }
public enum WorksheetPageOrder { DownThenOver, OverThenDown }

public sealed record WorksheetPageMargins(double Left = .7, double Top = .75, double Right = .7, double Bottom = .75,
    double Header = .3, double Footer = .3);

/// <summary>Paper dimensions in millimeters before applying page orientation.</summary>
public readonly record struct WorksheetPaperDimensions(double WidthMillimeters, double HeightMillimeters)
{
    internal const double PointsPerMillimeter = 72 / 25.4;

    internal (double Width, double Height) Points =>
        (WidthMillimeters * PointsPerMillimeter, HeightMillimeters * PointsPerMillimeter);

    // A fixed output page uses the same bounds as the PDF page reader and writer.
    internal bool IsValid => Points is (>= 1 and <= 14_400, >= 1 and <= 14_400);
}

/// <summary>An inclusive, zero-based worksheet row or column span.</summary>
public readonly record struct WorksheetPrintSpan(int First, int Last)
{
    public static bool TryParseRows(string value, out WorksheetPrintSpan span) => TryParse(value, true, out span);
    public static bool TryParseColumns(string value, out WorksheetPrintSpan span) => TryParse(value, false, out span);

    private static bool TryParse(string value, bool rows, out WorksheetPrintSpan span)
    {
        span = default;
        var fields = value.Split(':', 3, StringSplitOptions.TrimEntries);
        if (fields.Length > 2 || !Parse(fields[0], out int first) || !Parse(fields[^1], out int last) || first > last) return false;
        span = new(first, last);
        return true;

        bool Parse(string field, out int index)
        {
            field = field.TrimStart('$');
            if (rows)
            {
                bool valid = int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out int number);
                index = number - 1;
                return valid && index >= 0 && index < CellAddress.RowCount;
            }
            bool validColumn = CellAddress.TryParse(field + "1", out var address) && field.All(char.IsAsciiLetter);
            index = address.Column;
            return validColumn;
        }
    }
}

public sealed record WorksheetPrintSettings
{
    internal const int MaximumManualBreaks = 1026;
    private CellRange? _printArea;
    private ImmutableArray<CellRange> _multiplePrintAreas;
    private ImmutableArray<int> _manualRowBreaks, _manualColumnBreaks;

    public WorksheetPaperSize Paper { get; init; }
    /// <summary>Explicit dimensions take precedence over the standard paper preset used as a compatibility fallback.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetPaperDimensions? CustomPaper { get; init; }
    public WorksheetPageOrientation Orientation { get; init; }
    /// <summary>Margins in inches.</summary>
    public WorksheetPageMargins Margins { get; init; } = new();
    public int ScalePercent { get; init; } = 100;
    public bool FitToPages { get; init; }
    /// <summary>Zero leaves the corresponding page count unconstrained.</summary>
    public int FitWidth { get; init; } = 1;
    public int FitHeight { get; init; } = 1;
    /// <summary>The print area for settings with one explicit range. Assigning this property replaces all areas.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CellRange? PrintArea
    {
        get => _printArea;
        init
        {
            _printArea = value;
            _multiplePrintAreas = default;
        }
    }
    /// <summary>Explicit ranges in print order. An empty array prints the used range.</summary>
    public ImmutableArray<CellRange> PrintAreas
    {
        get => !_multiplePrintAreas.IsDefault ? _multiplePrintAreas : _printArea is { } area ? [area] : [];
        init
        {
            _printArea = !value.IsDefaultOrEmpty && value.Length == 1 ? value[0] : null;
            _multiplePrintAreas = !value.IsDefaultOrEmpty && value.Length > 1 ? value : default;
        }
    }
    public WorksheetPrintSpan? RepeatRows { get; init; }
    public WorksheetPrintSpan? RepeatColumns { get; init; }
    /// <summary>Ascending, zero-based indices of rows that begin on a new printed page.</summary>
    public ImmutableArray<int> ManualRowBreaks
    {
        get => _manualRowBreaks.IsDefault ? [] : _manualRowBreaks;
        init => _manualRowBreaks = value.IsDefaultOrEmpty ? default : value;
    }
    /// <summary>Ascending, zero-based indices of columns that begin on a new printed page.</summary>
    public ImmutableArray<int> ManualColumnBreaks
    {
        get => _manualColumnBreaks.IsDefault ? [] : _manualColumnBreaks;
        init => _manualColumnBreaks = value.IsDefaultOrEmpty ? default : value;
    }
    public WorksheetPageOrder PageOrder { get; init; }
    public bool PrintGridLines { get; init; }
    public bool PrintHeadings { get; init; }
    public bool Monochrome { get; init; }
    public bool Draft { get; init; }
    public bool CenterHorizontally { get; init; }
    public bool CenterVertically { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorksheetPageBands? PageBands { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FirstPageNumber { get; init; }

    public static bool TryParseArea(string value, out CellRange area)
    {
        area = default;
        var fields = value.Split(':', 3, StringSplitOptions.TrimEntries);
        if (fields.Length > 2 || !CellAddress.TryParse(fields[0], out var first) || !CellAddress.TryParse(fields[^1], out var last)) return false;
        area = new(new(Math.Min(first.Row, last.Row), Math.Min(first.Column, last.Column)),
            new(Math.Max(first.Row, last.Row), Math.Max(first.Column, last.Column)));
        return true;
    }

    public static bool TryParseAreas(string value, out ImmutableArray<CellRange> areas) =>
        TryParseAreas(value.Split([',', '，', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), out areas);

    internal static bool TryParseAreas(IEnumerable<string> references, out ImmutableArray<CellRange> areas)
    {
        var result = ImmutableArray.CreateBuilder<CellRange>();
        foreach (string reference in references)
        {
            if (!TryParseArea(reference, out var area))
            {
                areas = [];
                return false;
            }
            result.Add(area);
        }
        areas = result.ToImmutable();
        return true;
    }

    internal static bool SameValues(WorksheetPrintSettings? first, WorksheetPrintSettings? second) =>
        first == second || first is not null && second is not null &&
        first.PrintAreas.AsSpan().SequenceEqual(second.PrintAreas.AsSpan()) &&
        first.ManualRowBreaks.AsSpan().SequenceEqual(second.ManualRowBreaks.AsSpan()) &&
        first.ManualColumnBreaks.AsSpan().SequenceEqual(second.ManualColumnBreaks.AsSpan()) &&
        first with { PrintAreas = [], ManualRowBreaks = [], ManualColumnBreaks = [] } ==
        second with { PrintAreas = [], ManualRowBreaks = [], ManualColumnBreaks = [] };

    public (double Width, double Height) PaperPoints()
    {
        const double mm = WorksheetPaperDimensions.PointsPerMillimeter;
        var (width, height) = CustomPaper?.Points ?? Paper switch
        {
            WorksheetPaperSize.A3 => (297 * mm, 420 * mm),
            WorksheetPaperSize.A5 => (148 * mm, 210 * mm),
            WorksheetPaperSize.Letter => (8.5 * 72, 11 * 72),
            WorksheetPaperSize.Legal => (8.5 * 72, 14 * 72),
            _ => (210 * mm, 297 * mm)
        };
        return Orientation == WorksheetPageOrientation.Landscape ? (height, width) : (width, height);
    }

    internal WorksheetPageMargins DefaultMarginsForPaper()
    {
        var margins = new WorksheetPageMargins();
        var (width, height) = PaperPoints();
        if ((margins.Left + margins.Right) * 72 >= width) margins = margins with { Left = 0, Right = 0 };
        if ((margins.Top + margins.Bottom) * 72 >= height) margins = margins with { Top = 0, Bottom = 0 };
        return margins;
    }

    internal static void Validate(WorksheetPrintSettings? settings)
    {
        if (settings is null) return;
        var (width, height) = settings.PaperPoints();
        if (!Enum.IsDefined(settings.Paper) || !Enum.IsDefined(settings.Orientation) || !Enum.IsDefined(settings.PageOrder) ||
            settings.CustomPaper is { IsValid: false } ||
            settings.Margins is not { } margins || !Margin(margins.Left) || !Margin(margins.Top) ||
            !Margin(margins.Right) || !Margin(margins.Bottom) || !Margin(margins.Header) || !Margin(margins.Footer) ||
            (margins.Left + margins.Right) * 72 >= width || (margins.Top + margins.Bottom) * 72 >= height)
            throw new InvalidOperationException("纸张、方向、页面顺序或页边距无效。页边距必须保留可打印区域。");
        if (settings.ScalePercent is < 10 or > 400 || settings.FitWidth is < 0 or > 999 || settings.FitHeight is < 0 or > 999 ||
            settings.FitToPages && settings.FitWidth == 0 && settings.FitHeight == 0)
            throw new InvalidOperationException("缩放比例需为 10–400%。适合页数的宽或高至少有一项为 1–999 页。");
        if (settings.PrintAreas.Any(area => !area.Start.IsValid || !area.End.IsValid) ||
            !ValidSpan(settings.RepeatRows, CellAddress.RowCount) || !ValidSpan(settings.RepeatColumns, CellAddress.ColumnCount))
            throw new InvalidOperationException("打印区域或重复标题超出工作表范围。");
        ValidateBreaks(settings.ManualRowBreaks, CellAddress.RowCount);
        ValidateBreaks(settings.ManualColumnBreaks, CellAddress.ColumnCount);
        if (settings.FirstPageNumber is < 1 or > 100_000)
            throw new ArgumentException("起始页码必须为 1–100,000。");
        settings.PageBands?.Validate();
    }

    private static bool Margin(double value) => double.IsFinite(value) && value >= 0;

    private static void ValidateBreaks(ImmutableArray<int> indices, int limit)
    {
        if (indices.Length > MaximumManualBreaks)
            throw new ArgumentException("每个方向最多可设置 1,026 个手动分页符。");
        int previous = 0;
        foreach (int index in indices)
        {
            if (index <= previous || index >= limit)
                throw new ArgumentException("分页符必须按升序排列，每个行列边界只允许一个分页符。");
            previous = index;
        }
    }

    private static bool ValidSpan(WorksheetPrintSpan? span, int limit) =>
        span is not { } value || value.First >= 0 && value.First <= value.Last && value.Last < limit;
}

public sealed record SetWorksheetPrintSettings(Guid SheetId, WorksheetPrintSettings? Settings) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [SheetId];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook)
            throw new InvalidOperationException("当前文档不是工作簿。");
        int index = DocumentValidation.IndexOf(workbook.Sheets, sheet => sheet.Id == SheetId);
        var sheet = workbook.Sheets[index];
        WorksheetPrintSettings.Validate(Settings);
        if (sheet.IsChartSheet && !WorksheetChartSheets.ValidPrintSettings(Settings))
            throw new InvalidOperationException("图表工作表按单页打印，支持纸张、方向、页边距和页眉页脚设置。");
        return WorksheetPrintSettings.SameValues(Settings, sheet.PrintSettings) ? workbook :
            workbook with { Sheets = workbook.Sheets.SetItem(index, sheet with { PrintSettings = Settings }) };
    }
}
