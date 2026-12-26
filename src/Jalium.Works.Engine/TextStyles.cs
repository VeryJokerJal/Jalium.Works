using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

/// <summary>Marks direct off values for boolean formatting. A true formatting value is inherently direct.</summary>
[Flags]
public enum TextFormatOverride { None = 0, Bold = 1, Italic = 2, Underline = 4 }

/// <summary>Style properties. Null follows the base definition. Bold and italic toggle across table, paragraph and character levels.</summary>
public sealed record TextStyleProperties(string? Font = null, double? PointSize = null, string? Color = null,
    bool? Bold = null, bool? Italic = null, bool? Underline = null, ParagraphAlignment? Alignment = null,
    double? SpaceBefore = null, double? SpaceAfter = null, int? OutlineLevel = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextScriptFonts? Fonts { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextThemeColor? ThemeColor { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextHighlightColor? Highlight { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CharacterSpacing { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextBaseline? Baseline { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextEmphasisMark? Emphasis { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Hidden { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextParagraphPagination? Pagination { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextParagraphLayout? ParagraphLayout { get; init; }
}

public sealed record TextParagraphStyle(string Id, string Name, string? BasedOn = null, TextStyleProperties? Properties = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LinkedCharacterStyleId { get; init; }

    /// <summary>Inherits when null. An empty ID explicitly disables the base style's numbering.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? NumberingListId { get; init; }
}

public sealed record TextCharacterStyle(string Id, string Name, string? BasedOn = null, TextStyleProperties? Properties = null);

public sealed record TextStyleSheet(ImmutableArray<TextParagraphStyle> ParagraphStyles, string? DefaultStyleId = null,
    TextStyleProperties? Defaults = null)
{
    public ImmutableArray<TextCharacterStyle> CharacterStyles { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultCharacterStyleId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextTheme? Theme { get; init; }
}

/// <summary>Creates or replaces a named paragraph style. The identifier stays stable when its name or base changes.</summary>
public sealed record SetTextParagraphStyle(TextParagraphStyle Style) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];
    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持段落样式。");
        if (Style is null || text.NumberingStyles.Any(style => style.Id == Style.Id) ||
            Style.NumberingListId is { } list && list != Guid.Empty && !text.Lists.Any(item => item.Id == list))
            throw new InvalidDataException("段落样式或编号绑定无效。");
        var sheet = text.Styles ?? TextStyleResolver.BuiltIn;
        int index = DocumentValidation.FindIndex(sheet.ParagraphStyles, item => item.Id == Style.Id);
        if (index >= 0 && sheet.ParagraphStyles[index] == Style) return text;
        var updated = sheet with
        {
            ParagraphStyles = index < 0 ? sheet.ParagraphStyles.Add(Style) : sheet.ParagraphStyles.SetItem(index, Style)
        };
        if (Style.LinkedCharacterStyleId is { } linkedId)
        {
            int linkedIndex = DocumentValidation.FindIndex(sheet.CharacterStyles, item => item.Id == linkedId);
            var previous = index < 0 ? null : sheet.ParagraphStyles[index];
            var run = TextStyleResolver.CharacterProperties(Style.Properties);
            if (linkedIndex >= 0 && (previous?.LinkedCharacterStyleId != linkedId ||
                TextStyleResolver.CharacterProperties(previous.Properties) != run))
                updated = updated with { CharacterStyles = sheet.CharacterStyles.SetItem(linkedIndex,
                    sheet.CharacterStyles[linkedIndex] with { Properties = run }) };
        }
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

/// <summary>Creates or updates a named character style and synchronizes any linked paragraph style's character properties.</summary>
public sealed record SetTextCharacterStyle(TextCharacterStyle Style) : DocumentEdit
{
    public override ImmutableArray<Guid> Targets => [];

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text) throw new InvalidOperationException("仅文字文档支持字符样式。");
        if (Style is null || text.NumberingStyles.Any(style => style.Id == Style.Id)) throw new InvalidDataException("字符样式无效。");
        var sheet = text.Styles ?? TextStyleResolver.BuiltIn;
        int index = DocumentValidation.FindIndex(sheet.CharacterStyles, item => item.Id == Style.Id);
        if (index >= 0 && sheet.CharacterStyles[index] == Style) return text;
        var updated = sheet with
        {
            CharacterStyles = index < 0 ? sheet.CharacterStyles.Add(Style) : sheet.CharacterStyles.SetItem(index, Style)
        };
        int linkedIndex = DocumentValidation.FindIndex(sheet.ParagraphStyles, item => item.LinkedCharacterStyleId == Style.Id);
        if (linkedIndex >= 0 && (index < 0 || sheet.CharacterStyles[index].Properties != Style.Properties))
        {
            var linked = sheet.ParagraphStyles[linkedIndex];
            var paragraph = linked.Properties;
            var run = Style.Properties ?? new TextStyleProperties();
            var combined = run with
            {
                Alignment = paragraph?.Alignment, SpaceBefore = paragraph?.SpaceBefore,
                SpaceAfter = paragraph?.SpaceAfter, OutlineLevel = paragraph?.OutlineLevel, Pagination = paragraph?.Pagination,
                ParagraphLayout = paragraph?.ParagraphLayout
            };
            updated = updated with { ParagraphStyles = sheet.ParagraphStyles.SetItem(linkedIndex, linked with
                { Properties = combined == new TextStyleProperties() ? null : combined }) };
        }
        TextStyleResolver.ValidateSheet(updated);
        return text with { Styles = updated };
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
    private static readonly TextStyleProperties LegacyHeading = new() { Pagination = new(KeepWithNext: true) };
    private static readonly TextStyleProperties LinkAppearance = new(Color: "#315F9D", Underline: true);
    private readonly Dictionary<string, (string? BasedOn, TextStyleProperties? Properties)>? _styles =
        sheet?.ParagraphStyles.ToDictionary(style => style.Id, style => (style.BasedOn, style.Properties), StringComparer.Ordinal);
    private readonly Dictionary<string, (string? BasedOn, TextStyleProperties? Properties)>? _characters = sheet?.CharacterStyles.IsEmpty == false
        ? sheet.CharacterStyles.ToDictionary(style => style.Id, style => (style.BasedOn, style.Properties), StringComparer.Ordinal) : null;
    private readonly Dictionary<string, TextStyleProperties?> _resolved = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextStyleProperties?> _resolvedCharacters = new(StringComparer.Ordinal);
    private readonly string _hyperlinkStyleId = HyperlinkStyleId(sheet) ?? "Hyperlink";

    internal static string? HyperlinkStyleId(TextStyleSheet? styles) =>
        styles?.CharacterStyles.FirstOrDefault(style => style.Id == "Hyperlink")?.Id ??
        styles?.CharacterStyles.FirstOrDefault(style => style.Name.Equals("Hyperlink", StringComparison.OrdinalIgnoreCase))?.Id;

    internal string? StyleFor(TextParagraph paragraph) => paragraph.StyleId ??
        (paragraph.Role != ParagraphRole.Body && _styles?.ContainsKey(IdFor(paragraph.Role)) == true
            ? IdFor(paragraph.Role) : sheet?.DefaultStyleId);

    // Omitting a mixed paragraph preserves the original UTF-16 offsets for selection and edits.
    internal bool ContainsHiddenText(TextParagraph paragraph)
    {
        var inherited = ForParagraph(paragraph);
        return TextNavigation.Segments(paragraph).Any(segment =>
            EffectiveRun(segment.Run.Format, inherited, segment.Link is not null).Hidden == true);
    }

    internal TextStyleProperties ForParagraph(TextParagraph paragraph, TextStyleProperties? tableStyle = null)
    {
        string? id = StyleFor(paragraph);
        var defaults = sheet?.Defaults ?? (sheet is null && paragraph.Role is ParagraphRole.Title or ParagraphRole.Heading or ParagraphRole.Subheading
            ? LegacyHeading : Inherited);
        var baseline = Cascade(defaults, tableStyle, toggle: true);
        return ApplyTheme(id is not null ? Cascade(baseline, ResolveLevel(id, _styles, _resolved), toggle: true) : baseline);
    }

    internal TextStyleProperties Resolve(string id) =>
        ApplyTheme(Cascade(sheet?.Defaults ?? Inherited, ResolveLevel(id, _styles, _resolved), toggle: true));

    internal TextStyleProperties ResolveCharacter(string id, TextStyleProperties? baseline = null) =>
        Cascade(baseline ?? Inherited, ResolveLevel(id, _characters, _resolvedCharacters), toggle: true);

    // Each basedOn chain supplies one value per property to its style level.
    private static TextStyleProperties? ResolveLevel(string id,
        Dictionary<string, (string? BasedOn, TextStyleProperties? Properties)>? styles, Dictionary<string, TextStyleProperties?> cache)
    {
        if (styles is null || !styles.TryGetValue(id, out var style)) return null;
        if (cache.TryGetValue(id, out var cached)) return cached;
        var parent = style.BasedOn is { } basedOn ? ResolveLevel(basedOn, styles, cache) : null;
        return cache[id] = parent is null ? style.Properties : Cascade(parent, style.Properties);
    }

    internal static TextStyleProperties Cascade(TextStyleProperties parent, TextStyleProperties? properties, bool toggle = false)
    {
        if (properties is null) return parent;
        double? before = properties.ParagraphLayout?.SpaceBefore ?? properties.SpaceBefore ?? parent.ParagraphLayout?.SpaceBefore ?? parent.SpaceBefore;
        double? after = properties.ParagraphLayout?.SpaceAfter ?? properties.SpaceAfter ?? parent.ParagraphLayout?.SpaceAfter ?? parent.SpaceAfter;
        var layout = properties.ParagraphLayout?.Overlay(parent.ParagraphLayout) ?? parent.ParagraphLayout;
        return new(
            properties.Font ?? parent.Font, properties.PointSize ?? parent.PointSize, properties.Color ?? parent.Color,
            Flag(parent.Bold, properties.Bold), Flag(parent.Italic, properties.Italic),
            properties.Underline ?? parent.Underline, properties.Alignment ?? parent.Alignment,
            before, after,
            properties.OutlineLevel ?? parent.OutlineLevel)
        {
            ThemeColor = properties.ThemeColor ?? (properties.Color is null ? parent.ThemeColor : null),
            Highlight = properties.Highlight ?? parent.Highlight,
            CharacterSpacing = properties.CharacterSpacing ?? parent.CharacterSpacing,
            Baseline = properties.Baseline ?? parent.Baseline,
            Emphasis = properties.Emphasis ?? parent.Emphasis,
            Hidden = Flag(parent.Hidden, properties.Hidden),
            Fonts = properties.Font is not null ? properties.Fonts : properties.Fonts?.Overlay(parent.Fonts) ?? parent.Fonts,
            Pagination = properties.Pagination?.Overlay(parent.Pagination) ?? parent.Pagination,
            ParagraphLayout = layout is not null ? layout with { SpaceBefore = null, SpaceAfter = null } : null
        };

        bool? Flag(bool? inherited, bool? value) => toggle ? value == true ? inherited != true : inherited : value ?? inherited;
    }

    internal static TextParagraphPagination Pagination(TextParagraph paragraph, TextStyleProperties style) =>
        paragraph.Pagination?.Overlay(style.Pagination) ?? style.Pagination ?? TextParagraphPagination.Empty;

    internal static TextParagraphLayout Layout(TextParagraph paragraph, TextStyleProperties style, TextListMarker? marker = null)
    {
        var inherited = style.ParagraphLayout ?? TextParagraphLayout.Empty;
        if (style.SpaceBefore is not null || style.SpaceAfter is not null)
            inherited = inherited with { SpaceBefore = inherited.SpaceBefore ?? style.SpaceBefore, SpaceAfter = inherited.SpaceAfter ?? style.SpaceAfter };
        if (marker is not null)
        {
            inherited = marker.Layout?.Overlay(inherited) ?? inherited;
            inherited = inherited with
            {
                LeftIndent = inherited.LeftIndent ?? marker.TextIndent,
                FirstLineIndent = inherited.FirstLineIndent ?? -marker.HangingIndent
            };
        }
        return paragraph.Layout?.Overlay(inherited) ?? inherited;
    }

    internal static ParagraphAlignment Alignment(TextParagraph paragraph, TextStyleProperties style, TextListMarker? marker = null)
    {
        var alignment = paragraph.ExplicitAlignment || paragraph.Alignment != ParagraphAlignment.Left
            ? paragraph.Alignment : marker?.ParagraphAlignment ?? style.Alignment ?? ParagraphAlignment.Start;
        bool rtl = (paragraph.Layout?.RightToLeft ?? marker?.Layout?.RightToLeft ?? style.ParagraphLayout?.RightToLeft) == true;
        return alignment switch
        {
            ParagraphAlignment.Start => rtl ? ParagraphAlignment.Right : ParagraphAlignment.Left,
            ParagraphAlignment.End => rtl ? ParagraphAlignment.Left : ParagraphAlignment.Right,
            _ => alignment
        };
    }

    internal static bool Flag(bool value, TextFormat format, TextFormatOverride flag, bool fallback) =>
        value || !format.ExplicitOverrides.HasFlag(flag) && fallback;

    internal bool HasDefaultCharacterStyle => sheet?.DefaultCharacterStyleId is not null;

    internal TextFormat EffectiveRun(TextFormat direct, TextStyleProperties inherited, bool linked = false)
    {
        string? id = direct.CharacterStyleId ?? (linked ? _hyperlinkStyleId : sheet?.DefaultCharacterStyleId);
        if (id is not null)
            inherited = _characters?.ContainsKey(id) == true ? ResolveCharacter(id, inherited) :
                linked ? Cascade(inherited, LinkAppearance) : inherited;
        var properties = ApplyTheme(Cascade(inherited, new TextStyleProperties(direct.Font, direct.PointSize, direct.Color)
            { Fonts = direct.Fonts, ThemeColor = direct.ThemeColor }));
        return direct with
        {
            Font = properties.Font, Fonts = properties.Fonts, Color = properties.Color, ThemeColor = null,
            PointSize = properties.PointSize,
            Highlight = direct.Highlight ?? inherited.Highlight,
            CharacterSpacing = direct.CharacterSpacing ?? inherited.CharacterSpacing,
            Baseline = direct.Baseline ?? inherited.Baseline,
            Emphasis = direct.Emphasis ?? inherited.Emphasis,
            Hidden = direct.Hidden ?? inherited.Hidden,
            Bold = Flag(direct.Bold, direct, TextFormatOverride.Bold, inherited.Bold == true),
            Italic = Flag(direct.Italic, direct, TextFormatOverride.Italic, inherited.Italic == true),
            Underline = Flag(direct.Underline, direct, TextFormatOverride.Underline, inherited.Underline == true)
        };
    }

    internal TextStyleProperties ApplyTheme(TextStyleProperties properties)
    {
        var theme = sheet?.Theme;
        if (properties.Fonts is null && properties.ThemeColor is null) return properties;
        var latin = Resolve(properties.Fonts?.Latin);
        var east = Resolve(properties.Fonts?.EastAsian);
        var complex = Resolve(properties.Fonts?.ComplexScript);
        var high = Resolve(properties.Fonts?.HighAnsi);
        return properties with
        {
            Font = latin?.Family ?? properties.Font,
            Fonts = east is null && complex is null && high is null ? null : new(EastAsian: east, ComplexScript: complex, HighAnsi: high),
            Color = properties.ThemeColor is { } color ? theme?.ResolveColor(color) ?? properties.Color : properties.Color,
            ThemeColor = null
        };

        TextFontReference? Resolve(TextFontReference? font) => font is null ? null :
            (font.ThemeRole is { } role ? theme?.ResolveFont(role) ?? font.Family : font.Family) is { } family ? new(family) : null;
    }

    internal static TextStyleProperties? CharacterProperties(TextStyleProperties? style)
    {
        var run = style is null ? null : style with { Alignment = null, SpaceBefore = null, SpaceAfter = null, OutlineLevel = null };
        return run == Inherited ? null : run;
    }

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
        if (sheet.ParagraphStyles.IsDefault || sheet.ParagraphStyles.Length > MaximumStyles || sheet.CharacterStyles.IsDefault ||
            sheet.CharacterStyles.Length > MaximumStyles || !ValidProperties(sheet.Defaults) || sheet.Theme?.IsValid == false) Invalid();
        foreach (var style in sheet.ParagraphStyles)
            if (style is null || !ValidId(style.Id) || !ValidName(style.Name) || !ValidProperties(style.Properties) ||
                !names.TryAdd(style.Id, style)) Invalid();
        if (sheet.DefaultStyleId is { } @default && !names.ContainsKey(@default)) Invalid();
        var characters = new Dictionary<string, TextCharacterStyle>(StringComparer.Ordinal);
        foreach (var style in sheet.CharacterStyles)
            if (style is null || !ValidId(style.Id) || !ValidName(style.Name) || !ValidProperties(style.Properties) ||
                style.Properties is { } properties && (properties.Alignment is not null || properties.OutlineLevel is not null ||
                    properties.SpaceBefore is not null || properties.SpaceAfter is not null || properties.ParagraphLayout is not null) ||
                names.ContainsKey(style.Id) || !characters.TryAdd(style.Id, style)) Invalid();
        if (sheet.DefaultCharacterStyleId is { } characterDefault && !characters.ContainsKey(characterDefault)) Invalid();
        var links = new HashSet<string>(StringComparer.Ordinal);
        foreach (var style in sheet.ParagraphStyles)
        {
            if (style.LinkedCharacterStyleId is { } linked && (!characters.ContainsKey(linked) || !links.Add(linked))) Invalid();
            var chain = new HashSet<string>(StringComparer.Ordinal) { style.Id };
            for (string? next = style.BasedOn; next is not null;)
            {
                if (!chain.Add(next) || !names.TryGetValue(next, out var parent)) throw new InvalidDataException("段落样式的基样式缺失或存在循环。");
                next = parent.BasedOn;
            }
        }
        foreach (var style in sheet.CharacterStyles)
        {
            var chain = new HashSet<string>(StringComparer.Ordinal) { style.Id };
            for (string? next = style.BasedOn; next is not null;)
            {
                if (!chain.Add(next) || !characters.TryGetValue(next, out var parent)) throw new InvalidDataException("字符样式的基样式缺失或存在循环。");
                next = parent.BasedOn;
            }
        }

        static void Invalid() => throw new InvalidDataException("段落样式或样式应用无效。");
    }

    internal static void ValidateAssignments(TextStyleSheet? sheet, ImmutableArray<TextParagraph> paragraphs, ImmutableArray<TextTable> tables)
    {
        var ids = sheet?.ParagraphStyles.Select(style => style.Id).ToHashSet(StringComparer.Ordinal);
        var characters = sheet?.CharacterStyles.Select(style => style.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var paragraph in paragraphs.Concat(tables.SelectMany(table => table.Rows)
                     .SelectMany(row => row.Cells).SelectMany(cell => cell.Paragraphs)))
        {
            if (paragraph.StyleId is { } id && ids?.Contains(id) != true)
                throw new InvalidDataException("段落引用了不存在的样式。");
            ValidateCharacterAssignments(paragraph.Runs, characters);
        }
    }

    internal static void ValidateCharacterAssignments(ImmutableArray<TextRun> runs, HashSet<string>? characters)
    {
        foreach (var run in runs)
        {
            if (run.Format.CharacterStyleId is { } character && characters?.Contains(character) != true)
                throw new InvalidDataException("文字引用了不存在的字符样式。");
            if (run.ContentControl is { } control) ValidateCharacterAssignments(control.RichRuns, characters);
        }
    }

    internal static bool ValidId(string? value) => value is { Length: > 0 and <= 253 } &&
        !value.All(char.IsWhiteSpace) && !value.Any(char.IsControl);

    internal static bool ValidName(string? value) => value is { Length: > 0 and <= 253 } &&
        !value.All(char.IsWhiteSpace) && !value.Any(char.IsControl);

    internal static bool ValidProperties(TextStyleProperties? format) => format is null ||
        (format.Font is null || ValidName(format.Font)) &&
        (format.PointSize is not { } size || double.IsFinite(size) && size is >= 1 and <= 400) &&
        TextCharacterEffects.Valid(format.Highlight, format.CharacterSpacing, format.Baseline, format.Emphasis) &&
        (format.Color is null || ValidColor(format.Color)) && format.Fonts?.IsValid != false && format.ThemeColor?.IsValid != false &&
        (format.Alignment is not { } alignment || Enum.IsDefined(alignment)) &&
        Spacing(format.SpaceBefore) && Spacing(format.SpaceAfter) && format.ParagraphLayout?.IsValid != false &&
        format.OutlineLevel is null or >= 0 and <= 9;

    private static bool Spacing(double? value) => value is null || double.IsFinite(value.Value) && value.Value is >= 0 and <= 1_584;

    internal static bool ValidColor(string? value) => value is { Length: 7 } && value[0] == '#' &&
        value.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
}
