using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jalium.Works.Engine;

namespace Jalium.Works.Excel;

public enum WorksheetCellPasteMode { All, Values, Formulas, Formats }

public readonly record struct WorksheetCellPasteOptions(WorksheetCellPasteMode Mode = WorksheetCellPasteMode.All,
    bool Transpose = false, bool SkipBlanks = false, bool VisibleDestinationOnly = false)
{
    /// <summary>Keeps the original numeric date serial when the workbooks use different date systems.</summary>
    public bool PreserveDateSerials { get; init; }
}

public sealed record WorksheetClipboardCell(Cell? Source, FormulaValue Calculated)
{
    internal bool IsBlank => (Source?.Input.Length ?? 0) == 0 && Calculated.Kind == FormulaValueKind.Blank;

    internal Cell? Materialize(CellStyle? style) => Calculated.ToCell(style);
}

/// <summary>A worksheet selection captured by value. Cells are stored in row-major order at the listed source coordinates.</summary>
public sealed record WorksheetCellClipboard(ImmutableArray<int> Rows, ImmutableArray<int> Columns,
    ImmutableArray<WorksheetClipboardCell> Cells, ImmutableArray<WorksheetMerge> Merges,
    ImmutableArray<WorksheetConditionalFormat> ConditionalFormats, ImmutableArray<CellRange> CompleteSpills,
    WorkbookDateSystem DateSystem)
{
    public const string ClipboardFormat = "Jalium Works Worksheet Cells 1";
    public const int MaximumCells = 20_000;
    private const int MaximumBytes = 24 * 1024 * 1024;
    private const int MaximumCharacters = 4_000_000;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid SourceWorkbookId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookFontTheme? SourceFontTheme { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkbookCellPalette? SourceCellPalette { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceSheetName { get; init; }
    private readonly ImmutableArray<WorksheetClipboardDefinedName> _definedNames = [];
    public ImmutableArray<WorksheetClipboardDefinedName> DefinedNames
    {
        get => _definedNames;
        init => _definedNames = value.IsDefault ? [] : value;
    }

    internal CellRange Bounds => new(new(Rows[0], Columns[0]), new(Rows[^1], Columns[^1]));
    internal WorksheetClipboardCell At(int row, int column) => Cells[row * Columns.Length + column];

    public byte[] Encode()
    {
        Validate();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(this, WorksheetCellClipboardJson.Default.WorksheetCellClipboard);
        return bytes.Length <= MaximumBytes ? bytes : throw InvalidClipboard();
    }

    public static WorksheetCellClipboard Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty || bytes.Length > MaximumBytes) throw InvalidClipboard();
        try
        {
            var source = JsonSerializer.Deserialize(bytes, WorksheetCellClipboardJson.Default.WorksheetCellClipboard) ?? throw InvalidClipboard();
            source.Validate();
            return source;
        }
        catch (JsonException error) { throw new InvalidDataException("剪贴板中的工作表数据无效。", error); }
    }

    /// <summary>Exports the calculated values as tab-separated text for applications that use the standard clipboard format.</summary>
    public string ToDelimitedText()
    {
        Validate();
        var text = new StringBuilder();
        for (int row = 0; row < Rows.Length; row++)
        {
            if (row != 0) text.Append("\r\n");
            for (int column = 0; column < Columns.Length; column++)
            {
                if (column != 0) text.Append('\t');
                text.Append(DelimitedText.Escape(At(row, column).Calculated.Display(culture: CultureInfo.InvariantCulture), '\t'));
            }
        }
        return text.ToString();
    }

    internal void Validate()
    {
        if (!ValidAxis(Rows, CellAddress.RowCount) || !ValidAxis(Columns, CellAddress.ColumnCount) ||
            Cells.IsDefault || (long)Rows.Length * Columns.Length > MaximumCells || Cells.Length != Rows.Length * Columns.Length ||
            !Enum.IsDefined(DateSystem) || CompleteSpills.IsDefault || CompleteSpills.Length > Cells.Length ||
            SourceFontTheme is { IsValid: false } || SourceCellPalette is { IsValid: false })
            throw InvalidClipboard();
        WorksheetMerges.Validate(Merges);
        WorksheetConditionalFormats.Validate(ConditionalFormats);
        foreach (var merge in Merges)
            if (!ContainsWhole(merge.Range, Rows, Columns)) throw InvalidClipboard();
        long characters = 0, spillCells = 0;
        if (SourceSheetName is not null && !WorksheetManagement.ValidName(SourceSheetName) ||
            DefinedNames.Length > WorkbookNames.MaximumNames || !DefinedNames.IsEmpty && (SourceSheetName is null || SourceWorkbookId == Guid.Empty))
            throw InvalidClipboard();
        var nameKeys = new HashSet<(string?, string)>();
        var nameIds = new HashSet<Guid>();
        foreach (var name in DefinedNames)
        {
            if (name?.Definition is not { } definition || !WorkbookNames.Valid(definition) ||
                (name.SheetName is null) != (definition.WorksheetId is null) ||
                name.SheetName is not null && !WorksheetManagement.ValidName(name.SheetName) ||
                !nameKeys.Add((name.SheetName?.ToUpperInvariant(), definition.Name.ToUpperInvariant())) || !nameIds.Add(definition.Id))
                throw InvalidClipboard();
            characters += definition.Formula.Length + definition.Name.Length + (definition.Comment?.Length ?? 0);
            if (characters > MaximumCharacters) throw InvalidClipboard();
        }
        foreach (var range in CompleteSpills)
            if (range.Count < 2 || (spillCells += range.Count) > Cells.Length || !ContainsWhole(range, Rows, Columns)) throw InvalidClipboard();
        for (int index = 0; index < Cells.Length; index++)
        {
            var cell = Cells[index];
            if (cell is null || !Enum.IsDefined(cell.Calculated.Kind) || !double.IsFinite(cell.Calculated.Number) ||
                cell.Calculated.Text is { Length: > 32_767 } || cell.Source?.Style is { } style &&
                (style.Color is { Length: > 32 } || style.Fill is { Length: > 32 }))
                throw InvalidClipboard();
            DocumentValidation.Cell(new(Rows[index / Columns.Length], Columns[index % Columns.Length]), cell.Source);
            characters += (cell.Source?.Input.Length ?? 0) + (cell.Source?.ImportedCache?.Length ?? 0) + (cell.Calculated.Text?.Length ?? 0);
            if (characters > MaximumCharacters) throw InvalidClipboard();
        }
        foreach (var rule in ConditionalFormats)
        {
            if (!rule.Areas.Any(area => area.Intersects(Bounds))) throw InvalidClipboard();
            if (rule.Condition is FormulaCondition formula) characters += formula.Formula.Length;
            else WorksheetConditionalFormats.RewriteFormulas(rule.Condition, text => { characters += text.Length; return text; });
            if (characters > MaximumCharacters) throw InvalidClipboard();
        }
    }

    internal static bool ContainsWhole(CellRange range, ImmutableArray<int> rows, ImmutableArray<int> columns) =>
        CompleteInterval(rows, range.Top, range.Bottom) && CompleteInterval(columns, range.Left, range.Right);

    private static bool CompleteInterval(ImmutableArray<int> axis, int first, int last)
    {
        int index = axis.BinarySearch(first);
        int end = index + last - first;
        return index >= 0 && end < axis.Length && axis[end] == last;
    }

    private static bool ValidAxis(ImmutableArray<int> axis, int limit)
    {
        if (axis.IsDefaultOrEmpty || axis.Length > MaximumCells || axis[0] < 0 || axis[^1] >= limit) return false;
        for (int index = 1; index < axis.Length; index++)
            if (axis[index] <= axis[index - 1]) return false;
        return true;
    }

    private static InvalidDataException InvalidClipboard() => new("剪贴板中的工作表数据无效或超出容量限制。");
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, GenerationMode = JsonSourceGenerationMode.Metadata, MaxDepth = 32,
    IgnoreReadOnlyProperties = true)]
[JsonSerializable(typeof(WorksheetCellClipboard))]
internal sealed partial class WorksheetCellClipboardJson : JsonSerializerContext;
