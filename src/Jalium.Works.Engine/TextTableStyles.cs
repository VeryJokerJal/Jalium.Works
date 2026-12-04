using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

[Flags]
public enum TextTableLook
{
    None = 0,
    FirstRow = 1, LastRow = 2, FirstColumn = 4, LastColumn = 8, BandedRows = 16, BandedColumns = 32
}

public enum TextTableStyleRegion
{
    WholeTable,
    OddRows, EvenRows, OddColumns, EvenColumns,
    FirstColumn, LastColumn, FirstRow, LastRow,
    TopLeft, TopRight, BottomLeft, BottomRight
}

/// <summary>Shading and inherited text formatting. A null value inherits. "auto" clears shading.</summary>
public sealed record TextTableStyleFormat(string? TableFill = null, string? CellFill = null, TextStyleProperties? Text = null,
    TextTableBorders? TableBorders = null, TextTableBorders? CellBorders = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? KeepRowTogether { get; init; }

    internal bool IsEmpty => TableFill is null && CellFill is null && Text is null && TableBorders is null && CellBorders is null &&
        KeepRowTogether is null;
    internal bool IsValid => TextTableStyleResolver.ValidFill(TableFill) && TextTableStyleResolver.ValidFill(CellFill) &&
        TextStyleResolver.ValidProperties(Text) && Text?.OutlineLevel is null && Text?.SpaceBefore is null && Text?.SpaceAfter is null &&
        TableBorders?.IsValid(cell: false) != false && CellBorders?.IsValid(cell: true) != false;

    internal static TextTableStyleFormat Cascade(TextTableStyleFormat previous, TextTableStyleFormat? next) =>
        next is null ? previous : new(next.TableFill ?? previous.TableFill, next.CellFill ?? previous.CellFill,
            next.Text is null ? previous.Text : TextStyleResolver.Cascade(previous.Text ?? new(), next.Text),
            TextTableBorders.Cascade(previous.TableBorders, next.TableBorders), TextTableBorders.Cascade(previous.CellBorders, next.CellBorders))
        {
            KeepRowTogether = next.KeepRowTogether ?? previous.KeepRowTogether
        };
}

public sealed record TextTableStyleOverride(TextTableStyleRegion Region, TextTableStyleFormat Format);

public sealed record TextTableStyle(string Id, string Name, string? BasedOn = null, TextTableStyleFormat? Properties = null,
    int? RowBandSize = null, int? ColumnBandSize = null)
{
    public ImmutableArray<TextTableStyleOverride> Overrides { get; init; } = [];

    internal TextTableStyleFormat? BaseFormat
    {
        get
        {
            var whole = Overrides.FirstOrDefault(region => region.Region == TextTableStyleRegion.WholeTable)?.Format;
            return whole is null ? Properties : TextTableStyleFormat.Cascade(Properties ?? new(), whole);
        }
    }
}

public sealed record TextTableStyleSheet(ImmutableArray<TextTableStyle> Styles, string? DefaultStyleId = null);

/// <summary>A named table style and direct table appearance, separate from repeat-header settings.</summary>
public sealed record TextTableDesign(string? StyleId = null, TextTableLook? Look = null, string? Fill = null,
    int? RowBandSize = null, int? ColumnBandSize = null, TextTableBorders? Borders = null, bool UseDefaultGrid = true)
{
    internal bool IsEmpty => StyleId is null && Look is null && Fill is null && RowBandSize is null && ColumnBandSize is null &&
        Borders is null && UseDefaultGrid;
}

public sealed record SetTextTableStyle(TextTableStyle Style) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持表格样式。");
        ArgumentNullException.ThrowIfNull(Style);
        var sheet = text.TableStyles ?? new([]);
        int index = DocumentValidation.FindIndex(sheet.Styles, item => item.Id == Style.Id);
        if (index >= 0 && sheet.Styles[index] == Style) return text;
        var updated = sheet with
        {
            Styles = index < 0 ? sheet.Styles.Add(Style) : sheet.Styles.SetItem(index, Style)
        };
        TextTableStyleResolver.ValidateSheet(updated);
        return text with { TableStyles = updated };
    }
}

internal readonly record struct TextTableCellAppearance(string? Fill, TextStyleProperties? Text);

internal sealed class TextTableStyleResolver(TextTableStyleSheet? sheet)
{
    internal const int MaximumStyles = 512;
    internal const int DefaultBandSize = 1;
    internal const TextTableLook DefaultLook = TextTableLook.FirstRow | TextTableLook.FirstColumn | TextTableLook.BandedRows;
    internal const TextTableLook AllFlags = DefaultLook | TextTableLook.LastRow | TextTableLook.LastColumn | TextTableLook.BandedColumns;
    internal const string AutoFill = "auto";
    private static readonly TextTableStyleFormat Empty = new();
    private readonly Dictionary<string, TextTableStyle>? _styles = sheet?.Styles.ToDictionary(style => style.Id, StringComparer.Ordinal);
    private readonly Dictionary<string, ResolvedStyle> _resolved = new(StringComparer.Ordinal);

    internal TableAppearance ForTable(TextTable table)
    {
        string? id = table.Design?.StyleId ?? sheet?.DefaultStyleId;
        return new(table, id is null ? null : Resolve(id));
    }

    private ResolvedStyle? Resolve(string id)
    {
        if (_styles is null || !_styles.TryGetValue(id, out var definition)) return null;
        if (_resolved.TryGetValue(id, out var cached)) return cached;
        var basis = definition.BasedOn is { } parent ? Resolve(parent) : null;
        var properties = TextTableStyleFormat.Cascade(basis?.Properties ?? Empty, definition.BaseFormat);
        var regions = basis?.Regions.ToBuilder() ?? ImmutableDictionary.CreateBuilder<TextTableStyleRegion, TextTableStyleFormat>();
        foreach (var region in definition.Overrides)
        {
            if (region.Region != TextTableStyleRegion.WholeTable)
                regions[region.Region] = TextTableStyleFormat.Cascade(regions.GetValueOrDefault(region.Region) ?? Empty, region.Format);
        }
        return _resolved[id] = new(properties, definition.RowBandSize ?? basis?.RowBandSize ?? DefaultBandSize,
            definition.ColumnBandSize ?? basis?.ColumnBandSize ?? DefaultBandSize, regions.ToImmutable());
    }

    internal sealed class TableAppearance(TextTable table, ResolvedStyle? style)
    {
        internal TextTableLook Look => table.Design?.Look ?? DefaultLook;
        internal bool UsesDefaultGrid => table.Design?.UseDefaultGrid != false && style?.DefinesBorders != true;
        internal TextTableBorders? DirectTableBorders => TextTableBorders.Cascade(UsesDefaultGrid ? TextTableBorders.DefaultGrid : null,
            table.Design?.Borders);
        internal bool IsDefaultGrid => style?.DefinesBorders != true && DirectTableBorders == TextTableBorders.DefaultGrid;

        internal TextTableCellAppearance Resolve(TextTableSlot slot)
        {
            if (style is null)
                return new(slot.Cell.Fill ?? table.Design?.Fill ?? (table.Rows[slot.Row].Header ? "#E6EFE7" : null), null);
            var format = style.Properties;
            int regions = Regions(slot);
            foreach (var region in RegionOrder)
                if ((regions & Bit(region)) != 0)
                    format = TextTableStyleFormat.Cascade(format, style.Regions.GetValueOrDefault(region));
            return new(slot.Cell.Fill ?? format.CellFill ?? table.Design?.Fill ?? format.TableFill, format.Text);
        }

        internal bool KeepsRowTogether(TextTableSlot firstCell)
        {
            if (table.Rows[firstCell.Row].KeepTogether is { } direct) return direct;
            if (style is null) return false;
            bool keep = style.Properties.KeepRowTogether == true;
            int regions = Regions(firstCell, physicalRow: true);
            foreach (var region in RegionOrder)
            {
                if (region is not (TextTableStyleRegion.OddRows or TextTableStyleRegion.EvenRows or
                    TextTableStyleRegion.FirstRow or TextTableStyleRegion.LastRow)) continue;
                if ((regions & Bit(region)) != 0 && style.Regions.GetValueOrDefault(region)?.KeepRowTogether is { } conditional)
                    keep = conditional;
            }
            return keep;
        }

        internal int Regions(TextTableSlot slot, bool physicalRow = false)
        {
            if (style is null) return 0;
            int regions = 0;
            int row = physicalRow ? slot.Row : slot.Range.Top, column = slot.Range.Left;
            bool firstRow = Look.HasFlag(TextTableLook.FirstRow) && row == 0;
            bool lastRow = Look.HasFlag(TextTableLook.LastRow) && row == table.Rows.Length - 1;
            bool firstColumn = Look.HasFlag(TextTableLook.FirstColumn) && column == 0;
            bool lastColumn = Look.HasFlag(TextTableLook.LastColumn) && slot.Range.Right == table.ColumnWidths.Length - 1;
            int rowsPerBand = table.Design?.RowBandSize ?? style.RowBandSize;
            int columnsPerBand = table.Design?.ColumnBandSize ?? style.ColumnBandSize;
            if (rowsPerBand > 0 && Look.HasFlag(TextTableLook.BandedRows) && !firstRow && !lastRow)
            {
                int band = (row - (Look.HasFlag(TextTableLook.FirstRow) ? 1 : 0)) / rowsPerBand;
                regions |= Bit(band % 2 == 0 ? TextTableStyleRegion.OddRows : TextTableStyleRegion.EvenRows);
            }
            if (columnsPerBand > 0 && Look.HasFlag(TextTableLook.BandedColumns) && !firstColumn && !lastColumn)
            {
                int band = (column - (Look.HasFlag(TextTableLook.FirstColumn) ? 1 : 0)) / columnsPerBand;
                regions |= Bit(band % 2 == 0 ? TextTableStyleRegion.OddColumns : TextTableStyleRegion.EvenColumns);
            }
            if (firstColumn) regions |= Bit(TextTableStyleRegion.FirstColumn);
            if (lastColumn) regions |= Bit(TextTableStyleRegion.LastColumn);
            if (firstRow) regions |= Bit(TextTableStyleRegion.FirstRow);
            if (lastRow) regions |= Bit(TextTableStyleRegion.LastRow);
            if (firstRow && firstColumn) regions |= Bit(TextTableStyleRegion.TopLeft);
            if (firstRow && lastColumn) regions |= Bit(TextTableStyleRegion.TopRight);
            if (lastRow && firstColumn) regions |= Bit(TextTableStyleRegion.BottomLeft);
            if (lastRow && lastColumn) regions |= Bit(TextTableStyleRegion.BottomRight);
            return regions;
        }

        internal TextTableBorder? Border(int regions, int adjacent, TextTableBorderEdges side, TextTableBorderEdges inside, bool cell)
        {
            if (style?.DefinesBorders != true) return null;
            var border = cell ? null : style.Properties.TableBorders?[inside];
            foreach (var region in RegionOrder)
            {
                int bit = Bit(region);
                if ((regions & bit) == 0 || !style.Regions.TryGetValue(region, out var format)) continue;
                var borders = cell ? format.CellBorders : format.TableBorders;
                border = borders?[(adjacent & bit) == 0 ? side : inside] ?? border;
            }
            return border;
        }

        private static int Bit(TextTableStyleRegion value) => 1 << (int)value;
    }

    private static readonly TextTableStyleRegion[] RegionOrder = Enum.GetValues<TextTableStyleRegion>()
        .Where(region => region != TextTableStyleRegion.WholeTable).ToArray();

    internal sealed record ResolvedStyle(TextTableStyleFormat Properties, int RowBandSize, int ColumnBandSize,
        ImmutableDictionary<TextTableStyleRegion, TextTableStyleFormat> Regions)
    {
        internal bool DefinesBorders { get; } = Properties.TableBorders is { IsEmpty: false } ||
            Regions.Values.Any(format => format.TableBorders is { IsEmpty: false } || format.CellBorders is { IsEmpty: false });
    }

    internal static bool ValidFill(string? fill) => fill is null or AutoFill ||
        fill.Length == 7 && fill[0] == '#' && fill.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    internal static bool ValidBand(int? size) => size is null or >= 0 and <= 3;

    internal static void Validate(TextDocument document)
    {
        if (document.TableStyles is { } sheet) ValidateSheet(sheet);
        ValidateAssignments(document.TableStyles, document.Tables);
    }

    internal static void ValidateAssignments(TextTableStyleSheet? styles, ImmutableArray<TextTable> tables)
    {
        var ids = styles?.Styles.Select(style => style.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var table in tables)
            if (table.Design is { } design &&
                (design.StyleId is { } id && ids?.Contains(id) != true ||
                 design.Look is { } look && (look & ~AllFlags) != 0 ||
                 !ValidFill(design.Fill) || !ValidBand(design.RowBandSize) || !ValidBand(design.ColumnBandSize) ||
                 design.Borders?.IsValid(cell: false) == false))
                throw new InvalidDataException("表格的样式引用、底纹或带状格式无效。");
    }

    internal static void ValidateSheet(TextTableStyleSheet sheet)
    {
        var definitions = new Dictionary<string, TextTableStyle>(StringComparer.Ordinal);
        if (sheet.Styles.IsDefault || sheet.Styles.Length > MaximumStyles) throw new InvalidDataException("表格样式数量超出支持范围。");
        foreach (var style in sheet.Styles)
        {
            if (style is null || !TextStyleResolver.ValidId(style.Id) || !TextStyleResolver.ValidName(style.Name) ||
                !ValidBand(style.RowBandSize) || !ValidBand(style.ColumnBandSize) ||
                style.Properties is { IsValid: false } or { CellBorders.IsEmpty: false } ||
                style.Overrides.IsDefault || !definitions.TryAdd(style.Id, style))
                throw new InvalidDataException("表格样式定义无效。");
            var parts = new HashSet<TextTableStyleRegion>();
            foreach (var region in style.Overrides)
                if (region is null || !Enum.IsDefined(region.Region) || region.Format is not { IsValid: true } || !parts.Add(region.Region) ||
                    region.Region == TextTableStyleRegion.WholeTable && region.Format.CellBorders is { IsEmpty: false })
                    throw new InvalidDataException("重复或无效的表格样式区域。");
        }
        if (sheet.DefaultStyleId is { } id && !definitions.ContainsKey(id))
            throw new InvalidDataException("找不到默认表格样式。");
        foreach (var style in sheet.Styles)
        {
            var chain = new HashSet<string>(StringComparer.Ordinal) { style.Id };
            for (string? next = style.BasedOn; next is not null;)
            {
                if (!chain.Add(next) || !definitions.TryGetValue(next, out var parent))
                    throw new InvalidDataException("表格的基样式缺失或存在循环。");
                next = parent.BasedOn;
            }
        }
    }
}
