using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum WorksheetUnderline { None, Single, Double, SingleAccounting, DoubleAccounting }
public enum WorksheetFontBaseline { Baseline, Superscript, Subscript }
public enum WorksheetThemeFontRole { None, Major, Minor }

public sealed record WorksheetFontDetails(WorksheetUnderline Underline = WorksheetUnderline.None, bool StrikeThrough = false,
    WorksheetFontBaseline Baseline = WorksheetFontBaseline.Baseline, WorksheetThemeFontRole Theme = WorksheetThemeFontRole.None,
    WorksheetCellColor? Color = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThemeScript { get; init; }

    [JsonIgnore]
    public bool IsDefault => this == new WorksheetFontDetails();

    internal bool IsValid => Enum.IsDefined(Underline) && Enum.IsDefined(Baseline) && Enum.IsDefined(Theme) && Color?.IsValid != false &&
        (ThemeScript is null || Theme != WorksheetThemeFontRole.None && WorksheetThemeFontFamily.ValidScript(ThemeScript));
}

public sealed record WorksheetThemeFontFamily(string Latin, string? EastAsian = null, string? ComplexScript = null)
{
    private readonly ImmutableDictionary<string, string> _scripts = ImmutableDictionary<string, string>.Empty;
    public ImmutableDictionary<string, string> Scripts
    {
        get => _scripts;
        init => _scripts = value ?? ImmutableDictionary<string, string>.Empty;
    }

    internal bool IsValid => ValidFamily(Latin) && (EastAsian is null || ValidFamily(EastAsian)) &&
        (ComplexScript is null || ValidFamily(ComplexScript)) && Scripts.Count <= 128 &&
        Scripts.All(pair => ValidSupplementalScript(pair.Key) && ValidFamily(pair.Value));

    internal static bool ValidFamily(string? family) =>
        family is { Length: > 0 and <= 255 } && !string.IsNullOrWhiteSpace(family) && !family.Any(char.IsControl);

    internal static bool ValidScript(string script) => script is "ea" or "cs" || ValidSupplementalScript(script);
    internal static bool ValidSupplementalScript(string script) => script.Length == 4 && script.All(char.IsAsciiLetter);

    internal string Select(string? script) => script switch
    {
        "ea" => EastAsian ?? Latin, "cs" => ComplexScript ?? Latin,
        null => Latin, _ => Scripts.GetValueOrDefault(script) ?? Latin
    };

    internal string? Identify(string? family)
    {
        if (family is null || Matches(Latin)) return null;
        if (Matches(EastAsian)) return "ea";
        if (Matches(ComplexScript)) return "cs";
        return Scripts.Where(pair => Matches(pair.Value)).Select(pair => pair.Key).Order(StringComparer.Ordinal).FirstOrDefault();

        bool Matches(string? value) => StringComparer.OrdinalIgnoreCase.Equals(value, family);
    }
}

public sealed record WorkbookFontTheme(WorksheetThemeFontFamily Major, WorksheetThemeFontFamily Minor)
{
    public static WorkbookFontTheme Default { get; } = new(new("Aptos Display"), new("Aptos"));

    internal bool IsValid => Major is { IsValid: true } && Minor is { IsValid: true };

    public string? Resolve(WorksheetThemeFontRole role, string? script = null) => Family(role)?.Select(script);

    internal string? Identify(WorksheetThemeFontRole role, string? family) => Family(role)?.Identify(family);

    private WorksheetThemeFontFamily? Family(WorksheetThemeFontRole role) => role switch
    {
        WorksheetThemeFontRole.Major => Major,
        WorksheetThemeFontRole.Minor => Minor,
        _ => null
    };
}

[Flags]
public enum WorksheetStyleParts
{
    None = 0, Font = 1, Number = 2, Alignment = 4, Fill = 8, Border = 16, Protection = 32,
    All = Font | Number | Alignment | Fill | Border | Protection
}

public sealed record WorksheetStyleLink(string Name, WorksheetStyleParts Inherited);

/// <summary>A reusable style and the parts of its format that are applied to cells.</summary>
public sealed record WorksheetNamedStyle(string Name, CellStyle Format, WorksheetStyleParts Parts = WorksheetStyleParts.All,
    int? BuiltInId = null, bool Hidden = false);

internal static class WorksheetNamedStyles
{
    internal const int Maximum = 2048;
    internal static readonly StringComparer NameComparer = StringComparer.OrdinalIgnoreCase;
    internal static bool ValidName(string? name) =>
        name is { Length: > 0 and <= 255 } && name == name.Trim() && !name.Any(char.IsControl) &&
        !name.Equals("Normal", StringComparison.OrdinalIgnoreCase);
    internal static bool ValidParts(WorksheetStyleParts parts) => (parts & ~WorksheetStyleParts.All) == 0;

    internal static WorksheetNamedStyle? Find(WorkbookDocument workbook, string name) =>
        workbook.NamedCellStyles.FirstOrDefault(item => NameComparer.Equals(item.Name, name));

    internal static void Validate(WorkbookDocument workbook)
    {
        if (workbook.FontTheme is { IsValid: false }) throw new InvalidDataException("工作簿主题字体无效。");
        if (workbook.NamedCellStyles.Length > Maximum) throw new InvalidDataException("命名单元格样式数量超出预算。");
        var names = new HashSet<string>(NameComparer);
        foreach (var item in workbook.NamedCellStyles)
        {
            Validate(item);
            if (!names.Add(item.Name)) throw new InvalidDataException("工作簿中存在同名的单元格样式。");
        }
        foreach (var sheet in workbook.Sheets)
        foreach (var cell in sheet.Cells.Values)
            if (cell.Style?.NamedStyle is { } link && !names.Contains(link.Name))
                throw new InvalidDataException("单元格引用了不存在的命名样式。");
    }

    internal static void Validate(WorksheetNamedStyle item)
    {
        if (item is null || !ValidName(item.Name) || !ValidParts(item.Parts) || item.Format is null ||
            item.Format.NamedStyle is not null || item.BuiltInId is <= 0)
            throw new InvalidDataException("命名单元格样式名称、格式项或内置编号无效。");
        DocumentValidation.Cell(default, new Cell("", Style: item.Format));
    }

    internal static CellStyle Overlay(CellStyle target, CellStyle source, WorksheetStyleParts parts)
    {
        if ((parts & WorksheetStyleParts.Font) != 0)
            target = target with { FontFamily = source.FontFamily, PointSize = source.PointSize, Bold = source.Bold,
                Italic = source.Italic, Color = source.Color, FontDetails = source.FontDetails };
        if ((parts & WorksheetStyleParts.Number) != 0)
            target = target with { NumberFormat = source.NumberFormat, NumberFormatCode = source.NumberFormatCode,
                BuiltInNumberFormatId = source.BuiltInNumberFormatId };
        if ((parts & WorksheetStyleParts.Alignment) != 0)
            target = target with { HorizontalAlignment = source.HorizontalAlignment, VerticalAlignment = source.VerticalAlignment,
                Indent = source.Indent, WrapText = source.WrapText, ShrinkToFit = source.ShrinkToFit, TextRotation = source.TextRotation };
        if ((parts & WorksheetStyleParts.Fill) != 0)
            target = target with { Fill = source.Fill, PatternFill = source.PatternFill };
        if ((parts & WorksheetStyleParts.Border) != 0) target = target with { Borders = source.Borders };
        if ((parts & WorksheetStyleParts.Protection) != 0)
            target = target with { Locked = source.Locked, HiddenFormula = source.HiddenFormula };
        return target;
    }

    internal static WorksheetStyleParts Differences(CellStyle left, CellStyle right)
    {
        var parts = WorksheetStyleParts.None;
        if (left.FontFamily != right.FontFamily || left.PointSize != right.PointSize || left.Bold != right.Bold ||
            left.Italic != right.Italic || left.Color != right.Color || left.FontDetails != right.FontDetails)
            parts |= WorksheetStyleParts.Font;
        if (left.NumberFormat != right.NumberFormat || left.NumberFormatCode != right.NumberFormatCode ||
            left.BuiltInNumberFormatId != right.BuiltInNumberFormatId) parts |= WorksheetStyleParts.Number;
        if (left.HorizontalAlignment != right.HorizontalAlignment || left.VerticalAlignment != right.VerticalAlignment ||
            left.Indent != right.Indent || left.WrapText != right.WrapText || left.ShrinkToFit != right.ShrinkToFit || left.TextRotation != right.TextRotation)
            parts |= WorksheetStyleParts.Alignment;
        if (left.Fill != right.Fill || left.PatternFill != right.PatternFill) parts |= WorksheetStyleParts.Fill;
        if (left.Borders != right.Borders) parts |= WorksheetStyleParts.Border;
        if (left.Locked != right.Locked || left.HiddenFormula != right.HiddenFormula) parts |= WorksheetStyleParts.Protection;
        return parts;
    }

    internal static CellStyle? Resolve(CellStyle? style, WorksheetNamedStyle? named)
    {
        if (style?.NamedStyle is not { } link || named is null) return style;
        var inherited = named.Parts & link.Inherited;
        return (Differences(style, named.Format) & inherited) == 0 ? style : Overlay(style, named.Format, inherited);
    }

    internal static Cell? PrepareCell(WorkbookDocument workbook, Cell? original, Cell? replacement)
    {
        if (replacement?.Style?.NamedStyle is not { } link) return replacement;
        var style = replacement.Style;
        if (Find(workbook, link.Name) is not { } named)
            return replacement with { Style = style with { NamedStyle = null } };
        if (original?.Style is { NamedStyle: { } before } && before == link)
            link = link with { Inherited = link.Inherited & ~Differences(original.Style, style) };
        link = link with { Name = named.Name, Inherited = link.Inherited & named.Parts };
        style = Overlay(style, named.Format, link.Inherited) with { NamedStyle = link };
        return style == replacement.Style ? replacement : replacement with { Style = style };
    }
}

/// <summary>Adds, replaces or removes a named style without changing independently formatted parts.</summary>
public sealed record SetWorksheetNamedStyle(string Name, WorksheetNamedStyle? Definition) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (!WorksheetNamedStyles.ValidName(Name)) throw new ArgumentException("请输入有效的样式名称。", nameof(Name));
        if (Definition is not null)
        {
            WorksheetNamedStyles.Validate(Definition);
            if (!WorksheetNamedStyles.NameComparer.Equals(Name, Definition.Name))
                throw new ArgumentException("样式定义与当前名称不同。", nameof(Definition));
        }
        int index = DocumentValidation.FindIndex(workbook.NamedCellStyles, item => WorksheetNamedStyles.NameComparer.Equals(item.Name, Name));
        if (index < 0 && Definition is null || index >= 0 && workbook.NamedCellStyles[index] == Definition) return workbook;
        var styles = index < 0 ? workbook.NamedCellStyles.Add(Definition!) :
            Definition is null ? workbook.NamedCellStyles.RemoveAt(index) : workbook.NamedCellStyles.SetItem(index, Definition);
        if (styles.Length > WorksheetNamedStyles.Maximum) throw new InvalidOperationException("命名单元格样式数量超出预算。");
        var sheets = workbook.Sheets;
        for (int i = 0; i < sheets.Length; i++)
        {
            var sheet = sheets[i];
            ImmutableDictionary<CellAddress, Cell>.Builder? changes = null;
            foreach (var (address, cell) in sheet.Cells)
            {
                if (cell.Style?.NamedStyle is not { } link || !WorksheetNamedStyles.NameComparer.Equals(link.Name, Name)) continue;
                CellStyle style;
                if (Definition is null) style = cell.Style with { NamedStyle = null };
                else
                {
                    var parts = link.Inherited & Definition.Parts;
                    if (sheet.Protection is not null) parts &= ~WorksheetStyleParts.Protection;
                    style = WorksheetNamedStyles.Overlay(cell.Style, Definition.Format, parts) with { NamedStyle = new(Definition.Name, parts) };
                }
                if (style != cell.Style) (changes ??= sheet.Cells.ToBuilder())[address] = cell with { Style = style };
            }
            if (changes is not null) sheets = sheets.SetItem(i, sheet with { Cells = changes.ToImmutable() });
        }
        return workbook with { Sheets = sheets, NamedCellStyles = styles };
    }
}

public sealed record SetWorkbookFontTheme(WorkbookFontTheme? Theme) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not WorkbookDocument workbook) throw new InvalidOperationException("当前文档不是工作簿。");
        if (Theme is { IsValid: false }) throw new ArgumentException("主题字体无效。", nameof(Theme));
        if (Theme == workbook.FontTheme) return workbook;
        var normal = workbook.GridFont ?? (Theme is null ? null : new WorkbookGridFont("Aptos", 11) { Theme = WorksheetThemeFontRole.Minor });
        return workbook with { FontTheme = Theme, GridFont = normal };
    }
}
