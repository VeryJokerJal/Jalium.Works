using System.Collections.Immutable;

namespace Jalium.Works.Engine;

/// <summary>Marks direct off values for boolean formatting. A true formatting value is inherently direct.</summary>
[Flags]
public enum TextFormatOverride { None = 0, Bold = 1, Italic = 2, Underline = 4 }

/// <summary>Paragraph style properties. Null follows the base style. Bold and italic toggle the inherited value in a named style.</summary>
public sealed record TextStyleProperties(string? Font = null, double? PointSize = null, string? Color = null,
    bool? Bold = null, bool? Italic = null, bool? Underline = null, ParagraphAlignment? Alignment = null,
    double? SpaceBefore = null, double? SpaceAfter = null, int? OutlineLevel = null);

public sealed record TextParagraphStyle(string Id, string Name, string? BasedOn = null, TextStyleProperties? Properties = null);

public sealed record TextStyleSheet(ImmutableArray<TextParagraphStyle> ParagraphStyles, string? DefaultStyleId = null,
    TextStyleProperties? Defaults = null);

/// <summary>Creates or replaces a named paragraph style. The identifier stays stable when its name or base changes.</summary>
public sealed record SetTextParagraphStyle(TextParagraphStyle Style) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];
    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持段落样式。");
        if (Style is null) throw new InvalidDataException("段落样式无效。");
        var sheet = text.Styles ?? TextStyleResolver.BuiltIn;
        int index = DocumentValidation.FindIndex(sheet.ParagraphStyles, item => item.Id == Style.Id);
        if (index >= 0 && sheet.ParagraphStyles[index] == Style) return text;
        var updated = sheet with
        {
            ParagraphStyles = index < 0 ? sheet.ParagraphStyles.Add(Style) : sheet.ParagraphStyles.SetItem(index, Style)
        };
        TextStyleResolver.ValidateSheet(updated);
        return text with { Styles = updated };
    }
}

/// <summary>Applies a named paragraph style, retaining direct formatting. Null follows the document's default paragraph style.</summary>
public sealed record SetTextParagraphStyleAssignment(Guid ParagraphId, string? StyleId) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [ParagraphId];
    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持段落样式。");
        var paragraph = TextProofing.Find(text, ParagraphId);
        var sheet = text.Styles ?? TextStyleResolver.BuiltIn;
        if (StyleId is not null && !sheet.ParagraphStyles.Any(style => style.Id == StyleId))
            throw new InvalidDataException("找不到要应用的段落样式。");
        var role = TextStyleResolver.RoleFor(StyleId);
        if (paragraph.StyleId == StyleId && paragraph.Role == role) return text;
        var updated = paragraph with { StyleId = StyleId, Role = role };
        int body = text.Paragraphs.IndexOf(paragraph);
        if (body >= 0)
            return text with { Styles = sheet, Paragraphs = text.Paragraphs.SetItem(body, updated) };
        return text with
        {
            Styles = sheet,
            Tables = text.Tables.Select(table => table with { Rows = table.Rows.Select(row => row with
            {
                Cells = row.Cells.Select(cell => cell.Paragraphs.Contains(paragraph) ? cell with
                    { Paragraphs = cell.Paragraphs.Replace(paragraph, updated) } : cell).ToImmutableArray()
            }).ToImmutableArray() }).ToImmutableArray()
        };
    }
}

internal sealed class TextStyleResolver(TextStyleSheet? sheet)
{
    internal const int MaximumStyles = 512;
    internal static TextStyleSheet BuiltIn { get; } = new([
        new("Normal", "正文", Properties: new(PointSize: 11.5)),
        new("Title", "文档标题", "Normal", new(PointSize: 29, Bold: true)),
        new("Heading1", "一级标题", "Normal", new(PointSize: 18, Bold: true, SpaceBefore: 9, SpaceAfter: 7, OutlineLevel: 1)),
        new("Heading2", "二级标题", "Normal", new(PointSize: 14, Bold: true, SpaceBefore: 6, SpaceAfter: 5, OutlineLevel: 2)),
        new("Caption", "题注", "Normal", new(PointSize: 10, Color: "#4A5E56", SpaceBefore: 2, SpaceAfter: 6.5))
    ], "Normal");

    private static readonly TextStyleProperties Inherited = new();
    private readonly Dictionary<string, TextParagraphStyle>? _styles = sheet?.ParagraphStyles.ToDictionary(style => style.Id, StringComparer.Ordinal);
    private readonly Dictionary<string, TextStyleProperties> _resolved = new(StringComparer.Ordinal);

    internal string? StyleFor(TextParagraph paragraph) => paragraph.StyleId ??
        (paragraph.Role != ParagraphRole.Body && _styles?.ContainsKey(IdFor(paragraph.Role)) == true
            ? IdFor(paragraph.Role) : sheet?.DefaultStyleId);

    internal TextStyleProperties ForParagraph(TextParagraph paragraph, TextStyleProperties? tableStyle = null)
    {
        string? id = StyleFor(paragraph);
        if (tableStyle is null) return id is not null ? Resolve(id) : sheet?.Defaults ?? Inherited;
        var baseline = Cascade(sheet?.Defaults ?? Inherited, tableStyle);
        return id is not null ? Resolve(id, baseline, null) : baseline;
    }

    internal TextStyleProperties Resolve(string id) => Resolve(id, sheet?.Defaults ?? Inherited, _resolved);

    private TextStyleProperties Resolve(string id, TextStyleProperties baseline, Dictionary<string, TextStyleProperties>? cache)
    {
        if (_styles is null || !_styles.TryGetValue(id, out var style)) return baseline;
        if (cache?.TryGetValue(id, out var cached) == true) return cached;
        var parent = style.BasedOn is { } basedOn ? Resolve(basedOn, baseline, cache) : baseline;
        var resolved = Cascade(parent, style.Properties, toggle: true);
        if (cache is not null) cache[id] = resolved;
        return resolved;
    }

    internal static TextStyleProperties Cascade(TextStyleProperties parent, TextStyleProperties? properties, bool toggle = false)
    {
        if (properties is null) return parent;
        return new(
            properties.Font ?? parent.Font, properties.PointSize ?? parent.PointSize, properties.Color ?? parent.Color,
            Flag(parent.Bold, properties.Bold), Flag(parent.Italic, properties.Italic),
            properties.Underline ?? parent.Underline, properties.Alignment ?? parent.Alignment,
            properties.SpaceBefore ?? parent.SpaceBefore, properties.SpaceAfter ?? parent.SpaceAfter,
            properties.OutlineLevel ?? parent.OutlineLevel);

        bool? Flag(bool? inherited, bool? value) => toggle ? value == true ? inherited != true : inherited : value ?? inherited;
    }

    internal static ParagraphAlignment Alignment(TextParagraph paragraph, TextStyleProperties style) =>
        paragraph.ExplicitAlignment || paragraph.Alignment != ParagraphAlignment.Left
            ? paragraph.Alignment : style.Alignment ?? paragraph.Alignment;

    internal static bool Flag(bool value, TextFormat format, TextFormatOverride flag, bool fallback) =>
        value || !format.ExplicitOverrides.HasFlag(flag) && fallback;

    internal static TextFormat EffectiveRun(TextFormat direct, TextStyleProperties inherited) => direct with
    {
        Font = direct.Font ?? inherited.Font,
        PointSize = direct.PointSize ?? inherited.PointSize,
        Color = direct.Color ?? inherited.Color,
        Bold = Flag(direct.Bold, direct, TextFormatOverride.Bold, inherited.Bold == true),
        Italic = Flag(direct.Italic, direct, TextFormatOverride.Italic, inherited.Italic == true),
        Underline = Flag(direct.Underline, direct, TextFormatOverride.Underline, inherited.Underline == true)
    };

    internal static string IdFor(ParagraphRole role) => role switch
    {
        ParagraphRole.Title => "Title", ParagraphRole.Heading => "Heading1", ParagraphRole.Subheading => "Heading2",
        ParagraphRole.Caption => "Caption", _ => "Normal"
    };

    internal static ParagraphRole RoleFor(string? id) => id?.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant() switch
    {
        "TITLE" => ParagraphRole.Title, "HEADING1" => ParagraphRole.Heading,
        "HEADING2" or "HEADING3" or "HEADING4" or "HEADING5" or "HEADING6" or "HEADING7" or "HEADING8" or "HEADING9" or "SUBTITLE" => ParagraphRole.Subheading,
        "CAPTION" => ParagraphRole.Caption, _ => ParagraphRole.Body
    };

    internal static void Validate(TextDocument document)
    {
        if (document.Styles is { } sheet) ValidateSheet(sheet);
        ValidateAssignments(document.Styles, document.Paragraphs, document.Tables);
    }

    internal static void ValidateSheet(TextStyleSheet sheet)
    {
        var names = new Dictionary<string, TextParagraphStyle>(StringComparer.Ordinal);
        if (sheet.ParagraphStyles.IsDefault || sheet.ParagraphStyles.Length > MaximumStyles || !ValidProperties(sheet.Defaults)) Invalid();
        foreach (var style in sheet.ParagraphStyles)
            if (style is null || !ValidId(style.Id) || !ValidName(style.Name) || !ValidProperties(style.Properties) ||
                !names.TryAdd(style.Id, style)) Invalid();
        if (sheet.DefaultStyleId is { } @default && !names.ContainsKey(@default)) Invalid();
        foreach (var style in sheet.ParagraphStyles)
        {
            var chain = new HashSet<string>(StringComparer.Ordinal) { style.Id };
            for (string? next = style.BasedOn; next is not null;)
            {
                if (!chain.Add(next) || !names.TryGetValue(next, out var parent)) throw new InvalidDataException("段落样式的基样式缺失或存在循环。");
                next = parent.BasedOn;
            }
        }

        static void Invalid() => throw new InvalidDataException("段落样式或样式应用无效。");
    }

    internal static void ValidateAssignments(TextStyleSheet? sheet, ImmutableArray<TextParagraph> paragraphs, ImmutableArray<TextTable> tables)
    {
        var ids = sheet?.ParagraphStyles.Select(style => style.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var paragraph in paragraphs.Concat(tables.SelectMany(table => table.Rows)
                     .SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs)))
            if (paragraph.StyleId is { } id && ids?.Contains(id) != true)
                throw new InvalidDataException("段落引用了不存在的样式。");
    }

    internal static bool ValidId(string? value) => value is { Length: > 0 and <= 253 } &&
        !value.All(char.IsWhiteSpace) && !value.Any(char.IsControl);

    internal static bool ValidName(string? value) => value is { Length: > 0 and <= 253 } &&
        !value.All(char.IsWhiteSpace) && !value.Any(char.IsControl);

    internal static bool ValidProperties(TextStyleProperties? format) => format is null ||
        (format.Font is null || ValidName(format.Font)) &&
        (format.PointSize is not { } size || double.IsFinite(size) && size is >= 1 and <= 400) &&
        (format.Color is null || format.Color.Length == 7 && format.Color[0] == '#' && format.Color.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0) &&
        (format.Alignment is not { } alignment || Enum.IsDefined(alignment)) &&
        Spacing(format.SpaceBefore) && Spacing(format.SpaceAfter) && format.OutlineLevel is null or >= 0 and <= 9;

    private static bool Spacing(double? value) => value is null || double.IsFinite(value.Value) && value.Value is >= 0 and <= 1_584;
}
