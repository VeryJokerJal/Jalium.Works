using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Jalium.Works.Engine;

public enum TextListFormat { Decimal, DecimalZero, UpperLetter, LowerLetter, UpperRoman, LowerRoman, Bullet, None }
public enum TextListSuffix { Tab, Space, None }
public enum TextListAlignment { Left, Center, Right }

/// <summary>A raster list marker sized in points. The same asset can be used by several list levels.</summary>
public sealed record TextPictureBullet(Guid AssetId, double Width, double Height, string? AlternateText = null)
{
    internal bool IsValid => AssetId != Guid.Empty && Width is > 0 and <= 14_400 && Height is > 0 and <= 14_400 &&
        AlternateText?.Length is not > 1024 && AlternateText?.Any(char.IsControl) != true;
}

/// <summary>Defines a zero-based numbering level and its point measurements. Use -1 for a level that never restarts.</summary>
public sealed record TextListLevel(int Level, TextListFormat Format, string Pattern, int Start = 1, int? RestartAfterLevel = null,
    double TextIndent = 36, double HangingIndent = 18, TextListSuffix Suffix = TextListSuffix.Tab,
    TextListAlignment MarkerAlignment = TextListAlignment.Left, string? MarkerFont = null,
    string? ParagraphStyleId = null, bool UseLegalNumbers = false)
{
    /// <summary>Paragraph properties from this numbering level. Null uses the legacy indentation and number tab.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextParagraphLayout? Layout { get; init; }

    /// <summary>Alignment of the paragraph text. MarkerAlignment controls the number separately.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParagraphAlignment? ParagraphAlignment { get; init; }

    /// <summary>When present, the picture is drawn and Pattern supplies the plain-text marker.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextPictureBullet? PictureBullet { get; init; }
}

public sealed record TextListStyle(Guid Id, ImmutableArray<TextListLevel> Levels, string? Name = null)
{
    /// <summary>Inherits the levels of this named numbering style. Linked templates have no local levels.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NumberingStyleId { get; init; }

    public static TextListStyle Create(TextListFormat format)
    {
        var levels = Enumerable.Range(0, TextNumbering.LevelLimit).Select(level =>
            new TextListLevel(level, format, format == TextListFormat.Bullet ? new[] { "•", "○", "▪" }[level % 3]
                : string.Join(".", Enumerable.Range(1, level + 1).Select(part => $"%{part}")) + ".",
                TextIndent: 32 + 18 * level, HangingIndent: 24));
        return new(Guid.NewGuid(), levels.ToImmutableArray());
    }
}

/// <summary>A named Word numbering style backed by a list instance and its level overrides.</summary>
public sealed record TextNamedNumberingStyle(string Id, string Name, Guid ListId);

public sealed record TextListLevelOverride(int Level, int? Start = null, TextListLevel? Definition = null);
public sealed record TextListInstance(Guid Id, Guid StyleId, ImmutableArray<TextListLevelOverride> Overrides);
public sealed record TextListAssignment(Guid ListId, int Level, double? TextIndent = null, double? HangingIndent = null,
    string? ParagraphStyleId = null)
{
    /// <summary>The effective assignment comes from the paragraph style rather than direct list formatting.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FromParagraphStyle { get; init; }
}

public sealed record TextListMarker(string Text, double TextIndent, double HangingIndent,
    TextListSuffix Suffix, TextListAlignment Alignment, string? Font)
{
    internal TextParagraphLayout? Layout { get; init; }
    internal ParagraphAlignment? ParagraphAlignment { get; init; }
    public TextPictureBullet? PictureBullet { get; init; }
    public string PlainText => Text.Length == 0 ? "" : Text + (Suffix == TextListSuffix.None ? "" : " ");
}

/// <summary>Updates list templates, named styles and paragraph assignments in one undoable command.</summary>
public sealed record SetTextList(ImmutableDictionary<Guid, TextListAssignment?> Assignments,
    TextListStyle? Style = null, TextListInstance? Instance = null) : DocumentEdit
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TextNamedNumberingStyle? NamedStyle { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RasterAsset? AddPictureAsset { get; init; }

    public override ImmutableArray<Guid> Targets =>
        (Assignments?.Keys ?? []).Concat(Style is null ? [] : new[] { Style.Id })
            .Concat(Instance is null ? [] : new[] { Instance.Id })
            .Concat(NamedStyle is null ? [] : new[] { NamedStyle.ListId }).Distinct().ToImmutableArray();

    internal override OfficeDocument Apply(OfficeDocument document)
    {
        if (document is not TextDocument text || Assignments is null || Assignments.Count > 100_000)
            throw new InvalidDataException("列表编辑缺少有效的段落范围。");
        var remaining = Assignments.Keys.ToHashSet();
        var paragraphs = Update(text.Paragraphs, Rewrite);
        var tables = Update(text.Tables, table => table with
        {
            Rows = Update(table.Rows, row => row with
            {
                Cells = Update(row.Cells, cell => cell with { Paragraphs = Update(cell.Paragraphs, Rewrite) })
            })
        });
        if (remaining.Count > 0)
            throw new InvalidDataException("找不到要设置编号的段落。");
        var styles = Upsert(text.ListStyles, Style, style => style.Id);
        var lists = Upsert(text.Lists, Instance, list => list.Id);
        var named = Upsert(text.NumberingStyles, NamedStyle, style => style.Id);
        var assets = text.Assets;
        if (AddPictureAsset is { } asset)
        {
            asset.Validate();
            bool used = Style?.Levels.Any(level => level.PictureBullet?.AssetId == asset.Id) == true ||
                Instance?.Overrides.Any(level => level.Definition?.PictureBullet?.AssetId == asset.Id) == true;
            if (!used) throw new InvalidDataException("图片资源与要编辑的列表级别不匹配。");
            if (!assets.ContainsKey(asset.Id)) assets = assets.Add(asset.Id, asset);
        }
        if (paragraphs == text.Paragraphs && tables == text.Tables && styles == text.ListStyles && lists == text.Lists &&
            named == text.NumberingStyles && ReferenceEquals(assets, text.Assets)) return text;
        var updated = text with
        {
            Paragraphs = paragraphs, Tables = tables, ListStyles = styles, Lists = lists, NumberingStyles = named, Assets = assets
        };
        if (!ReferenceEquals(assets, text.Assets) ||
            (styles != text.ListStyles || lists != text.Lists) && TextNumbering.Pictures(text).Any())
        {
            updated = TextPictures.Prune(updated);
            DocumentValidation.AssetBudget(updated.Assets);
        }
        var definitions = TextNumbering.ValidateDefinitions(updated);
        updated = TextParagraphNumbering.Refresh(text, updated, definitions);
        TextNumbering.ValidateAssignments(updated, definitions);
        return updated;

        TextParagraph Rewrite(TextParagraph paragraph)
        {
            if (!Assignments.TryGetValue(paragraph.Id, out var value))
                return paragraph;
            remaining.Remove(paragraph.Id);
            var direct = value is { FromParagraphStyle: true } ? value with { FromParagraphStyle = false } : value;
            bool suppress = direct is null;
            return direct == paragraph.Numbering && suppress == paragraph.SuppressStyleNumbering ? paragraph :
                paragraph with { Numbering = direct, SuppressStyleNumbering = suppress };
        }

        static ImmutableArray<T> Update<T>(ImmutableArray<T> source, Func<T, T> transform)
        {
            ImmutableArray<T>.Builder? result = null;
            for (int i = 0; i < source.Length; i++)
            {
                var value = transform(source[i]);
                if (!EqualityComparer<T>.Default.Equals(source[i], value))
                    (result ??= source.ToBuilder())[i] = value;
            }
            return result?.ToImmutable() ?? source;
        }

        static ImmutableArray<T> Upsert<T, TKey>(ImmutableArray<T> items, T? value, Func<T, TKey> id) where T : class
        {
            if (value is null) return items;
            var key = id(value);
            int index = DocumentValidation.FindIndex(items, item => EqualityComparer<TKey>.Default.Equals(id(item), key));
            return index < 0 ? items.Add(value) : EqualityComparer<T>.Default.Equals(items[index], value)
                ? items : items.SetItem(index, value);
        }
    }
}

public static class TextNumbering
{
    internal const int LevelLimit = 9;
    internal const int DefinitionLimit = 4_096;
    internal const int StartLimit = 100_000;

    /// <summary>Resolves current markers in body order, including paragraphs of anchored table cells.</summary>
    public static ImmutableDictionary<Guid, TextListMarker> Resolve(TextDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Lists.IsEmpty) return ImmutableDictionary<Guid, TextListMarker>.Empty;
        var definitions = new TextListDefinitions(document);
        var states = new Dictionary<Guid, Counter>();
        foreach (var list in document.Lists)
            if (definitions.ForList(list.Id) is { } levels) states.Add(list.Id, new(levels));
        var markers = ImmutableDictionary.CreateBuilder<Guid, TextListMarker>();
        foreach (var paragraph in InBodyOrder(document))
        {
            if (paragraph.Numbering is not { } item || !states.TryGetValue(item.ListId, out var state)
                || state.Levels[item.Level] is not { } level)
                continue;
            var marker = state.Next(level);
            var geometry = item.TextIndent.HasValue || item.HangingIndent.HasValue
                ? new TextParagraphLayout(item.TextIndent, FirstLineIndent: -item.HangingIndent).Overlay(level.Layout)
                : level.Layout;
            double textIndent = geometry?.LeftIndent ?? (level.Layout is null ? level.TextIndent : DefaultTextIndent(level.Level));
            double hanging = geometry?.FirstLineIndent is { } first ? -Math.Min(0, first) : level.Layout is null ? level.HangingIndent : 18;
            markers.Add(paragraph.Id, new(marker, textIndent, hanging,
                level.Suffix, level.MarkerAlignment, DisplayFont(level))
            {
                Layout = geometry,
                ParagraphAlignment = level.ParagraphAlignment,
                PictureBullet = level.PictureBullet
            });
        }
        return markers.ToImmutable();
    }

    internal static void Validate(TextDocument text) => ValidateAssignments(text, ValidateDefinitions(text));

    internal static TextListDefinitions ValidateDefinitions(TextDocument text)
    {
        if (text.ListStyles.IsDefault || text.Lists.IsDefault || text.NumberingStyles.IsDefault ||
            text.ListStyles.Length > DefinitionLimit || text.Lists.Length > DefinitionLimit || text.NumberingStyles.Length > DefinitionLimit)
            throw new InvalidDataException("编号定义超出文档预算。");
        var styles = new Dictionary<Guid, TextListStyle>();
        foreach (var style in text.ListStyles)
        {
            if (style is null || style.Id == Guid.Empty || !styles.TryAdd(style.Id, style) || style.Name?.Length > 253 ||
                style.Levels.IsDefault || style.Levels.Length > LevelLimit ||
                (style.NumberingStyleId is { } link ? !TextStyleResolver.ValidId(link) || !style.Levels.IsEmpty : style.Levels.IsEmpty) ||
                style.Levels.Any(level => !Valid(level)) ||
                style.Levels.Select(level => level.Level).Distinct().Count() != style.Levels.Length)
                throw new InvalidDataException("编号样式定义无效。");
        }
        var lists = new HashSet<Guid>();
        foreach (var list in text.Lists)
        {
            if (list is null || list.Id == Guid.Empty || styles.ContainsKey(list.Id) || !lists.Add(list.Id) ||
                !styles.ContainsKey(list.StyleId) || list.Overrides.IsDefault || list.Overrides.Length > LevelLimit)
                throw new InvalidDataException("编号序列定义无效。");
            int seen = 0;
            foreach (var item in list.Overrides)
            {
                if (item is null || item.Level is < 0 or >= LevelLimit || (seen & (1 << item.Level)) != 0 ||
                    !ValidStart(item.Start) || item.Definition is { } definition && (!Valid(definition) || definition.Level != item.Level) ||
                    item.Definition is null && !item.Start.HasValue)
                    throw new InvalidDataException("编号级别覆盖无效。");
                seen |= 1 << item.Level;
            }
        }

        if (Pictures(text).Any(picture => !text.Assets.ContainsKey(picture.AssetId)))
            throw new InvalidDataException("找不到列表图片资源。");

        if (!text.NumberingStyles.IsEmpty)
        {
            var sheet = text.Styles ?? TextStyleResolver.BuiltIn;
            var ids = sheet.ParagraphStyles.Select(style => style.Id).Concat(sheet.CharacterStyles.Select(style => style.Id))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var named in text.NumberingStyles)
                if (named is null || !TextStyleResolver.ValidId(named.Id) || !TextStyleResolver.ValidName(named.Name) ||
                    !ids.Add(named.Id) || !lists.Contains(named.ListId))
                    throw new InvalidDataException("命名编号样式无效。");
        }
        if (text.Styles?.ParagraphStyles.Any(style => style.NumberingListId is { } list && list != Guid.Empty && !lists.Contains(list)) == true)
            throw new InvalidDataException("段落样式引用了不存在的编号序列。");

        var definitions = new TextListDefinitions(text);
        foreach (var style in text.ListStyles)
            if (definitions.ForStyle(style.Id) is null)
                throw new InvalidDataException("编号样式的引用缺失或存在循环。");
        foreach (var list in text.Lists)
        {
            var levels = definitions.ForStyle(list.StyleId)!;
            if (list.Overrides.Any(item => item.Definition is null && levels[item.Level] is null))
                throw new InvalidDataException("编号级别覆盖无效。");
        }
        return definitions;
    }

    internal static void ValidateAssignments(TextDocument text, TextListDefinitions definitions)
    {
        foreach (var paragraph in InBodyOrder(text))
            if (paragraph.Numbering is { } item &&
                (paragraph.SuppressStyleNumbering || item.Level is < 0 or >= LevelLimit || definitions.ForList(item.ListId)?[item.Level] is null ||
                    !ValidIndent(item.TextIndent) || !ValidIndent(item.HangingIndent) || item.ParagraphStyleId?.Length > 253))
                throw new InvalidDataException("段落引用了无效的编号级别。");
    }

    internal static bool Valid(TextListLevel? level) => level is not null && level.Level is >= 0 and < LevelLimit &&
        level.Pattern is { Length: <= 120 } && !level.Pattern.Any(char.IsControl) && ValidStart(level.Start) &&
        (level.RestartAfterLevel is null || level.RestartAfterLevel >= -1 && level.RestartAfterLevel < level.Level) &&
        ValidIndent(level.TextIndent) && ValidIndent(level.HangingIndent) && level.MarkerFont?.Length is not > 128 &&
        level.ParagraphStyleId?.Length is not > 253 && Enum.IsDefined(level.Format) && Enum.IsDefined(level.Suffix) &&
        Enum.IsDefined(level.MarkerAlignment) && level.Layout?.IsValidForNumberingLevel != false &&
        (level.ParagraphAlignment is not { } alignment || Enum.IsDefined(alignment)) &&
        (level.PictureBullet is not { } picture || level.Format == TextListFormat.Bullet && picture.IsValid);

    internal static IEnumerable<TextPictureBullet> Pictures(TextDocument document) =>
        document.ListStyles.SelectMany(style => style.Levels).Select(level => level.PictureBullet)
            .Concat(document.Lists.SelectMany(list => list.Overrides).Select(item => item.Definition?.PictureBullet))
            .OfType<TextPictureBullet>();

    internal static bool ValidIndent(double? value) => value is null || double.IsFinite(value.Value) && value is >= 0 and <= 14_400;
    internal static bool ValidLevelIndent(double value) => ValidIndent(Math.Abs(value));
    internal static double DefaultTextIndent(int level) => 36 + 18 * level;

    internal static TextParagraphLayout LevelLayout(TextListLevel level) => level.Layout ??
        new TextParagraphLayout(level.TextIndent, FirstLineIndent: -level.HangingIndent)
        {
            Tabs = level.Suffix == TextListSuffix.Tab ? [new(level.TextIndent, TextTabAlignment.Number)] : []
        };
    internal static bool ValidStart(int? value) => value is null || value is >= 0 and <= StartLimit;

    private static IEnumerable<TextParagraph> InBodyOrder(TextDocument text) =>
        new TextTableHierarchy(text.Tables).BodyParagraphs(text.Paragraphs);

    private sealed class Counter(TextListLevel?[] levels)
    {
        internal TextListLevel?[] Levels { get; } = levels;
        private readonly int?[] _values = new int?[LevelLimit];

        internal string Next(TextListLevel level)
        {
            int depth = level.Level;
            _values[depth] = _values[depth] is { } previous ? previous + 1 : level.Start;
            for (int index = depth + 1; index < LevelLimit; index++)
                if (Levels[index] is { } child && (child.RestartAfterLevel == depth ||
                    child.RestartAfterLevel is null && depth < index))
                    _values[index] = null;
            if (level.Format == TextListFormat.None) return "";
            if (level.Format == TextListFormat.Bullet)
                return level.Pattern == "\uF0B7" && IsSymbol(level.MarkerFont) ? "•" : level.Pattern;

            var label = new StringBuilder();
            for (int index = 0; index < level.Pattern.Length; index++)
            {
                char ch = level.Pattern[index];
                if (ch == '%' && index + 1 < level.Pattern.Length && level.Pattern[index + 1] is >= '1' and <= '9')
                {
                    int reference = level.Pattern[++index] - '1';
                    if (reference <= depth && Levels[reference] is { } referenced)
                        label.Append(Format(_values[reference] ?? referenced.Start, level.UseLegalNumbers ? TextListFormat.Decimal : referenced.Format));
                }
                else label.Append(ch);
            }
            return label.ToString();
        }
    }

    private static string? DisplayFont(TextListLevel level) =>
        level.Format == TextListFormat.Bullet && level.Pattern == "\uF0B7" && IsSymbol(level.MarkerFont) ? null : level.MarkerFont;

    private static bool IsSymbol(string? name) => string.Equals(name, "Symbol", StringComparison.OrdinalIgnoreCase);

    internal static string Format(int number, TextListFormat format) => format switch
    {
        TextListFormat.DecimalZero => number.ToString("00", CultureInfo.InvariantCulture),
        TextListFormat.UpperLetter when number is >= 1 and <= 780 => new((char)('A' + (number - 1) % 26), (number + 25) / 26),
        TextListFormat.LowerLetter when number is >= 1 and <= 780 => new((char)('a' + (number - 1) % 26), (number + 25) / 26),
        TextListFormat.UpperRoman when number is >= 1 and <= 3_999 => Roman(number),
        TextListFormat.LowerRoman when number is >= 1 and <= 3_999 => Roman(number).ToLowerInvariant(),
        TextListFormat.Bullet or TextListFormat.None => "",
        _ => number.ToString(CultureInfo.InvariantCulture)
    };

    private static string Roman(int number)
    {
        ReadOnlySpan<int> values = [1_000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1];
        string[] parts = ["M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I"];
        var result = new StringBuilder();
        for (int i = 0; i < values.Length; i++)
            while (number >= values[i])
            {
                result.Append(parts[i]);
                number -= values[i];
            }
        return result.ToString();
    }
}
